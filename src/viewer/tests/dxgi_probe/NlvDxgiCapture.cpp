#include <windows.h>
#include <dxgi1_2.h>
#include <d3d11.h>
#include <wincodec.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <strmif.h>
#include <mferror.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <vector>
#include <deque>
#include <cstdio>
#include <cstdarg>
#include <cwchar>
#include <cstring>
#include <thread>
#include <atomic>
#include <mutex>
#include <timeapi.h>

using Microsoft::WRL::ComPtr;

extern "C" __declspec(dllexport) void NlvDxgiStop();
extern "C" __declspec(dllexport) void NlvDxgiForceKeyframe();

static std::recursive_mutex g_capMutex;
static ComPtr<ID3D11Device> g_device;
static ComPtr<ID3D11DeviceContext> g_context;
static ComPtr<IDXGIOutputDuplication> g_dupl;
static ComPtr<IDXGIOutput1> g_out1;
static ComPtr<ID3D11Texture2D> g_staging;
static ComPtr<IWICImagingFactory> g_wic;
static UINT g_w = 0, g_h = 0;
static int g_left = 0, g_top = 0;
static double g_cursorScale = 1.0;
static bool g_composeCursor = true;
static HDC g_cursorDc = NULL;
static HBITMAP g_cursorDib = NULL;
static void* g_cursorBits = NULL;
static HGDIOBJ g_cursorOld = NULL;
static bool g_comInit = false;
static DWORD g_comInitTid = 0;
static std::vector<BYTE> g_bgr;
static std::vector<BYTE> g_jpeg(8 * 1024 * 1024);
static std::vector<BYTE> g_png(32 * 1024 * 1024);

// ---- 5B: Media Foundation H.264 (Intel QSV) ----
static bool g_mfStarted = false;
static bool g_h264 = false;
static ComPtr<IMFTransform> g_enc;
static ComPtr<IMFMediaEventGenerator> g_gen;
static std::vector<BYTE> g_nv12;
static bool g_encCanFeed = false;
static ULONGLONG g_frameIndex = 0;
static ULONGLONG g_lastHash = 0;
static bool g_haveHash = false;
static MFT_OUTPUT_STREAM_INFO g_outInfo = {};
static ULONGLONG g_fedFrames = 0, g_outFrames = 0;
static bool g_tailPushed = false;
static int g_tailFeeds = 0;
static int g_tailTries = 0;
static int g_tailFails = 0;
static LONGLONG g_lastRealFeedMs = 0, g_lastOutMs = 0, g_lastFeedToOutMs = -1;
static bool g_timerRes = false;
static char g_encInfo[512] = {};
struct EncPacket
{
    std::vector<BYTE> data;
    int key = 0;
};
static std::deque<EncPacket> g_pkts;

// 异步 PNG：视频线程只做 12MB 快照，WIC 编码在后台线程；屏幕一动作就作废。
static std::mutex g_pngMutex;
static std::vector<BYTE> g_stillCopy;
static std::vector<BYTE> g_stillPng(12 * 1024 * 1024);
static std::thread g_stillThread;
static std::atomic<int> g_stillState(0);   // 0=idle 1=running 2=ready 3=cancelled/failed
static std::atomic<bool> g_stillCancel(false);
static int g_stillLen = 0;

static int EncodeJpeg(const BYTE* bgra, UINT pitch, BYTE* out, int cap, int* outLen)
{
    // 鍚屼笂锛氭棫 EOI 娈嬬暀鍦ㄥ熬閮ㄤ細璁?8MB 鍊掓壂鍛戒腑鏃х粨灏撅紝甯︿笂灏鹃殢鍨冨溇銆?
    memset(g_jpeg.data(), 0, g_jpeg.size());
    g_bgr.resize((size_t)g_w * g_h * 3);
    for (UINT y = 0; y < g_h; y++)
    {
        const BYTE* src = bgra + (size_t)y * pitch;
        BYTE* dst = g_bgr.data() + (size_t)y * g_w * 3;
        for (UINT x = 0; x < g_w; x++)
        {
            dst[x * 3 + 0] = src[x * 4 + 0];
            dst[x * 3 + 1] = src[x * 4 + 1];
            dst[x * 3 + 2] = src[x * 4 + 2];
        }
    }

    ComPtr<IWICStream> stream;
    HRESULT hr = g_wic->CreateStream(&stream);
    if (FAILED(hr)) return hr;
    hr = stream->InitializeFromMemory(g_jpeg.data(), (DWORD)g_jpeg.size());
    if (FAILED(hr)) return hr;

    ComPtr<IWICBitmapEncoder> enc;
    hr = g_wic->CreateEncoder(GUID_ContainerFormatJpeg, nullptr, &enc);
    if (FAILED(hr)) return hr;
    hr = enc->Initialize(stream.Get(), WICBitmapEncoderNoCache);
    if (FAILED(hr)) return hr;

    ComPtr<IWICBitmapFrameEncode> frame;
    ComPtr<IPropertyBag2> props;
    hr = enc->CreateNewFrame(&frame, &props);
    if (FAILED(hr)) return hr;
    PROPBAG2 opt = {};
    opt.pstrName = const_cast<LPOLESTR>(L"ImageQuality");
    VARIANT v; VariantInit(&v); v.vt = VT_R4; v.fltVal = 0.8f;
    props->Write(1, &opt, &v);
    hr = frame->Initialize(props.Get());
    if (FAILED(hr)) return hr;
    frame->SetSize(g_w, g_h);
    WICPixelFormatGUID fmt = GUID_WICPixelFormat24bppBGR;
    frame->SetPixelFormat(&fmt);
    hr = frame->WritePixels(g_h, g_w * 3, (UINT)g_bgr.size(), g_bgr.data());
    if (FAILED(hr)) return hr;
    hr = frame->Commit();
    if (FAILED(hr)) return hr;
    hr = enc->Commit();
    if (FAILED(hr)) return hr;
    hr = stream->Commit(STGC_DEFAULT);
    if (FAILED(hr)) return hr;

    // WIC InitializeFromMemory 鐨?Stat 杩斿洖鐨勬槸缂撳啿鍖哄ぇ灏忥紝涓嶆槸瀹為檯鍐欏叆闀垮害锛?    // JPEG 浠?FFD9 缁撴潫锛屼粠灏鹃儴鎵?EOI 寰楀埌鐪熷疄闀垮害銆?
    int end = -1;
    for (int i = (int)g_jpeg.size() - 2; i >= 0; i--)
    {
        if (g_jpeg[i] == 0xFF && g_jpeg[i + 1] == 0xD9) { end = i + 2; break; }
    }
    if (end <= 0) return E_FAIL;
    if (end > cap) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    memcpy(out, g_jpeg.data(), end);
    *outLen = end;
    return S_OK;
}

