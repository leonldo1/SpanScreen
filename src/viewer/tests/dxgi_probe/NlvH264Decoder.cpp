#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <wrl/client.h>
#include <vector>
#include <cstdio>
#include <mutex>

using Microsoft::WRL::ComPtr;

static std::recursive_mutex g_decMutex;
static bool g_comInit = false;
static DWORD g_comInitTid = 0;
static bool g_mfStarted = false;
static ComPtr<IMFTransform> g_dec;
static MFT_OUTPUT_STREAM_INFO g_outInfo = {};
static int g_inW = 0, g_inH = 0;
static int g_outW = 0, g_outH = 0;
static int g_outStride = 0;
static LONGLONG g_ts = 0;
static std::vector<BYTE> g_nv12;

extern "C" __declspec(dllexport) void NlvDecStop();

static void SafeRelease(IUnknown* p) { if (p) p->Release(); }

// BT.709 limited range NV12 -> BGRA（DN-02: 支持真实行步幅 stride，修复 1366x768 等非 16/64 对齐宽度花屏）
static void Nv12ToBgra(const BYTE* src, int stride, int w, int h, BYTE* dst)
{
    if (stride < w) stride = w;
    const BYTE* yp = src;
    const BYTE* uv = src + (size_t)stride * h;
    for (int y = 0; y < h; y++)
    {
        const BYTE* yrow = yp + (size_t)y * stride;
        const BYTE* urow = uv + (size_t)(y / 2) * stride;
        BYTE* d = dst + (size_t)y * w * 4;
        for (int x = 0; x < w; x++)
        {
            int c = (int)yrow[x] - 16;
            int ux = x & ~1;
            if (ux + 1 >= stride) ux = stride - 2;
            if (ux < 0) ux = 0;
            int dcol = (int)urow[ux] - 128;
            int e = (int)urow[ux + 1] - 128;
            int r = (298 * c + 459 * e + 128) >> 8;
            int g = (298 * c - 55 * dcol - 136 * e + 128) >> 8;
            int b = (298 * c + 541 * dcol + 128) >> 8;
            d[x*4+0] = (BYTE)(b < 0 ? 0 : b > 255 ? 255 : b);
            d[x*4+1] = (BYTE)(g < 0 ? 0 : g > 255 ? 255 : g);
            d[x*4+2] = (BYTE)(r < 0 ? 0 : r > 255 ? 255 : r);
            d[x*4+3] = 255;
        }
    }
}

static void RefreshOutputMediaType(IMFMediaType* mt)
{
    if (!mt) return;
    UINT32 ow = 0, oh = 0;
    MFGetAttributeSize(mt, MF_MT_FRAME_SIZE, &ow, &oh);
    if (ow > 0 && oh > 0)
    {
        g_outW = (int)ow;
        g_outH = (int)oh;
    }
    UINT32 rawStride = 0;
    if (SUCCEEDED(mt->GetUINT32(MF_MT_DEFAULT_STRIDE, &rawStride)) && rawStride != 0)
    {
        int s = (int)(INT32)rawStride;
        g_outStride = s < 0 ? -s : s;
    }
    else
    {
        g_outStride = g_outW;
    }
    if (g_outStride < g_outW) g_outStride = g_outW;
    g_nv12.resize((size_t)g_outStride * g_outH * 3 / 2);
}

