using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace NewLanVnc.Audio
{
    /// <summary>
    /// 纯 C# 5.0 Windows Core Audio（WASAPI）COM Interop 引擎，零第三方 DLL 依赖：
    /// 1) 枚举本机活跃播放/录音端点（含自动识别 VB-Cable / VoiceMeeter / Virtual Audio 虚拟线）；
    /// 2) Loopback 捕获（抓取受控端系统/会议播放声音，输出标准 48kHz/16-bit/Stereo PCM）；
    /// 3) 麦克风捕获（优先通信角色启用系统 AEC/降噪，输出标准 48kHz/16-bit/Mono PCM）；
    /// 4) PCM 渲染播放（控制端播会议声音，或受控端注入虚拟麦渲染端，均支持 AUTOCONVERTPCM + 原生格式软转换双保险）。
    /// </summary>
    internal static class WasapiNative
    {
        public enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
        public enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }
        public enum AUDCLNT_SHAREMODE { AUDCLNT_SHAREMODE_SHARED = 0, AUDCLNT_SHAREMODE_EXCLUSIVE = 1 }

        public const uint DEVICE_STATE_ACTIVE = 0x00000001;
        public const uint STGM_READ = 0x00000000;
        public const uint CLSCTX_ALL = 0x17;

        public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;

        public const ushort WAVE_FORMAT_PCM = 1;
        public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
        public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

        public static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

        public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
        public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        // PKEY_Device_FriendlyName = {A45C254E-DF1C-4EFD-8020-67D146A850E0}, 14
        public static readonly PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPVARIANT
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr p;
            public IntPtr p2;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        public struct WAVEFORMATEXTENSIBLE
        {
            public WAVEFORMATEX Format;
            public ushort wValidBitsPerSample;
            public uint dwChannelMask;
            public Guid SubFormat;
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig]
            int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint pcDevices);
            [PreserveSig]
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig]
            int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig]
            int GetState(out uint pdwState);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint cProps);
            [PreserveSig]
            int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig]
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig]
            int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
            [PreserveSig]
            int Commit();
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            [PreserveSig]
            int Initialize(AUDCLNT_SHAREMODE shareMode, uint streamFlags, long hnsBufferDuration,
                long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            [PreserveSig]
            int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig]
            int GetStreamLatency(out long phnsLatency);
            [PreserveSig]
            int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig]
            int IsFormatSupported(AUDCLNT_SHAREMODE shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig]
            int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig]
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig]
            int Start();
            [PreserveSig]
            int Stop();
            [PreserveSig]
            int Reset();
            [PreserveSig]
            int SetEventHandle(IntPtr eventHandle);
            [PreserveSig]
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioCaptureClient
        {
            [PreserveSig]
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags,
                out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig]
            int ReleaseBuffer(uint numFramesRead);
            [PreserveSig]
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioRenderClient
        {
            [PreserveSig]
            int GetBuffer(uint numFramesRequested, out IntPtr ppData);
            [PreserveSig]
            int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
        }

        [DllImport("ole32.dll")]
        public static extern int PropVariantClear(ref PROPVARIANT pvar);

        [DllImport("ole32.dll")]
        public static extern void CoTaskMemFree(IntPtr pv);

        [DllImport("ole32.dll")]
        public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        public static extern void CoUninitialize();

        public const uint COINIT_MULTITHREADED = 0x0;

        public static IMMDeviceEnumerator CreateEnumerator()
        {
            Type t = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            return (IMMDeviceEnumerator)Activator.CreateInstance(t);
        }

        public static string ReadFriendlyName(IMMDevice dev)
        {
            if (dev == null) return "";
            IPropertyStore store = null;
            PROPVARIANT pv = new PROPVARIANT();
            try
            {
                if (dev.OpenPropertyStore(STGM_READ, out store) != 0 || store == null) return "";
                PROPERTYKEY key = PKEY_Device_FriendlyName;
                if (store.GetValue(ref key, out pv) != 0) return "";
                if (pv.vt == 31 && pv.p != IntPtr.Zero) // VT_LPWSTR
                    return Marshal.PtrToStringUni(pv.p) ?? "";
                return "";
            }
            catch (Exception) { return ""; }
            finally
            {
                try { PropVariantClear(ref pv); } catch (Exception) { }
                SafeReleaseCom(store);
            }
        }

        public static List<AudioEndpointInfo> ListActiveEndpoints(EDataFlow flow)
        {
            List<AudioEndpointInfo> list = new List<AudioEndpointInfo>();
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection col = null;
            IMMDevice defDev = null;
            try
            {
                en = CreateEnumerator();
                string defId = "";
                ERole prefRole = flow == EDataFlow.eCapture ? ERole.eCommunications : ERole.eConsole;
                if (en.GetDefaultAudioEndpoint(flow, prefRole, out defDev) == 0 && defDev != null)
                {
                    defDev.GetId(out defId);
                    SafeReleaseCom(defDev);
                    defDev = null;
                }
                else if (en.GetDefaultAudioEndpoint(flow, ERole.eConsole, out defDev) == 0 && defDev != null)
                {
                    defDev.GetId(out defId);
                    SafeReleaseCom(defDev);
                    defDev = null;
                }

                if (en.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out col) != 0 || col == null)
                    return list;
                uint count;
                if (col.GetCount(out count) != 0) return list;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    try
                    {
                        if (col.Item(i, out dev) != 0 || dev == null) continue;
                        string id;
                        if (dev.GetId(out id) != 0 || string.IsNullOrEmpty(id)) continue;
                        string name = ReadFriendlyName(dev);
                        if (string.IsNullOrEmpty(name)) name = id;
                        AudioEndpointInfo info = new AudioEndpointInfo();
                        info.Id = id;
                        info.Name = name;
                        info.IsDefault = string.Equals(id, defId, StringComparison.OrdinalIgnoreCase);
                        info.IsVirtualCable = flow == EDataFlow.eRender && AudioDeviceAdvisor.IsVirtualCableRenderName(name);
                        list.Add(info);
                    }
                    finally
                    {
                        SafeReleaseCom(dev);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Info("wasapi list endpoints failed (" + flow + "): " + e.Message);
            }
            finally
            {
                SafeReleaseCom(defDev);
                SafeReleaseCom(col);
                SafeReleaseCom(en);
            }
            return list;
        }

        public static IMMDevice ResolveDevice(IMMDeviceEnumerator en, EDataFlow flow, string deviceId, ERole defaultRole, out string friendlyName)
        {
            friendlyName = "";
            IMMDevice dev = null;
            if (!string.IsNullOrEmpty(deviceId))
            {
                if (en.GetDevice(deviceId, out dev) == 0 && dev != null)
                {
                    uint st;
                    if (dev.GetState(out st) == 0 && st == DEVICE_STATE_ACTIVE)
                    {
                        friendlyName = ReadFriendlyName(dev);
                        return dev;
                    }
                    SafeReleaseCom(dev);
                    dev = null;
                }
                // P2-47: 显式指定了设备 ID 但设备不存在或已拔出时，绝不静默回退默认扬声器（否则会绕过防自环守卫！）
                return null;
            }
            if (en.GetDefaultAudioEndpoint(flow, defaultRole, out dev) == 0 && dev != null)
            {
                friendlyName = ReadFriendlyName(dev);
                return dev;
            }
            if (defaultRole != ERole.eConsole && en.GetDefaultAudioEndpoint(flow, ERole.eConsole, out dev) == 0 && dev != null)
            {
                friendlyName = ReadFriendlyName(dev);
                return dev;
            }
            return null;
        }

        public static WAVEFORMATEX MakePcm16Format(int sampleRate, int channels)
        {
            WAVEFORMATEX fmt = new WAVEFORMATEX();
            fmt.wFormatTag = WAVE_FORMAT_PCM;
            fmt.nChannels = (ushort)channels;
            fmt.nSamplesPerSec = (uint)sampleRate;
            fmt.wBitsPerSample = 16;
            fmt.nBlockAlign = (ushort)(channels * 2);
            fmt.nAvgBytesPerSec = (uint)(sampleRate * fmt.nBlockAlign);
            fmt.cbSize = 0;
            return fmt;
        }

        public static bool ParseMixFormat(IntPtr pFmt, out int sampleRate, out int channels, out int bitsPerSample, out bool isFloat)
        {
            sampleRate = 48000; channels = 2; bitsPerSample = 32; isFloat = true;
            if (pFmt == IntPtr.Zero) return false;
            WAVEFORMATEX wfx = (WAVEFORMATEX)Marshal.PtrToStructure(pFmt, typeof(WAVEFORMATEX));
            sampleRate = (int)wfx.nSamplesPerSec;
            channels = wfx.nChannels;
            bitsPerSample = wfx.wBitsPerSample;
            if (wfx.wFormatTag == WAVE_FORMAT_IEEE_FLOAT) { isFloat = true; return bitsPerSample == 32; }
            if (wfx.wFormatTag == WAVE_FORMAT_PCM) { isFloat = false; return bitsPerSample == 16 || bitsPerSample == 24 || bitsPerSample == 32; }
            if (wfx.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wfx.cbSize >= 22)
            {
                WAVEFORMATEXTENSIBLE ext = (WAVEFORMATEXTENSIBLE)Marshal.PtrToStructure(pFmt, typeof(WAVEFORMATEXTENSIBLE));
                isFloat = ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                if (isFloat) return bitsPerSample == 32;
                return ext.SubFormat == KSDATAFORMAT_SUBTYPE_PCM && (bitsPerSample == 16 || bitsPerSample == 24 || bitsPerSample == 32);
            }
            return false;
        }

        public static void SafeReleaseCom(object obj)
        {
            if (obj != null)
            {
                try { Marshal.ReleaseComObject(obj); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 通用原生格式 → 目标 48kHz 16-bit PCM 软转换（当某些特殊驱动拒绝 AUTOCONVERTPCM 时的兜底转换器）：
        /// 支持 float32 / int16 输入、任意声道转单/双声道、线性插值重采样到目标采样率。
        /// </summary>
        public static byte[] ConvertNativeToTargetPcm16(byte[] src, int srcFrames,
            int srcRate, int srcCh, int srcBits, bool srcFloat, int dstRate, int dstCh)
        {
            if (srcFrames <= 0 || srcCh <= 0 || srcRate <= 0) return new byte[0];
            int dstFrames = (srcRate == dstRate)
                ? srcFrames
                : Math.Max(1, (int)Math.Round(srcFrames * (double)dstRate / srcRate));
            byte[] dst = new byte[dstFrames * dstCh * 2];
            int srcFrameBytes = srcCh * (srcBits / 8);

            for (int i = 0; i < dstFrames; i++)
            {
                double pos = (srcRate == dstRate) ? i : (i * (double)srcRate / dstRate);
                int idx0 = (int)pos;
                if (idx0 >= srcFrames) idx0 = srcFrames - 1;
                int idx1 = Math.Min(srcFrames - 1, idx0 + 1);
                double frac = pos - idx0;

                float l0 = ReadSampleFloat(src, idx0 * srcFrameBytes, srcCh, srcBits, srcFloat, 0);
                float l1 = ReadSampleFloat(src, idx1 * srcFrameBytes, srcCh, srcBits, srcFloat, 0);
                float l = (float)(l0 + (l1 - l0) * frac);

                float r = l;
                if (srcCh >= 2)
                {
                    float r0 = ReadSampleFloat(src, idx0 * srcFrameBytes, srcCh, srcBits, srcFloat, 1);
                    float r1 = ReadSampleFloat(src, idx1 * srcFrameBytes, srcCh, srcBits, srcFloat, 1);
                    r = (float)(r0 + (r1 - r0) * frac);
                }

                if (dstCh == 1)
                {
                    float mono = srcCh >= 2 ? (l + r) * 0.5f : l;
                    WriteSampleInt16(dst, i * 2, mono);
                }
                else
                {
                    WriteSampleInt16(dst, i * 4, l);
                    WriteSampleInt16(dst, i * 4 + 2, r);
                }
            }
            return dst;
        }

        /// <summary>目标 48kHz 16-bit Mono/Stereo PCM → 声卡原生 MixFormat 软转换（回退渲染用）。</summary>
        public static void ConvertPcm16ToNative(byte[] srcPcm16, int srcFrames, int srcCh,
            IntPtr dstPtr, int dstFrames, int dstRate, int dstCh, int dstBits, bool dstFloat, int srcRate)
        {
            int dstFrameBytes = dstCh * (dstBits / 8);
            byte[] tmp = new byte[dstFrames * dstFrameBytes];
            for (int i = 0; i < dstFrames; i++)
            {
                double pos = (srcRate == dstRate) ? i : (i * (double)srcRate / dstRate);
                int idx = Math.Min(srcFrames - 1, Math.Max(0, (int)pos));
                int srcOff = idx * srcCh * 2;
                float l = (short)(srcPcm16[srcOff] | (srcPcm16[srcOff + 1] << 8)) / 32768.0f;
                float r = srcCh >= 2
                    ? (short)(srcPcm16[srcOff + 2] | (srcPcm16[srcOff + 3] << 8)) / 32768.0f
                    : l;
                int dstOff = i * dstFrameBytes;
                for (int c = 0; c < dstCh; c++)
                {
                    float val = (c == 0) ? l : (c == 1 ? r : 0f);
                    if (dstFloat && dstBits == 32)
                    {
                        byte[] fb = BitConverter.GetBytes(val);
                        Buffer.BlockCopy(fb, 0, tmp, dstOff + c * 4, 4);
                    }
                    else if (!dstFloat && dstBits == 16)
                    {
                        WriteSampleInt16(tmp, dstOff + c * 2, val);
                    }
                    else if (!dstFloat && dstBits == 24)
                    {
                        // P2-50: 补齐 24-bit 小端有符号整型 PCM 转换，消除 HDMI/USB/虚拟声卡回退静音
                        float clamped = Math.Max(-1.0f, Math.Min(1.0f, val));
                        int iv = (int)Math.Round(clamped * 8388607.0f);
                        int p = dstOff + c * 3;
                        tmp[p] = (byte)(iv & 0xFF);
                        tmp[p + 1] = (byte)((iv >> 8) & 0xFF);
                        tmp[p + 2] = (byte)((iv >> 16) & 0xFF);
                    }
                    else if (!dstFloat && dstBits == 32)
                    {
                        // P2-50: 补齐 32-bit 小端有符号整型 PCM 转换
                        double clamped = Math.Max(-1.0, Math.Min(1.0, val));
                        int iv = (int)Math.Round(clamped * 2147483647.0);
                        int p = dstOff + c * 4;
                        tmp[p] = (byte)(iv & 0xFF);
                        tmp[p + 1] = (byte)((iv >> 8) & 0xFF);
                        tmp[p + 2] = (byte)((iv >> 16) & 0xFF);
                        tmp[p + 3] = (byte)((iv >> 24) & 0xFF);
                    }
                }
            }
            Marshal.Copy(tmp, 0, dstPtr, tmp.Length);
        }

        static float ReadSampleFloat(byte[] buf, int frameOff, int channels, int bits, bool isFloat, int ch)
        {
            if (ch >= channels) ch = 0;
            int off = frameOff + ch * (bits / 8);
            if (off + (bits / 8) > buf.Length) return 0f;
            if (isFloat && bits == 32) return BitConverter.ToSingle(buf, off);
            if (!isFloat && bits == 16) return (short)(buf[off] | (buf[off + 1] << 8)) / 32768.0f;
            if (!isFloat && bits == 24)
            {
                int v = buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16);
                return v / 8388608.0f;
            }
            if (!isFloat && bits == 32) return BitConverter.ToInt32(buf, off) / 2147483648.0f;
            return 0f;
        }

        static void WriteSampleInt16(byte[] dst, int off, float v)
        {
            if (v > 1.0f) v = 1.0f;
            else if (v < -1.0f) v = -1.0f;
            int iv = (int)Math.Round(v * 32767.0f);
            if (iv > 32767) iv = 32767;
            else if (iv < -32768) iv = -32768;
            dst[off] = (byte)(iv & 0xFF);
            dst[off + 1] = (byte)((iv >> 8) & 0xFF);
        }
    }

    /// <summary>
    /// WASAPI 捕获器（同时支持 Loopback 抓取系统播放声音 与 麦克风采集）：
    /// 始终以固定 20ms PCM16 帧回调上层，内部带 AUTOCONVERTPCM + 原生 MixFormat 软转换双保险。
    /// </summary>
    internal sealed class WasapiCapturer : IDisposable
    {
        readonly bool loopback;
        readonly string deviceId;
        readonly int targetRate;
        readonly int targetChannels;
        readonly int targetFrameBytes;
        readonly Action<byte[], int, int> onFrame;
        readonly Action<string> onError;

        Thread worker;
        volatile bool running;
        public string ActiveDeviceName { get; private set; }
        public bool IsRunning { get { return running; } }

        public WasapiCapturer(bool isLoopback, string targetDeviceId, int sampleRate, int channels,
            Action<byte[], int, int> frameCallback, Action<string> errorCallback)
        {
            loopback = isLoopback;
            deviceId = targetDeviceId ?? "";
            targetRate = sampleRate;
            targetChannels = channels;
            targetFrameBytes = (sampleRate * AudioProtocol.FrameMs / 1000) * channels * 2;
            onFrame = frameCallback;
            onError = errorCallback;
            ActiveDeviceName = "";
        }

        public bool Start(out string deviceName, out string error)
        {
            deviceName = "";
            error = null;
            if (running) { deviceName = ActiveDeviceName; return true; }

            ManualResetEvent ready = new ManualResetEvent(false);
            object readyLk = new object();
            bool readyDisposed = false;
            Action signalReady = delegate
            {
                lock (readyLk)
                {
                    if (!readyDisposed)
                    {
                        try { ready.Set(); } catch (Exception) { }
                    }
                }
            };
            string initDev = "";
            string initErr = null;
            bool initOk = false;

            running = true;
            worker = new Thread(delegate()
            {
                int hrCo = WasapiNative.CoInitializeEx(IntPtr.Zero, WasapiNative.COINIT_MULTITHREADED);
                WasapiNative.IMMDeviceEnumerator en = null;
                WasapiNative.IMMDevice dev = null;
                WasapiNative.IAudioClient client = null;
                WasapiNative.IAudioCaptureClient cap = null;
                IntPtr fmtPtr = IntPtr.Zero;
                bool nativeFallback = false;
                int srcRate = targetRate, srcCh = targetChannels, srcBits = 16;
                bool srcFloat = false;
                try
                {
                    en = WasapiNative.CreateEnumerator();
                    WasapiNative.EDataFlow flow = loopback ? WasapiNative.EDataFlow.eRender : WasapiNative.EDataFlow.eCapture;
                    WasapiNative.ERole role = loopback ? WasapiNative.ERole.eConsole : WasapiNative.ERole.eCommunications;
                    dev = WasapiNative.ResolveDevice(en, flow, deviceId, role, out initDev);
                    if (dev == null)
                    {
                        initErr = loopback
                            ? "未找到可用的扬声器播放端点（无音箱主机需先安装虚拟音频驱动）"
                            : "未找到可用的麦克风设备";
                        signalReady();
                        return;
                    }

                    Guid iidClient = WasapiNative.IID_IAudioClient;
                    object objClient;
                    int hr = dev.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out objClient);
                    if (hr != 0 || objClient == null) { initErr = "激活音频设备失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }
                    client = (WasapiNative.IAudioClient)objClient;

                    // 首选 AUTOCONVERTPCM 让 WASAPI 硬件/系统自动转为标准 48kHz 16-bit PCM
                    WasapiNative.WAVEFORMATEX wantFmt = WasapiNative.MakePcm16Format(targetRate, targetChannels);
                    fmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WasapiNative.WAVEFORMATEX)));
                    Marshal.StructureToPtr(wantFmt, fmtPtr, false);

                    uint flags = (loopback ? WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK : 0u)
                        | WasapiNative.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                        | WasapiNative.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                    long bufDuration = 1000000; // 100ms (100ns units)
                    hr = client.Initialize(WasapiNative.AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, bufDuration, 0, fmtPtr, IntPtr.Zero);
                    if (hr != 0)
                    {
                        // 回退：以设备原生 MixFormat 初始化并做软重采样/位深转换
                        Marshal.FreeCoTaskMem(fmtPtr);
                        fmtPtr = IntPtr.Zero;
                        WasapiNative.SafeReleaseCom(client);
                        hr = dev.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out objClient);
                        if (hr != 0 || objClient == null) { initErr = "重激活音频设备失败"; signalReady(); return; }
                        client = (WasapiNative.IAudioClient)objClient;

                        IntPtr mixPtr;
                        hr = client.GetMixFormat(out mixPtr);
                        if (hr != 0 || mixPtr == IntPtr.Zero) { initErr = "读取设备混音格式失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }
                        try
                        {
                            if (!WasapiNative.ParseMixFormat(mixPtr, out srcRate, out srcCh, out srcBits, out srcFloat))
                            {
                                initErr = "不支持的声卡原生混音格式";
                                signalReady();
                                return;
                            }
                            uint fbFlags = loopback ? WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK : 0u;
                            hr = client.Initialize(WasapiNative.AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, fbFlags, bufDuration, 0, mixPtr, IntPtr.Zero);
                            if (hr != 0) { initErr = "音频捕获初始化失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }
                            nativeFallback = true;
                        }
                        finally { WasapiNative.CoTaskMemFree(mixPtr); }
                    }

                    Guid iidCap = WasapiNative.IID_IAudioCaptureClient;
                    object objCap;
                    hr = client.GetService(ref iidCap, out objCap);
                    if (hr != 0 || objCap == null) { initErr = "获取捕获服务失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }
                    cap = (WasapiNative.IAudioCaptureClient)objCap;

                    hr = client.Start();
                    if (hr != 0) { initErr = "启动音频捕获失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }

                    ActiveDeviceName = initDev;
                    initOk = true;
                    signalReady();

                    byte[] acc = new byte[targetFrameBytes];
                    int accLen = 0;
                    int srcFrameBytes = nativeFallback ? (srcCh * (srcBits / 8)) : (targetChannels * 2);

                    while (running)
                    {
                        uint pktFrames;
                        hr = cap.GetNextPacketSize(out pktFrames);
                        if (hr != 0)
                        {
                            // P2-48: 回调前先将 running=false，确保外层 SendStatus 读到真实的非运行状态
                            bool wasRunning = running;
                            running = false;
                            if (wasRunning && onError != null) onError("音频设备已断开或失效 (0x" + hr.ToString("X8") + ")");
                            break;
                        }
                        if (pktFrames == 0)
                        {
                            Thread.Sleep(8);
                            continue;
                        }

                        while (running && pktFrames > 0)
                        {
                            IntPtr dataPtr;
                            uint framesRead, bufFlags;
                            ulong devPos, qpcPos;
                            hr = cap.GetBuffer(out dataPtr, out framesRead, out bufFlags, out devPos, out qpcPos);
                            if (hr != 0) break;
                            try
                            {
                                int rawBytes = (int)framesRead * srcFrameBytes;
                                byte[] chunk;
                                if ((bufFlags & WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                                {
                                    int dstFrames = nativeFallback
                                        ? Math.Max(1, (int)Math.Round(framesRead * (double)targetRate / srcRate))
                                        : (int)framesRead;
                                    chunk = new byte[dstFrames * targetChannels * 2];
                                }
                                else if (!nativeFallback)
                                {
                                    chunk = new byte[rawBytes];
                                    Marshal.Copy(dataPtr, chunk, 0, rawBytes);
                                }
                                else
                                {
                                    byte[] raw = new byte[rawBytes];
                                    Marshal.Copy(dataPtr, raw, 0, rawBytes);
                                    chunk = WasapiNative.ConvertNativeToTargetPcm16(raw, (int)framesRead,
                                        srcRate, srcCh, srcBits, srcFloat, targetRate, targetChannels);
                                }

                                int pos = 0;
                                while (pos < chunk.Length && running)
                                {
                                    int take = Math.Min(targetFrameBytes - accLen, chunk.Length - pos);
                                    Buffer.BlockCopy(chunk, pos, acc, accLen, take);
                                    accLen += take;
                                    pos += take;
                                    if (accLen >= targetFrameBytes)
                                    {
                                        if (onFrame != null) onFrame(acc, 0, targetFrameBytes);
                                        accLen = 0;
                                    }
                                }
                            }
                            finally
                            {
                                try { cap.ReleaseBuffer(framesRead); } catch (Exception) { }
                            }
                            if (cap.GetNextPacketSize(out pktFrames) != 0) break;
                        }
                    }
                }
                catch (Exception e)
                {
                    bool wasRunning = running;
                    running = false;
                    if (!initOk) { initErr = e.Message; signalReady(); }
                    else if (wasRunning && onError != null) { try { onError(e.Message); } catch (Exception) { } }
                }
                finally
                {
                    running = false;
                    try { if (client != null) client.Stop(); } catch (Exception) { }
                    if (fmtPtr != IntPtr.Zero) { try { Marshal.FreeCoTaskMem(fmtPtr); } catch (Exception) { } }
                    WasapiNative.SafeReleaseCom(cap);
                    WasapiNative.SafeReleaseCom(client);
                    WasapiNative.SafeReleaseCom(dev);
                    WasapiNative.SafeReleaseCom(en);
                    if (hrCo == 0 || hrCo == 1) { try { WasapiNative.CoUninitialize(); } catch (Exception) { } }
                }
            });
            worker.IsBackground = true;
            worker.Priority = ThreadPriority.AboveNormal;
            worker.Name = loopback ? "WasapiLoopback" : "WasapiMic";
            worker.Start();

            bool waited;
            try { waited = ready.WaitOne(3500); }
            finally
            {
                // P3-06(c): 加锁标记 readyDisposed 后释放，杜绝慢初始化线程后续 Set() 抛 ObjectDisposedException 杀进程
                lock (readyLk)
                {
                    readyDisposed = true;
                    try { ready.Dispose(); } catch (Exception) { }
                }
            }
            if (!waited)
            {
                Stop();
                error = "音频设备打开超时";
                return false;
            }
            if (!initOk)
            {
                Stop();
                error = initErr ?? "打开音频捕获失败";
                return false;
            }
            deviceName = initDev;
            return true;
        }

        public void Stop()
        {
            running = false;
            Thread t = worker;
            worker = null;
            if (t != null && t != Thread.CurrentThread)
            {
                try { t.Join(1200); } catch (Exception) { }
            }
        }

        public void Dispose() { Stop(); }
    }

    /// <summary>
    /// WASAPI PCM 播放器（控制端播主机会议声 / 受控端往虚拟麦注入端 CABLE Input 写入语音）：
    /// 内置低延迟 PcmRingBuffer 抗抖动，支持 AUTOCONVERTPCM + 原生 MixFormat 软转换双保险。
    /// </summary>
    internal sealed class WasapiPlayer : IDisposable
    {
        readonly string deviceId;
        readonly int inputRate;
        readonly int inputChannels;
        readonly PcmRingBuffer ring;
        readonly Action<string> onError;

        Thread worker;
        volatile bool running;
        public string ActiveDeviceName { get; private set; }
        public bool IsRunning { get { return running; } }

        public WasapiPlayer(string targetDeviceId, int sampleRate, int channels, Action<string> errorCallback)
        {
            deviceId = targetDeviceId ?? "";
            inputRate = sampleRate;
            inputChannels = channels;
            onError = errorCallback;
            ActiveDeviceName = "";
            int frameBytes = (sampleRate * AudioProtocol.FrameMs / 1000) * channels * 2;
            // 240ms 容量，40ms 起播，超过 120ms 自动丢旧帧保持低延迟
            ring = new PcmRingBuffer(frameBytes * 12, channels * 2, frameBytes * 2, frameBytes * 6);
        }

        public void PushPcm(byte[] pcm, int offset, int count)
        {
            if (running && pcm != null && count > 0)
                ring.Write(pcm, offset, count);
        }

        public void ClearBuffer() { ring.Clear(); }

        public bool Start(out string deviceName, out string error)
        {
            deviceName = "";
            error = null;
            if (running) { deviceName = ActiveDeviceName; return true; }

            ManualResetEvent ready = new ManualResetEvent(false);
            object readyLk = new object();
            bool readyDisposed = false;
            Action signalReady = delegate
            {
                lock (readyLk)
                {
                    if (!readyDisposed)
                    {
                        try { ready.Set(); } catch (Exception) { }
                    }
                }
            };
            string initDev = "";
            string initErr = null;
            bool initOk = false;

            running = true;
            worker = new Thread(delegate()
            {
                int hrCo = WasapiNative.CoInitializeEx(IntPtr.Zero, WasapiNative.COINIT_MULTITHREADED);
                WasapiNative.IMMDeviceEnumerator en = null;
                WasapiNative.IMMDevice dev = null;
                WasapiNative.IAudioClient client = null;
                WasapiNative.IAudioRenderClient render = null;
                IntPtr fmtPtr = IntPtr.Zero;
                bool nativeFallback = false;
                int dstRate = inputRate, dstCh = inputChannels, dstBits = 16;
                bool dstFloat = false;
                try
                {
                    en = WasapiNative.CreateEnumerator();
                    dev = WasapiNative.ResolveDevice(en, WasapiNative.EDataFlow.eRender, deviceId, WasapiNative.ERole.eConsole, out initDev);
                    if (dev == null)
                    {
                        initErr = "未找到可用的音频输出设备";
                        signalReady();
                        return;
                    }

                    Guid iidClient = WasapiNative.IID_IAudioClient;
                    object objClient;
                    int hr = dev.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out objClient);
                    if (hr != 0 || objClient == null) { initErr = "激活输出设备失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }
                    client = (WasapiNative.IAudioClient)objClient;

                    WasapiNative.WAVEFORMATEX wantFmt = WasapiNative.MakePcm16Format(inputRate, inputChannels);
                    fmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WasapiNative.WAVEFORMATEX)));
                    Marshal.StructureToPtr(wantFmt, fmtPtr, false);

                    uint flags = WasapiNative.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                        | WasapiNative.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                    long bufDuration = 1000000; // 100ms
                    hr = client.Initialize(WasapiNative.AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, bufDuration, 0, fmtPtr, IntPtr.Zero);
                    if (hr != 0)
                    {
                        Marshal.FreeCoTaskMem(fmtPtr);
                        fmtPtr = IntPtr.Zero;
                        WasapiNative.SafeReleaseCom(client);
                        hr = dev.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out objClient);
                        if (hr != 0 || objClient == null) { initErr = "重激活输出设备失败"; signalReady(); return; }
                        client = (WasapiNative.IAudioClient)objClient;

                        IntPtr mixPtr;
                        hr = client.GetMixFormat(out mixPtr);
                        if (hr != 0 || mixPtr == IntPtr.Zero) { initErr = "读取输出设备格式失败"; signalReady(); return; }
                        try
                        {
                            if (!WasapiNative.ParseMixFormat(mixPtr, out dstRate, out dstCh, out dstBits, out dstFloat))
                            {
                                initErr = "不支持的输出设备原生格式";
                                signalReady();
                                return;
                            }
                            hr = client.Initialize(WasapiNative.AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, 0, bufDuration, 0, mixPtr, IntPtr.Zero);
                            if (hr != 0) { initErr = "初始化输出设备失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }
                            nativeFallback = true;
                        }
                        finally { WasapiNative.CoTaskMemFree(mixPtr); }
                    }

                    uint bufFrames;
                    hr = client.GetBufferSize(out bufFrames);
                    if (hr != 0 || bufFrames == 0) { initErr = "获取播放缓冲区大小失败"; signalReady(); return; }

                    Guid iidRender = WasapiNative.IID_IAudioRenderClient;
                    object objRender;
                    hr = client.GetService(ref iidRender, out objRender);
                    if (hr != 0 || objRender == null) { initErr = "获取渲染服务失败"; signalReady(); return; }
                    render = (WasapiNative.IAudioRenderClient)objRender;

                    // 预填一小段静音再启动，防止启动瞬间的硬件咔哒声
                    IntPtr initPtr;
                    if (render.GetBuffer(bufFrames, out initPtr) == 0 && initPtr != IntPtr.Zero)
                        render.ReleaseBuffer(bufFrames, WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT);

                    hr = client.Start();
                    if (hr != 0) { initErr = "启动音频输出失败 (0x" + hr.ToString("X8") + ")"; signalReady(); return; }

                    ActiveDeviceName = initDev;
                    initOk = true;
                    signalReady();

                    int inBlockAlign = inputChannels * 2;
                    byte[] pcmScratch = new byte[Math.Max(8192, (int)bufFrames * inBlockAlign * 2)];

                    while (running)
                    {
                        uint padding;
                        hr = client.GetCurrentPadding(out padding);
                        if (hr != 0)
                        {
                            // P2-48: 回调前先将 running=false，确保外层 SendStatus 读到真实的非运行状态
                            bool wasRunning = running;
                            running = false;
                            if (wasRunning && onError != null) onError("音频输出设备失效 (0x" + hr.ToString("X8") + ")");
                            break;
                        }
                        uint avail = bufFrames > padding ? (bufFrames - padding) : 0;
                        // 每次至少写入 ~10ms 帧块，减少系统调用抖动
                        uint minChunk = (uint)Math.Max(1, dstRate / 100);
                        if (avail < minChunk)
                        {
                            Thread.Sleep(6);
                            continue;
                        }

                        IntPtr dstPtr;
                        hr = render.GetBuffer(avail, out dstPtr);
                        if (hr != 0 || dstPtr == IntPtr.Zero)
                        {
                            Thread.Sleep(6);
                            continue;
                        }

                        try
                        {
                            if (!nativeFallback)
                            {
                                int needBytes = (int)avail * inBlockAlign;
                                if (pcmScratch.Length < needBytes) pcmScratch = new byte[needBytes];
                                int got = ring.Read(pcmScratch, 0, needBytes);
                                if (got == 0)
                                {
                                    render.ReleaseBuffer(avail, WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT);
                                }
                                else
                                {
                                    Marshal.Copy(pcmScratch, 0, dstPtr, needBytes);
                                    render.ReleaseBuffer(avail, 0);
                                }
                            }
                            else
                            {
                                int srcFrames = (dstRate == inputRate)
                                    ? (int)avail
                                    : Math.Max(1, (int)Math.Round(avail * (double)inputRate / dstRate));
                                int needBytes = srcFrames * inBlockAlign;
                                if (pcmScratch.Length < needBytes) pcmScratch = new byte[needBytes];
                                int got = ring.Read(pcmScratch, 0, needBytes);
                                if (got == 0)
                                {
                                    render.ReleaseBuffer(avail, WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT);
                                }
                                else
                                {
                                    WasapiNative.ConvertPcm16ToNative(pcmScratch, srcFrames, inputChannels,
                                        dstPtr, (int)avail, dstRate, dstCh, dstBits, dstFloat, inputRate);
                                    render.ReleaseBuffer(avail, 0);
                                }
                            }
                        }
                        catch (Exception)
                        {
                            try { render.ReleaseBuffer(0, 0); } catch (Exception) { }
                            throw;
                        }
                    }
                }
                catch (Exception e)
                {
                    bool wasRunning = running;
                    running = false;
                    if (!initOk) { initErr = e.Message; signalReady(); }
                    else if (wasRunning && onError != null) { try { onError(e.Message); } catch (Exception) { } }
                }
                finally
                {
                    running = false;
                    try { if (client != null) client.Stop(); } catch (Exception) { }
                    if (fmtPtr != IntPtr.Zero) { try { Marshal.FreeCoTaskMem(fmtPtr); } catch (Exception) { } }
                    WasapiNative.SafeReleaseCom(render);
                    WasapiNative.SafeReleaseCom(client);
                    WasapiNative.SafeReleaseCom(dev);
                    WasapiNative.SafeReleaseCom(en);
                    if (hrCo == 0 || hrCo == 1) { try { WasapiNative.CoUninitialize(); } catch (Exception) { } }
                }
            });
            worker.IsBackground = true;
            worker.Priority = ThreadPriority.AboveNormal;
            worker.Name = "WasapiPlayer";
            worker.Start();

            bool waited;
            try { waited = ready.WaitOne(3500); }
            finally
            {
                // P3-06(c): 加锁标记 readyDisposed 后释放，彻底杜绝超时后工作线程二次 Set 杀进程
                lock (readyLk)
                {
                    readyDisposed = true;
                    try { ready.Dispose(); } catch (Exception) { }
                }
            }
            if (!waited)
            {
                Stop();
                error = "音频输出打开超时";
                return false;
            }
            if (!initOk)
            {
                Stop();
                error = initErr ?? "打开音频输出失败";
                return false;
            }
            deviceName = initDev;
            return true;
        }

        public void Stop()
        {
            running = false;
            Thread t = worker;
            worker = null;
            if (t != null && t != Thread.CurrentThread)
            {
                try { t.Join(1200); } catch (Exception) { }
            }
            ring.Clear();
        }

        public void Dispose() { Stop(); }
    }
}