static int EncodePng(IWICImagingFactory* wic, const BYTE* bgra, UINT pitch,
    BYTE* out, int cap, int* outLen)
{
    std::lock_guard<std::mutex> lock(g_pngMutex);
    // 蹇呴』娓呯┖锛歐IC 浠庣紦鍐插尯澶撮儴鍐欙紝鏂?PNG 鍙樼煭鏃舵棫 IEND 浼氱暀鍦ㄥ熬閮紝
    // 鍊掓壂浼氬懡涓棫 IEND锛屽鑷撮暱搴﹀彧澧炰笉鍑忋€佹妸鏃ф暟鎹熬宸翠竴璧峰彂鍑哄幓銆?
    memset(g_png.data(), 0, g_png.size());
    g_bgr.resize((size_t)g_w * g_h * 3);
    for (UINT y = 0; y < g_h; y++)
    {
        const BYTE* src = bgra + (size_t)y * pitch;
        BYTE* dst = g_bgr.data() + (size_t)y * g_w * 3;
        for (UINT x = 0; x < g_w; x++)
        {
            dst[x * 3 + 0] = src[x * 4 + 0];
            dst[x * 3 + 1] = src[x * 4 + 1];
            dst[x * 3 + 2] = src[x * 4 + 2];
        }
    }

    ComPtr<IWICStream> stream;
    HRESULT hr = wic->CreateStream(&stream);
    if (FAILED(hr)) return hr;
    hr = stream->InitializeFromMemory(g_png.data(), (DWORD)g_png.size());
    if (FAILED(hr)) return hr;

    ComPtr<IWICBitmapEncoder> enc;
    hr = wic->CreateEncoder(GUID_ContainerFormatPng, nullptr, &enc);
    if (FAILED(hr)) return hr;
    hr = enc->Initialize(stream.Get(), WICBitmapEncoderNoCache);
    if (FAILED(hr)) return hr;

    ComPtr<IWICBitmapFrameEncode> frame;
    ComPtr<IPropertyBag2> props;
    hr = enc->CreateNewFrame(&frame, &props);
    if (FAILED(hr)) return hr;
    hr = frame->Initialize(props.Get());
    if (FAILED(hr)) return hr;
    frame->SetSize(g_w, g_h);
    WICPixelFormatGUID fmt = GUID_WICPixelFormat24bppBGR;
    hr = frame->SetPixelFormat(&fmt);
    if (FAILED(hr)) return hr;
    hr = frame->WritePixels(g_h, g_w * 3, (UINT)g_bgr.size(), g_bgr.data());
    if (FAILED(hr)) return hr;
    hr = frame->Commit();
    if (FAILED(hr)) return hr;
    hr = enc->Commit();
    if (FAILED(hr)) return hr;
    hr = stream->Commit(STGC_DEFAULT);
    if (FAILED(hr)) return hr;

    // PNG 浠?IEND 鍧楃粨鏉燂細type(4) + crc(4)銆?
    int end = -1;
    for (int i = (int)g_png.size() - 8; i >= 0; i--)
    {
        if (g_png[i] == 'I' && g_png[i+1] == 'E' && g_png[i+2] == 'N' && g_png[i+3] == 'D')
        { end = i + 8; break; }
    }
    if (end <= 0) return E_FAIL;
    if (end > cap) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    memcpy(out, g_png.data(), end);
    *outLen = end;
    return S_OK;
}

static const BYTE* ComposeCursor(const BYTE* src, UINT pitch)
{
    if (!g_cursorBits || !g_cursorDc) return src;
    BYTE* dst = (BYTE*)g_cursorBits;
    for (UINT y = 0; y < g_h; y++)
        memcpy(dst + (size_t)y * g_w * 4, src + (size_t)y * pitch, (size_t)g_w * 4);

    CURSORINFO ci = { sizeof(CURSORINFO) };
    if (g_composeCursor && GetCursorInfo(&ci) && (ci.flags & CURSOR_SHOWING))
    {
        int lx = ci.ptScreenPos.x - g_left;
        int ly = ci.ptScreenPos.y - g_top;
        if (lx > -128 && ly > -128 && lx < (int)g_w + 128 && ly < (int)g_h + 128)
        {
            ICONINFO ii = {};
            if (GetIconInfo(ci.hCursor, &ii))
            {
                int cw = 32, ch = 32;
                BITMAP bm;
                if (ii.hbmColor && GetObject(ii.hbmColor, sizeof(bm), &bm))
                { cw = bm.bmWidth; ch = bm.bmHeight; }
                else if (ii.hbmMask && GetObject(ii.hbmMask, sizeof(bm), &bm))
                { cw = bm.bmWidth; ch = bm.bmHeight / 2; }
                int dw = (int)(cw * g_cursorScale);
                int dh = (int)(ch * g_cursorScale);
                // DN-11: 光标热点坐标同步按 g_cursorScale 缩放
                int hx = (int)(ii.xHotspot * g_cursorScale);
                int hy = (int)(ii.yHotspot * g_cursorScale);
                DrawIconEx(g_cursorDc, lx - hx, ly - hy,
                    ci.hCursor, dw, dh, 0, NULL, DI_NORMAL);
                if (ii.hbmColor) DeleteObject(ii.hbmColor);
                if (ii.hbmMask) DeleteObject(ii.hbmMask);
            }
        }
    }
    return dst;
}