static int DrainOutputFrames(BYTE* out, int cap, int* outLen, int* outW, int* outH, bool* gotFrame)
{
    int lastRc = 1;
    *gotFrame = false;
    // DN-02: Drain up to 16 queued output frames until MF_E_TRANSFORM_NEED_MORE_INPUT so MFT never wedges on MF_E_NOTACCEPTING.
    for (int iter = 0; iter < 16; iter++)
    {
        MFT_OUTPUT_DATA_BUFFER od = {};
        od.dwStreamID = 0;
        IMFMediaBuffer* ob = nullptr;
        IMFSample* os = nullptr;
        if (!(g_outInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES))
        {
            DWORD minSz = (DWORD)((size_t)g_outStride * g_outH * 2);
            DWORD allocSz = g_outInfo.cbSize > minSz ? g_outInfo.cbSize : minSz;
            if (allocSz == 0) allocSz = 4 * 1024 * 1024;
            if (FAILED(MFCreateMemoryBuffer(allocSz, &ob)) || !ob ||
                FAILED(MFCreateSample(&os)) || !os)
            {
                SafeRelease(os);
                SafeRelease(ob);
                return -4;
            }
            os->AddBuffer(ob);
            od.pSample = os;
        }
        DWORD st = 0;
        HRESULT ohr = g_dec->ProcessOutput(0, 1, &od, &st);
        if (ohr == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            SafeRelease(od.pSample);
            SafeRelease(od.pEvents);
            SafeRelease(ob);
            return *gotFrame ? lastRc : 1;
        }
        if (ohr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            SafeRelease(od.pSample);
            SafeRelease(od.pEvents);
            SafeRelease(ob);
            IMFMediaType* nt = nullptr;
            HRESULT thr = g_dec->GetOutputAvailableType(0, 0, &nt);
            if (FAILED(thr) || !nt) return -4;
            RefreshOutputMediaType(nt);
            thr = g_dec->SetOutputType(0, nt, 0);
            nt->Release();
            if (FAILED(thr)) return -4;
            // DN-02: Refresh g_outInfo after dynamic resolution change to prevent MF_E_BUFFERTOOSMALL.
            g_dec->GetOutputStreamInfo(0, &g_outInfo);
            continue;
        }
        if (FAILED(ohr))
        {
            SafeRelease(od.pSample);
            SafeRelease(od.pEvents);
            SafeRelease(ob);
            return -4;
        }

        if (od.pSample)
        {
            IMFMediaBuffer* use = nullptr;
            if (SUCCEEDED(od.pSample->ConvertToContiguousBuffer(&use)))
            {
                IMF2DBuffer* buf2d = nullptr;
                BYTE* q = nullptr;
                LONG pitch = 0;
                if (SUCCEEDED(use->QueryInterface(IID_PPV_ARGS(&buf2d))) &&
                    SUCCEEDED(buf2d->Lock2D(&q, &pitch)))
                {
                    int actualStride = pitch < 0 ? (int)(-pitch) : (int)pitch;
                    if (actualStride < g_outW) actualStride = g_outW;
                    if (cap > 0 && (size_t)g_outW * g_outH * 4 <= (size_t)cap)
                    {
                        Nv12ToBgra(q, actualStride, g_outW, g_outH, out);
                        *outLen = g_outW * g_outH * 4;
                        *outW = g_outW;
                        *outH = g_outH;
                        *gotFrame = true;
                        lastRc = 0;
                    }
                    else
                    {
                        lastRc = -5;
                    }
                    buf2d->Unlock2D();
                    buf2d->Release();
                }
                else
                {
                    if (buf2d) buf2d->Release();
                    DWORD n = 0;
                    use->GetCurrentLength(&n);
                    DWORD c = 0;
                    size_t needBytes = (size_t)g_outStride * g_outH * 3 / 2;
                    if (n >= (DWORD)needBytes && SUCCEEDED(use->Lock(&q, &c, nullptr)))
                    {
                        if (cap > 0 && (size_t)g_outW * g_outH * 4 <= (size_t)cap)
                        {
                            Nv12ToBgra(q, g_outStride, g_outW, g_outH, out);
                            *outLen = g_outW * g_outH * 4;
                            *outW = g_outW;
                            *outH = g_outH;
                            *gotFrame = true;
                            lastRc = 0;
                        }
                        else lastRc = -5;
                        use->Unlock();
                    }
                }
                use->Release();
            }
        }
        bool moreQueued = (od.dwStatus & MFT_OUTPUT_DATA_BUFFER_INCOMPLETE) != 0;
        SafeRelease(od.pSample);
        SafeRelease(od.pEvents);
        SafeRelease(ob);
        if (lastRc == -5) return -5;
        // Continue looping until MF_E_TRANSFORM_NEED_MORE_INPUT if MFT flagged more frames or queued output.
        if (!moreQueued && iter >= 1 && *gotFrame)
            return lastRc;
    }
    return *gotFrame ? lastRc : 1;
}

