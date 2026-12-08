#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <wrl/client.h>
#include <vector>
#include <cstdio>

using Microsoft::WRL::ComPtr;

static bool g_comInit = false;
static bool g_mfStarted = false;
static ComPtr<IMFTransform> g_dec;
static MFT_OUTPUT_STREAM_INFO g_outInfo = {};
static int g_inW = 0, g_inH = 0;
static int g_outW = 0, g_outH = 0;
static LONGLONG g_ts = 0;
static std::vector<BYTE> g_nv12;

extern "C" __declspec(dllexport) void NlvDecStop();

// BT.709 limited range NV12 -> BGRA（与 A 端 BgraToNv12 的 709 矩阵一致）
static void Nv12ToBgra(const BYTE* src, int w, int h, BYTE* dst)
{
    const BYTE* yp = src;
    const BYTE* uv = src + (size_t)w * h;
    for (int y = 0; y < h; y++)
    {
        const BYTE* yrow = yp + (size_t)y * w;
        const BYTE* urow = uv + (size_t)(y / 2) * w;
        BYTE* d = dst + (size_t)y * w * 4;
        for (int x = 0; x < w; x++)
        {
            int c = (int)yrow[x] - 16;
            int dcol = (int)urow[(x & ~1)] - 128;
            int e = (int)urow[(x & ~1) + 1] - 128;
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

extern "C" __declspec(dllexport) int NlvDecStart(int w, int h)
{
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    g_comInit = SUCCEEDED(hr);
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
        // 低延迟必须在 SetInput/OutputType 之前设置，避免软解按默认缓冲策略初始化。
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
    UINT32 ow = 0, oh = 0;
    MFGetAttributeSize(ot.Get(), MF_MT_FRAME_SIZE, &ow, &oh);
    g_outW = (int)ow;
    g_outH = (int)oh;
    hr = g_dec->SetOutputType(0, ot.Get(), 0);
    if (FAILED(hr)) { NlvDecStop(); return 7; }

    g_dec->GetOutputStreamInfo(0, &g_outInfo);
    g_dec->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    g_dec->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    g_nv12.resize((size_t)g_outW * g_outH * 3 / 2);
    g_ts = 0;
    return 0;
}

extern "C" __declspec(dllexport) int NlvDecFrame(const BYTE* data, int len,
    BYTE* out, int cap, int* outLen, int* outW, int* outH)
{
    if (!g_dec || !data || len <= 0 || !out) return -1;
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
    HRESULT hr = g_dec->ProcessInput(0, sample, 0);
    sample->Release();
    buf->Release();
    if (hr == MF_E_NOTACCEPTING) return 1;
    if (FAILED(hr)) return -3;

    for (;;)
    {
        MFT_OUTPUT_DATA_BUFFER od = {};
        od.dwStreamID = 0;
        IMFMediaBuffer* ob = nullptr;
        IMFSample* os = nullptr;
        if (!(g_outInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES))
        {
            MFCreateMemoryBuffer(g_outInfo.cbSize ? g_outInfo.cbSize : (DWORD)(g_outW * g_outH * 2), &ob);
            MFCreateSample(&os);
            os->AddBuffer(ob);
            od.pSample = os;
        }
        DWORD st = 0;
        HRESULT ohr = g_dec->ProcessOutput(0, 1, &od, &st);
        if (ohr == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            if (od.pSample) od.pSample->Release();
            if (ob) ob->Release();
            return 1;
        }
        if (ohr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            if (od.pSample) od.pSample->Release();
            if (ob) ob->Release();
            IMFMediaType* nt = nullptr;
            if (SUCCEEDED(g_dec->GetOutputAvailableType(0, 0, &nt)))
            {
                UINT32 ow = 0, oh = 0;
                MFGetAttributeSize(nt, MF_MT_FRAME_SIZE, &ow, &oh);
                if (ow && oh) { g_outW = (int)ow; g_outH = (int)oh; g_nv12.resize((size_t)ow * oh * 3 / 2); }
                g_dec->SetOutputType(0, nt, 0);
                nt->Release();
            }
            continue;
        }
        if (FAILED(ohr))
        {
            if (od.pSample) od.pSample->Release();
            if (od.pEvents) od.pEvents->Release();
            if (ob) ob->Release();
            return -4;
        }

        int rc = 1;
        if (od.pSample)
        {
            IMFMediaBuffer* use = nullptr;
            if (SUCCEEDED(od.pSample->GetBufferByIndex(0, &use)))
            {
                DWORD n = 0;
                use->GetCurrentLength(&n);
                BYTE* q = nullptr;
                DWORD c = 0;
                if (n >= (DWORD)g_nv12.size() && SUCCEEDED(use->Lock(&q, &c, nullptr)))
                {
                    if ((int)((size_t)g_outW * g_outH * 4) <= cap)
                    {
                        Nv12ToBgra(q, g_outW, g_outH, out);
                        *outLen = g_outW * g_outH * 4;
                        *outW = g_outW;
                        *outH = g_outH;
                        rc = 0;
                    }
                    else rc = -5;
                    use->Unlock();
                }
                use->Release();
            }
        }
        if (od.pSample) od.pSample->Release();
        if (od.pEvents) od.pEvents->Release();
        if (ob) ob->Release();
        return rc;
    }
}

extern "C" __declspec(dllexport) void NlvDecStop()
{
    if (g_dec)
    {
        g_dec->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        g_dec->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    }
    g_dec.Reset();
    g_nv12.clear();
    g_nv12.shrink_to_fit();
    if (g_mfStarted) { MFShutdown(); g_mfStarted = false; }
    if (g_comInit) { CoUninitialize(); g_comInit = false; }
}