// BT.709 limited range BGRA -> NV12（DN-04: 偶数宽高保护，防止奇数分辨率堆越界）
static void BgraToNv12(const BYTE* src, int w, int h, UINT srcPitch, BYTE* dst)
{
    int ew = w & ~1;
    int eh = h & ~1;
    if (ew <= 0 || eh <= 0) return;
    BYTE* yp = dst;
    BYTE* uv = dst + (size_t)w * h;
    for (int y = 0; y < h; y++)
    {
        const BYTE* s = src + (size_t)y * srcPitch;
        BYTE* d = yp + (size_t)y * w;
        for (int x = 0; x < w; x++)
        {
            int b = s[x * 4 + 0], g = s[x * 4 + 1], r = s[x * 4 + 2];
            int yv = ((47 * r + 157 * g + 16 * b + 128) >> 8) + 16;
            d[x] = (BYTE)(yv < 16 ? 16 : yv > 235 ? 235 : yv);
        }
    }
    for (int y = 0; y < eh; y += 2)
    {
        const BYTE* s0 = src + (size_t)y * srcPitch;
        const BYTE* s1 = s0 + srcPitch;
        BYTE* d = uv + (size_t)(y / 2) * w;
        for (int x = 0; x < ew; x += 2)
        {
            int b = s0[x*4] + s0[x*4+4] + s1[x*4] + s1[x*4+4];
            int g = s0[x*4+1] + s0[x*4+5] + s1[x*4+1] + s1[x*4+5];
            int r = s0[x*4+2] + s0[x*4+6] + s1[x*4+2] + s1[x*4+6];
            int u = ((-26 * r - 86 * g + 112 * b + 512) >> 10) + 128;
            int v = ((112 * r - 102 * g - 10 * b + 512) >> 10) + 128;
            d[x] = (BYTE)(u < 16 ? 16 : u > 240 ? 240 : u);
            d[x + 1] = (BYTE)(v < 16 ? 16 : v > 240 ? 240 : v);
        }
    }
}

static ULONGLONG HashBgra(const BYTE* p, size_t bytes)
{
    ULONGLONG h = 1469598103934665603ULL;
    size_t n = bytes / 8;
    const ULONGLONG* q = (const ULONGLONG*)p;
    for (size_t i = 0; i < n; i++) { h ^= q[i]; h *= 1099511628211ULL; }
    return h;
}

static bool HasIdr(const BYTE* p, DWORD len)
{
    for (DWORD i = 0; i + 4 < len; )
    {
        if (p[i] == 0 && p[i+1] == 0)
        {
            DWORD sc = 0;
            if (p[i+2] == 1) sc = 3;
            else if (p[i+2] == 0 && p[i+3] == 1) sc = 4;
            if (sc)
            {
                int t = p[i + sc] & 0x1f;
                if (t == 5) return true;
                i += sc + 1;
                continue;
            }
        }
        i++;
    }
    return false;
}

static int StartCapture(int targetLeft, int targetTop,
    int targetWidth, int targetHeight, double cursorScale)
{
    // DN-03: 清理旧实例并严格按 (left, top, width, height) 四元组精确匹配，命中即 break，绝不抓错物理隐私屏
    NlvDxgiStop();
    g_left = targetLeft;
    g_top = targetTop;
    g_cursorScale = cursorScale > 0 ? cursorScale : 1.0;
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    g_comInit = SUCCEEDED(hr);
    g_comInitTid = g_comInit ? GetCurrentThreadId() : 0;

    ComPtr<IDXGIFactory1> factory;
    hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) { NlvDxgiStop(); return 1; }

    ComPtr<IDXGIAdapter1> chosenAdapter;
    ComPtr<IDXGIOutput> chosenOutput;
    bool exactFound = false;
    for (UINT ai = 0; !exactFound; ai++)
    {
        ComPtr<IDXGIAdapter1> ad;
        hr = factory->EnumAdapters1(ai, &ad);
        if (hr == DXGI_ERROR_NOT_FOUND || FAILED(hr)) break;
        for (UINT oi = 0; ; oi++)
        {
            ComPtr<IDXGIOutput> out;
            hr = ad->EnumOutputs(oi, &out);
            if (hr == DXGI_ERROR_NOT_FOUND || FAILED(hr)) break;
            DXGI_OUTPUT_DESC od;
            out->GetDesc(&od);
            if (!od.AttachedToDesktop) continue;
            long left = od.DesktopCoordinates.left;
            long top = od.DesktopCoordinates.top;
            long width = od.DesktopCoordinates.right - od.DesktopCoordinates.left;
            long height = od.DesktopCoordinates.bottom - od.DesktopCoordinates.top;
            bool posMatch = (left == targetLeft && top == targetTop);
            bool sizeMatch = (targetWidth <= 0 || width == targetWidth) &&
                             (targetHeight <= 0 || height == targetHeight);
            if (posMatch && sizeMatch)
            {
                chosenAdapter = ad;
                chosenOutput = out;
                exactFound = true;
                break;
            }
        }
    }
    if (!chosenOutput) { NlvDxgiStop(); return 2; }

    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_10_0;
    hr = D3D11CreateDevice(chosenAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0,
        nullptr, 0, D3D11_SDK_VERSION, &g_device, &fl, &g_context);
    if (FAILED(hr)) { NlvDxgiStop(); return 3; }

    if (FAILED(chosenOutput.As(&g_out1))) { NlvDxgiStop(); return 4; }
    hr = g_out1->DuplicateOutput(g_device.Get(), &g_dupl);
    if (FAILED(hr)) { NlvDxgiStop(); return 5; }

    DXGI_OUTDUPL_DESC dd;
    g_dupl->GetDesc(&dd);
    g_w = dd.ModeDesc.Width;
    g_h = dd.ModeDesc.Height;

    D3D11_TEXTURE2D_DESC sd = {};
    sd.Width = g_w; sd.Height = g_h; sd.MipLevels = 1; sd.ArraySize = 1;
    sd.Format = dd.ModeDesc.Format;
    sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    hr = g_device->CreateTexture2D(&sd, nullptr, &g_staging);
    if (FAILED(hr)) { NlvDxgiStop(); return 6; }

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = (LONG)g_w;
    bi.bmiHeader.biHeight = -(LONG)g_h;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    g_cursorDc = CreateCompatibleDC(NULL);
    g_cursorDib = CreateDIBSection(g_cursorDc, &bi, DIB_RGB_COLORS, &g_cursorBits, NULL, 0);
    if (g_cursorDib) g_cursorOld = SelectObject(g_cursorDc, g_cursorDib);

    hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&g_wic));
    if (FAILED(hr)) { NlvDxgiStop(); return 7; }
    return 0;
}