extern "C" __declspec(dllexport) int NlvDecStart(int w, int h)
{
    std::lock_guard<std::recursive_mutex> lk(g_decMutex);
    NlvDecStop();
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    g_comInit = SUCCEEDED(hr);
    g_comInitTid = g_comInit ? GetCurrentThreadId() : 0;
    hr = MFStartup(MF_VERSION);
    if (FAILED(hr)) { NlvDecStop(); return 1; }
    g_mfStarted = true;

    MFT_REGISTER_TYPE_INFO inInfo = { MFMediaType_Video, MFVideoFormat_H264 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, MFVideoFormat_NV12 };
    IMFActivate** acts = nullptr;
    UINT32 count = 0;
    hr = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SORTANDFILTER,
        &inInfo, &outInfo, &acts, &count);
    if (FAILED(hr) || count == 0) { NlvDecStop(); return 2; }

    hr = acts[0]->ActivateObject(IID_PPV_ARGS(&g_dec));
    for (UINT32 i = 0; i < count; i++) acts[i]->Release();
    CoTaskMemFree(acts);
    if (FAILED(hr)) { NlvDecStop(); return 3; }

    {
        IMFAttributes* attrs = nullptr;
        if (SUCCEEDED(g_dec->GetAttributes(&attrs)))
        {
            attrs->SetUINT32(MF_LOW_LATENCY, 1);
            attrs->Release();
        }
    }

    g_inW = w > 0 ? w : 1920;
    g_inH = h > 0 ? h : 1080;

    ComPtr<IMFMediaType> it;
    hr = MFCreateMediaType(&it);
    if (FAILED(hr)) { NlvDecStop(); return 4; }
    it->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    it->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
    MFSetAttributeSize(it.Get(), MF_MT_FRAME_SIZE, g_inW, g_inH);
    MFSetAttributeRatio(it.Get(), MF_MT_FRAME_RATE, 30, 1);
    MFSetAttributeRatio(it.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    it->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    hr = g_dec->SetInputType(0, it.Get(), 0);
    if (FAILED(hr)) { NlvDecStop(); return 5; }

    ComPtr<IMFMediaType> ot;
    hr = g_dec->GetOutputAvailableType(0, 0, &ot);
    if (FAILED(hr)) { NlvDecStop(); return 6; }
    RefreshOutputMediaType(ot.Get());
    hr = g_dec->SetOutputType(0, ot.Get(), 0);
    if (FAILED(hr)) { NlvDecStop(); return 7; }

    g_dec->GetOutputStreamInfo(0, &g_outInfo);
    g_dec->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    g_dec->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    g_ts = 0;
    return 0;
}

extern "C" __declspec(dllexport) int NlvDecFrame(const BYTE* data, int len,
    BYTE* out, int cap, int* outLen, int* outW, int* outH)
{
    std::lock_guard<std::recursive_mutex> lk(g_decMutex);
    if (!g_dec || !data || len <= 0 || !out || cap <= 0 || !outLen || !outW || !outH) return -1;
    *outLen = 0;
    *outW = g_outW;
    *outH = g_outH;

    IMFMediaBuffer* buf = nullptr;
    IMFSample* sample = nullptr;
    if (FAILED(MFCreateMemoryBuffer((DWORD)len, &buf))) return -2;
    BYTE* p = nullptr;
    if (FAILED(buf->Lock(&p, nullptr, nullptr))) { buf->Release(); return -2; }
    memcpy(p, data, len);
    buf->Unlock();
    buf->SetCurrentLength((DWORD)len);
    if (FAILED(MFCreateSample(&sample))) { buf->Release(); return -2; }
    sample->AddBuffer(buf);
    sample->SetSampleTime(g_ts);
    sample->SetSampleDuration(333333);
    g_ts += 333333;

    bool gotBefore = false;
    int preRc = 1;
    HRESULT hr = g_dec->ProcessInput(0, sample, 0);
    // DN-02: 遇 MF_E_NOTACCEPTING 必须先循环排空 MFT 输出队列，再重喂当前 Sample，绝不可直接 return 1 永久死锁！
    if (hr == MF_E_NOTACCEPTING)
    {
        preRc = DrainOutputFrames(out, cap, outLen, outW, outH, &gotBefore);
        if (preRc < 0)
        {
            sample->Release();
            buf->Release();
            return preRc;
        }
        hr = g_dec->ProcessInput(0, sample, 0);
    }
    sample->Release();
    buf->Release();
    if (hr == MF_E_NOTACCEPTING) return gotBefore ? 0 : 1;
    if (FAILED(hr)) return -3;

    bool gotAfter = false;
    int rc = DrainOutputFrames(out, cap, outLen, outW, outH, &gotAfter);
    if (rc < 0) return rc;
    return (gotAfter || gotBefore) ? 0 : 1;
}

extern "C" __declspec(dllexport) void NlvDecStop()
{
    std::lock_guard<std::recursive_mutex> lk(g_decMutex);
    if (g_dec)
    {
        g_dec->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        g_dec->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    }
    g_dec.Reset();
    g_nv12.clear();
    g_nv12.shrink_to_fit();
    g_outW = g_outH = g_outStride = 0;
    if (g_mfStarted) { MFShutdown(); g_mfStarted = false; }
    if (g_comInit)
    {
        if (g_comInitTid == GetCurrentThreadId()) CoUninitialize();
        g_comInit = false;
        g_comInitTid = 0;
    }
}