static LONGLONG QpcMs()
{
    LARGE_INTEGER f, c;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return f.QuadPart > 0 ? c.QuadPart * 1000 / f.QuadPart : 0;
}

static void InfoAppend(const char* fmt, ...)
{
    size_t used = strlen(g_encInfo);
    if (used + 1 >= sizeof(g_encInfo)) return;
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(g_encInfo + used, sizeof(g_encInfo) - used, fmt, ap);
    va_end(ap);
}

static HRESULT SetCodecBool(ICodecAPI* c, const GUID& g, BOOL on)
{
    VARIANT v;
    VariantInit(&v);
    v.vt = VT_BOOL;
    v.boolVal = on ? VARIANT_TRUE : VARIANT_FALSE;
    HRESULT hr = c->SetValue(&g, &v);
    VariantClear(&v);
    return hr;
}

static HRESULT SetCodecU32(ICodecAPI* c, const GUID& g, ULONG value)
{
    VARIANT v;
    VariantInit(&v);
    v.vt = VT_UI4;
    v.ulVal = value;
    HRESULT hr = c->SetValue(&g, &v);
    VariantClear(&v);
    return hr;
}

static int StartH264Encoder(int bitrate)
{
    HRESULT hr = MFStartup(MF_VERSION);
    if (FAILED(hr)) return 20;
    g_mfStarted = true;
    if (!g_timerRes && timeBeginPeriod(1) == TIMERR_NOERROR) g_timerRes = true;

    MFT_REGISTER_TYPE_INFO inInfo = { MFMediaType_Video, MFVideoFormat_NV12 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, MFVideoFormat_H264 };
    IMFActivate** acts = nullptr;
    UINT32 count = 0;
    hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER,
        MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_ASYNCMFT,
        &inInfo, &outInfo, &acts, &count);
    if (FAILED(hr) || count == 0) return 21;

    // Intel 浼樺厛锛屽叾浣欑‖浠剁紪鐮佸櫒锛圢VENC/AMF 绛夛級渚濇灏濊瘯锛?    // 浠讳綍涓€涓兘鍦ㄥ綋鍓嶅垎杈ㄧ巼/椹卞姩涓嬪畬鎴?SetOutput/SetInput 灏遍噰鐢ㄣ€?
    std::vector<UINT32> order;
    for (UINT32 i = 0; i < count; i++)
    {
        LPWSTR name = nullptr;
        acts[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &name, nullptr);
        if (name && wcsstr(name, L"Intel") != nullptr) order.push_back(i);
        CoTaskMemFree(name);
    }
    for (UINT32 i = 0; i < count; i++)
    {
        LPWSTR name = nullptr;
        acts[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &name, nullptr);
        bool intel = name && wcsstr(name, L"Intel") != nullptr;
        CoTaskMemFree(name);
        if (!intel) order.push_back(i);
    }

    int lastErr = 21;
    HRESULT mfLowHr = E_FAIL;
    for (size_t oi = 0; oi < order.size(); oi++)
    {
        IMFActivate* pick = acts[order[oi]];
        g_enc.Reset();
        g_gen.Reset();
        pick->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, 1);
        hr = pick->ActivateObject(IID_PPV_ARGS(&g_enc));
        if (FAILED(hr)) { lastErr = 22; continue; }

        {
            IMFAttributes* attrs = nullptr;
            if (SUCCEEDED(g_enc->GetAttributes(&attrs)))
            {
                attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, 1);
                mfLowHr = attrs->SetUINT32(MF_LOW_LATENCY, 1);
                attrs->Release();
            }
        }

        ComPtr<IMFMediaType> ot;
        if (FAILED(MFCreateMediaType(&ot))) { lastErr = 23; continue; }
        ot->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        ot->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        MFSetAttributeSize(ot.Get(), MF_MT_FRAME_SIZE, g_w, g_h);
        MFSetAttributeRatio(ot.Get(), MF_MT_FRAME_RATE, 30, 1);
        MFSetAttributeRatio(ot.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        ot->SetUINT32(MF_MT_AVG_BITRATE, bitrate > 0 ? (UINT32)bitrate : 24000000);
        ot->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
        ot->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        hr = g_enc->SetOutputType(0, ot.Get(), 0);
        if (FAILED(hr)) { lastErr = 24; continue; }

        ComPtr<IMFMediaType> it;
        if (FAILED(MFCreateMediaType(&it))) { lastErr = 25; continue; }
        it->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        it->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
        MFSetAttributeSize(it.Get(), MF_MT_FRAME_SIZE, g_w, g_h);
        MFSetAttributeRatio(it.Get(), MF_MT_FRAME_RATE, 30, 1);
        MFSetAttributeRatio(it.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        it->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        hr = g_enc->SetInputType(0, it.Get(), 0);
        if (FAILED(hr)) { lastErr = 26; continue; }

        g_encInfo[0] = 0;
        ICodecAPI* codec = nullptr;
        if (SUCCEEDED(g_enc->QueryInterface(IID_PPV_ARGS(&codec))))
        {
            // BOOL 属性必须 VT_BOOL；BPictureCount/GOP 才是 UINT32。
            HRESULT hb = SetCodecU32(codec, CODECAPI_AVEncMPVDefaultBPictureCount, 0);
            HRESULT hl = SetCodecBool(codec, CODECAPI_AVLowLatencyMode, TRUE);
            HRESULT hr2 = SetCodecBool(codec, CODECAPI_AVEncCommonRealTime, TRUE);
            HRESULT hr2u = E_NOTIMPL;
            if (FAILED(hr2))
                hr2u = SetCodecU32(codec, CODECAPI_AVEncCommonRealTime, 1);
            HRESULT hg = SetCodecU32(codec, CODECAPI_AVEncMPVGOPSize, 60);
            InfoAppend("low=0x%08lX real=0x%08lX real32=0x%08lX b=0x%08lX "
                "gop=0x%08lX mf=0x%08lX timer=%d",
                (unsigned long)hl, (unsigned long)hr2, (unsigned long)hr2u,
                (unsigned long)hb, (unsigned long)hg, (unsigned long)mfLowHr,
                g_timerRes ? 1 : 0);
            codec->Release();
        }
        else InfoAppend("codecapi=none mf=0x%08lX timer=%d",
            (unsigned long)mfLowHr, g_timerRes ? 1 : 0);

        hr = g_enc->QueryInterface(IID_PPV_ARGS(&g_gen));
        if (FAILED(hr)) { lastErr = 27; continue; }

        g_enc->GetOutputStreamInfo(0, &g_outInfo);
        g_enc->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        g_enc->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        g_enc->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

        lastErr = 0;
        break;
    }

    for (UINT32 i = 0; i < count; i++) acts[i]->Release();
    CoTaskMemFree(acts);
    if (lastErr != 0)
    {
        g_enc.Reset();
        g_gen.Reset();
        return lastErr;
    }

    g_nv12.resize((size_t)g_w * g_h * 3 / 2);
    g_pkts.clear();
    g_encCanFeed = false;
    g_frameIndex = 0;
    g_fedFrames = g_outFrames = 0;
    g_tailPushed = false;
    g_tailFeeds = 0;
    g_tailTries = 0;
    g_tailFails = 0;
    g_haveHash = false;
    g_h264 = true;
    return 0;
}

static void HandleOutputEvent()
{
    MFT_OUTPUT_DATA_BUFFER od = {};
    od.dwStreamID = 0;
    IMFSample* os = nullptr;
    IMFMediaBuffer* ob = nullptr;
    if (!(g_outInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES))
    {
        MFCreateMemoryBuffer(g_outInfo.cbSize ? g_outInfo.cbSize : 4 * 1024 * 1024, &ob);
        MFCreateSample(&os);
        os->AddBuffer(ob);
        od.pSample = os;
    }
    DWORD st = 0;
    HRESULT ohr = g_enc->ProcessOutput(0, 1, &od, &st);
    if (ohr == MF_E_TRANSFORM_STREAM_CHANGE)
    {
        IMFMediaType* nt = nullptr;
        if (SUCCEEDED(g_enc->GetOutputAvailableType(0, 0, &nt)))
        {
            g_enc->SetOutputType(0, nt, 0);
            nt->Release();
        }
    }
    else if (SUCCEEDED(ohr) && od.pSample)
    {
        // DN-04: 使用 ConvertToContiguousBuffer 避免多 Buffer IDR 帧截断
        IMFMediaBuffer* use = nullptr;
        if (SUCCEEDED(od.pSample->ConvertToContiguousBuffer(&use)))
        {
            DWORD len = 0;
            use->GetCurrentLength(&len);
            BYTE* p = nullptr;
            DWORD c = 0;
            if (len > 0 && SUCCEEDED(use->Lock(&p, &c, nullptr)))
            {
                EncPacket pkt;
                pkt.data.assign(p, p + len);
                pkt.key = HasIdr(p, len) ? 1 : 0;
                if (g_pkts.size() >= 4)
                {
                    g_pkts.pop_front();
                    // DN-04: 满队列丢弃参考帧后主动请求关键帧恢复参考链，防止长期花屏
                    NlvDxgiForceKeyframe();
                }
                g_pkts.push_back(std::move(pkt));
                g_outFrames++;
                g_lastOutMs = QpcMs();
                if (g_lastRealFeedMs > 0)
                    g_lastFeedToOutMs = g_lastOutMs - g_lastRealFeedMs;
                use->Unlock();
            }
            use->Release();
        }
    }
    if (od.pSample) od.pSample->Release();
    if (od.pEvents) od.pEvents->Release();
    if (ob) ob->Release();
}

static bool FeedNv12(bool tail = false)
{
    if (!tail) g_tailPushed = false;
    IMFMediaBuffer* buf = nullptr;
    IMFSample* sample = nullptr;
    if (FAILED(MFCreateMemoryBuffer((DWORD)g_nv12.size(), &buf))) return false;
    BYTE* p = nullptr;
    if (FAILED(buf->Lock(&p, nullptr, nullptr))) { buf->Release(); return false; }
    memcpy(p, g_nv12.data(), g_nv12.size());
    buf->Unlock();
    buf->SetCurrentLength((DWORD)g_nv12.size());
    if (FAILED(MFCreateSample(&sample))) { buf->Release(); return false; }
    sample->AddBuffer(buf);
    sample->SetSampleTime((LONGLONG)g_frameIndex * 333333);
    sample->SetSampleDuration(333333);
    HRESULT hr = g_enc->ProcessInput(0, sample, 0);
    sample->Release();
    buf->Release();
    if (FAILED(hr)) return false;
    g_frameIndex++;
    g_fedFrames++;
    if (!tail) g_lastRealFeedMs = QpcMs();
    if (tail) { g_tailPushed = true; g_tailFeeds++; }
    return true;
}

static int PopPacket(BYTE* out, int cap, int* outLen, int* keyframe)
{
    if (g_pkts.empty()) return 3;
    EncPacket& pkt = g_pkts.front();
    if ((int)pkt.data.size() > cap) { g_pkts.pop_front(); return -14; }
    memcpy(out, pkt.data.data(), pkt.data.size());
    *outLen = (int)pkt.data.size();
    *keyframe = pkt.key;
    g_pkts.pop_front();
    return 0;
}

/// <summary>
/// 鍙帓绌哄凡鏈夎緭鍑猴紝涓嶅杺鏂板抚銆傛闈㈤潤姝紙AcquireNextFrame 瓒呮椂锛夋椂涔熻璋冪敤锛?/// 鍚﹀垯鏈€鍚庝竴甯т細涓€鐩存唻鍦ㄧ紪鐮佸櫒/闃熷垪閲岋紝琛ㄧ幇涓衡€滄帀灏惧瓧銆侀紶鏍囨參鍗婃媿鈥濄€?/// </summary>
static int DrainEncoder(BYTE* out, int cap, int* outLen, int* keyframe)
{
    for (;;)
    {
        ComPtr<IMFMediaEvent> ev;
        HRESULT hr = g_gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
        if (hr == MF_E_NO_EVENTS_AVAILABLE) break;
        if (FAILED(hr)) break;
        MediaEventType type = MEUnknown;
        ev->GetType(&type);
        if (type == METransformNeedInput) g_encCanFeed = true;
        else if (type == METransformHaveOutput) HandleOutputEvent();
    }
    return PopPacket(out, cap, outLen, keyframe);
}

static void PumpEncoderEvents(DWORD ms)
{
    ULONGLONG end = GetTickCount64() + (ULONGLONG)ms;
    while (GetTickCount64() < end)
    {
        ComPtr<IMFMediaEvent> ev;
        HRESULT hr = g_gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
        if (hr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(1); continue; }
        if (FAILED(hr)) break;
        MediaEventType type = MEUnknown;
        ev->GetType(&type);
        if (type == METransformNeedInput) g_encCanFeed = true;
        else if (type == METransformHaveOutput) HandleOutputEvent();
    }
}

static int PumpEncoder(BYTE* out, int cap, int* outLen, int* keyframe)
{
    ULONGLONG start = GetTickCount64();
    while (!g_encCanFeed && GetTickCount64() - start < 8)
    {
        ComPtr<IMFMediaEvent> ev;
        HRESULT hr = g_gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
        if (hr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(1); continue; }
        if (FAILED(hr)) break;
        MediaEventType type = MEUnknown;
        ev->GetType(&type);
        if (type == METransformNeedInput) { g_encCanFeed = true; break; }
        if (type == METransformHaveOutput) HandleOutputEvent();
    }
    if (g_encCanFeed && FeedNv12(false)) g_encCanFeed = false;

    if (!g_encCanFeed && g_pkts.empty())
    {
        ULONGLONG after = GetTickCount64();
        while (g_pkts.empty() && GetTickCount64() - after < 10)
        {
            ComPtr<IMFMediaEvent> ev;
            HRESULT hr = g_gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(1); continue; }
            if (FAILED(hr)) break;
            MediaEventType type = MEUnknown;
            ev->GetType(&type);
            if (type == METransformNeedInput) g_encCanFeed = true;
            else if (type == METransformHaveOutput) HandleOutputEvent();
        }
    }
    return DrainEncoder(out, cap, outLen, keyframe);
}

extern "C" __declspec(dllexport) int NlvDxgiStart(int targetLeft, int targetTop,
    int targetWidth, int targetHeight, int quality, double cursorScale)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    (void)quality;
    return StartCapture(targetLeft, targetTop, targetWidth, targetHeight, cursorScale);
}

extern "C" __declspec(dllexport) int NlvDxgiStartH264(int targetLeft, int targetTop,
    int targetWidth, int targetHeight, int bitrate, double cursorScale)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    int rc = StartCapture(targetLeft, targetTop, targetWidth, targetHeight, cursorScale);
    if (rc != 0) return rc;
    rc = StartH264Encoder(bitrate);
    if (rc != 0)
    {
        NlvDxgiStop();
        return rc;
    }
    return 0;
}

static bool AcquireMapped(DXGI_OUTDUPL_FRAME_INFO* fi, ComPtr<IDXGIResource>* res,
    ComPtr<ID3D11Texture2D>* tex, int timeoutMs, int* rc)
{
    if (!g_dupl)
    {
        if (!g_out1) { *rc = -1; return false; }
        HRESULT dr = g_out1->DuplicateOutput(g_device.Get(), &g_dupl);
        if (FAILED(dr) || !g_dupl) { *rc = -2; return false; }
        DXGI_OUTDUPL_DESC dd = {};
        g_dupl->GetDesc(&dd);
        if (dd.ModeDesc.Width != g_w || dd.ModeDesc.Height != g_h)
        {
            g_dupl.Reset();
            *rc = -2;
            return false;
        }
    }
    HRESULT hr = g_dupl->AcquireNextFrame((DWORD)timeoutMs, fi, res->GetAddressOf());
    if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
    {
        g_dupl.Reset();
        HRESULT dr = g_out1 ? g_out1->DuplicateOutput(g_device.Get(), &g_dupl) : E_FAIL;
        if (SUCCEEDED(dr) && g_dupl)
        {
            // DN-03: 重建 duplication 后校验分辨率，若已变更立即返 -2 让上层重建 staging/编码管线
            DXGI_OUTDUPL_DESC dd = {};
            g_dupl->GetDesc(&dd);
            if (dd.ModeDesc.Width != g_w || dd.ModeDesc.Height != g_h)
            {
                g_dupl.Reset();
                *rc = -2;
                return false;
            }
            hr = g_dupl->AcquireNextFrame((DWORD)timeoutMs, fi, res->GetAddressOf());
        }
    }
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) { *rc = 1; return false; }
    if (FAILED(hr)) { *rc = -2; return false; }
    ComPtr<ID3D11Texture2D> t;
    if (FAILED((*res).As(&t))) { g_dupl->ReleaseFrame(); *rc = -3; return false; }
    *tex = t;
    return true;
}

extern "C" __declspec(dllexport) int NlvDxgiFrame(BYTE* buf, int cap, int* outLen,
    int* outW, int* outH, int timeoutMs)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!buf || cap <= 0 || !g_context || !g_staging) return -1;
    DXGI_OUTDUPL_FRAME_INFO fi;
    ComPtr<IDXGIResource> res;
    ComPtr<ID3D11Texture2D> tex;
    int rc = 0;
    if (!AcquireMapped(&fi, &res, &tex, timeoutMs, &rc)) return rc;

    rc = -4;
    g_context->CopyResource(g_staging.Get(), tex.Get());
    D3D11_MAPPED_SUBRESOURCE map;
    if (SUCCEEDED(g_context->Map(g_staging.Get(), 0, D3D11_MAP_READ, 0, &map)))
    {
        int len = 0;
        const BYTE* pixels = ComposeCursor((const BYTE*)map.pData, map.RowPitch);
        UINT pitch = (pixels == (const BYTE*)g_cursorBits) ? g_w * 4 : map.RowPitch;
        HRESULT er = EncodeJpeg(pixels, pitch, buf, cap, &len);
        g_context->Unmap(g_staging.Get(), 0);
        if (SUCCEEDED(er)) { *outLen = len; *outW = (int)g_w; *outH = (int)g_h; rc = 0; }
    }
    g_dupl->ReleaseFrame();
    return rc;
}

extern "C" __declspec(dllexport) int NlvDxgiFrameH264(BYTE* buf, int cap, int* outLen,
    int* outW, int* outH, int timeoutMs, int* keyframe, unsigned long long* hash, int* changed)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!buf || cap <= 0 || !g_h264 || !g_context || !g_staging) return -1;
    *outLen = 0;
    *keyframe = 0;
    *changed = 0;

    DXGI_OUTDUPL_FRAME_INFO fi;
    ComPtr<IDXGIResource> res;
    ComPtr<ID3D11Texture2D> tex;
    int rc = 0;
    if (!AcquireMapped(&fi, &res, &tex, timeoutMs, &rc))
    {
        // DN-03: Only drain tail frames on WAIT_TIMEOUT (rc == 1); never swallow rc == -2 (ACCESS_LOST / mode change).
        if (rc == 1)
        {
            int d = DrainEncoder(buf, cap, outLen, keyframe);
            // 桌面已静止但编码器里还有已喂未吐的帧：先等一次输出事件，
            // 再不吐就补喂一帧重复 NV12，把最后一帧从异步管线里挤出来。
            if (d != 0 && g_fedFrames > g_outFrames)
            {
                PumpEncoderEvents(20);
                d = DrainEncoder(buf, cap, outLen, keyframe);
                if (d != 0 && !g_tailPushed)
                {
                    // 不再要求 g_encCanFeed：Intel MFT 有时要等下一帧输入才吐尾帧，
                    // 直接试喂重复帧；返回 MF_E_NOTACCEPTING 时下次循环再试。
                    g_tailTries++;
                    if (FeedNv12(true))
                    {
                        g_encCanFeed = false;
                        d = DrainEncoder(buf, cap, outLen, keyframe);
                    }
                    else g_tailFails++;
                }
            }
            if (d == 0)
            {
                *outW = (int)g_w;
                *outH = (int)g_h;
                if (hash) *hash = g_lastHash;
                *changed = 0;
                return 0;
            }
        }
        return rc;
    }

    g_context->CopyResource(g_staging.Get(), tex.Get());
    D3D11_MAPPED_SUBRESOURCE map;
    if (FAILED(g_context->Map(g_staging.Get(), 0, D3D11_MAP_READ, 0, &map)))
    {
        g_dupl->ReleaseFrame();
        return -4;
    }

    const BYTE* pixels = ComposeCursor((const BYTE*)map.pData, map.RowPitch);
    UINT pitch = (pixels == (const BYTE*)g_cursorBits) ? g_w * 4 : map.RowPitch;
    // Ignore bottom taskbar area for static-frame hash so clock/cursor blink does not suppress still PNG.
    int ignoreBottom = (int)g_h / 12;
    if (ignoreBottom < 64) ignoreBottom = 64;
    int hashRows = g_h > 160 ? (int)g_h - ignoreBottom : (int)g_h;
    ULONGLONG h = HashBgra(pixels, (size_t)g_w * hashRows * 4);
    bool same = g_haveHash && h == g_lastHash;
    BgraToNv12(pixels, (int)g_w, (int)g_h, pitch, g_nv12.data());
    g_context->Unmap(g_staging.Get(), 0);
    g_dupl->ReleaseFrame();

    g_lastHash = h;
    g_haveHash = true;
    if (hash) *hash = h;
    *outW = (int)g_w;
    *outH = (int)g_h;
    *changed = same ? 0 : 1;
    return PumpEncoder(buf, cap, outLen, keyframe);
}

extern "C" __declspec(dllexport) int NlvDxgiStill(BYTE* buf, int cap, int* outLen,
    int* outW, int* outH)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!buf || cap <= 0 || !g_cursorBits || !g_wic) return -1;
    int len = 0;
    HRESULT hr = EncodePng(g_wic.Get(), (const BYTE*)g_cursorBits, g_w * 4, buf, cap, &len);
    if (FAILED(hr)) return -2;
    *outLen = len;
    *outW = (int)g_w;
    *outH = (int)g_h;
    return 0;
}

extern "C" __declspec(dllexport) void NlvDxgiSetCursorCompose(int on)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    g_composeCursor = on != 0;
}

extern "C" __declspec(dllexport) int NlvDxgiFlushH264(BYTE* buf, int cap,
    int* outLen, int* outW, int* outH, int* keyframe)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!buf || cap <= 0 || !g_h264 || !g_gen) return -1;
    *outLen = 0;
    *keyframe = 0;
    *outW = (int)g_w;
    *outH = (int)g_h;
    int d = DrainEncoder(buf, cap, outLen, keyframe);
    if (d == 0) return 0;
    if (g_tailPushed || g_fedFrames <= g_outFrames) return d;
    // 桌面上没有新帧，但编码器里还有已喂未吐的最后一帧。
    // 补喂一帧重复 NV12，把它从异步管线挤出来。
    if (!FeedNv12(true)) return d;
    g_encCanFeed = false;
    d = DrainEncoder(buf, cap, outLen, keyframe);
    return d;
}

extern "C" __declspec(dllexport) int NlvDxgiEncoderTiming(long long* feedAgo,
    long long* outAgo, long long* feedToOut)
{
    LONGLONG now = QpcMs();
    if (feedAgo) *feedAgo = g_lastRealFeedMs > 0 ? now - g_lastRealFeedMs : -1;
    if (outAgo) *outAgo = g_lastOutMs > 0 ? now - g_lastOutMs : -1;
    if (feedToOut) *feedToOut = g_lastFeedToOutMs;
    return 0;
}

extern "C" __declspec(dllexport) int NlvDxgiEncoderInfo(BYTE* out, int cap)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!out || cap <= 0) return 0;
    char buf[640];
    snprintf(buf, sizeof(buf), "%s fed=%llu out=%llu tail=%d tailFeeds=%d",
        g_encInfo[0] ? g_encInfo : "none",
        (unsigned long long)g_fedFrames, (unsigned long long)g_outFrames,
        g_tailPushed ? 1 : 0, g_tailFeeds);
    int n = (int)strlen(buf);
    if (n > cap) n = cap;
    memcpy(out, buf, n);
    return n;
}

extern "C" __declspec(dllexport) void NlvDxgiForceKeyframe()
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!g_enc) return;
    ICodecAPI* codec = nullptr;
    if (SUCCEEDED(g_enc->QueryInterface(IID_PPV_ARGS(&codec))))
    {
        VARIANT v;
        VariantInit(&v);
        v.vt = VT_UI4;
        v.ulVal = 1;
        codec->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
        codec->Release();
    }
}

extern "C" __declspec(dllexport) int NlvDxgiStillStart()
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    if (!g_h264 || !g_cursorBits) return -1;
    if (g_stillState.load() == 1) return 1;
    if (g_stillThread.joinable()) g_stillThread.join();
    size_t bytes = (size_t)g_w * g_h * 4;
    try { g_stillCopy.resize(bytes); }
    catch (...) { return -1; }
    memcpy(g_stillCopy.data(), g_cursorBits, bytes);
    g_stillLen = 0;
    g_stillCancel.store(false);
    g_stillState.store(1);
    int w = (int)g_w, h = (int)g_h;
    try
    {
        g_stillThread = std::thread([w, h]()
        {
            HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            IWICImagingFactory* wic = nullptr;
            HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr,
                CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic));
            int len = 0;
            if (SUCCEEDED(hr) && wic)
            {
                hr = EncodePng(wic, g_stillCopy.data(), (UINT)w * 4,
                    g_stillPng.data(), (int)g_stillPng.size(), &len);
                wic->Release();
            }
            if (SUCCEEDED(co)) CoUninitialize();
            if (g_stillCancel.load() || FAILED(hr) || len <= 0)
            {
                g_stillState.store(3);
            }
            else
            {
                g_stillLen = len;
                g_stillState.store(2);
            }
        });
    }
    catch (...)
    {
        g_stillState.store(3);
        return -1;
    }
    return 0;
}

extern "C" __declspec(dllexport) int NlvDxgiStillPoll(BYTE* out, int cap,
    int* outLen, int* outW, int* outH)
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    int st = g_stillState.load();
    if (st == 1) return 1;
    if (st == 2)
    {
        if (g_stillLen <= 0 || g_stillLen > cap)
        {
            g_stillState.store(0);
            return -2;
        }
        memcpy(out, g_stillPng.data(), g_stillLen);
        *outLen = g_stillLen;
        *outW = (int)g_w;
        *outH = (int)g_h;
        g_stillState.store(0);
        return 0;
    }
    if (st == 3)
    {
        g_stillState.store(0);
        return -2;
    }
    return 3;
}

extern "C" __declspec(dllexport) void NlvDxgiStillCancel()
{
    int st = g_stillState.load();
    if (st == 1) g_stillCancel.store(true);
    else if (st == 2 || st == 3) g_stillState.store(0);
}

extern "C" __declspec(dllexport) void NlvDxgiStop()
{
    std::lock_guard<std::recursive_mutex> lk(g_capMutex);
    g_h264 = false;
    g_stillCancel.store(true);
    if (g_stillThread.joinable()) g_stillThread.join();
    g_stillState.store(0);
    if (g_enc)
    {
        // ACCESS_LOST/绠￠亾涓€旀椂 END_OF_STREAM 鍙兘姘镐箙绛夊緟锛涘紓姝?MFT 鐢?Shutdown
        // 鐩存帴鍏抽棴浜嬩欢闃熷垪锛屽啀閲婃斁锛岄伩鍏嶉€€鍑哄崱浣忔暟鍒嗛挓銆?
        ComPtr<IMFShutdown> sd;
        if (SUCCEEDED(g_enc.As(&sd))) sd->Shutdown();
        else g_enc->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    }
    g_gen.Reset();
    g_enc.Reset();
    if (g_mfStarted) { MFShutdown(); g_mfStarted = false; }
    if (g_timerRes) { timeEndPeriod(1); g_timerRes = false; }
    g_nv12.clear();
    g_nv12.shrink_to_fit();
    g_pkts.clear();
    g_haveHash = false;

    if (g_cursorDc && g_cursorOld) SelectObject(g_cursorDc, g_cursorOld);
    if (g_cursorDib) DeleteObject(g_cursorDib);
    if (g_cursorDc) DeleteDC(g_cursorDc);
    g_cursorOld = NULL; g_cursorDib = NULL; g_cursorDc = NULL; g_cursorBits = NULL;
    g_staging.Reset();
    g_dupl.Reset();
    g_out1.Reset();
    g_context.Reset();
    g_device.Reset();
    g_wic.Reset();
    if (g_comInit)
    {
        // DN-01: Only call CoUninitialize on the thread that initialized COM (never corrupt WPF STA UI thread).
        if (g_comInitTid == GetCurrentThreadId()) CoUninitialize();
        g_comInit = false;
        g_comInitTid = 0;
    }
}
