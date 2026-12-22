using System;
using System.Runtime.InteropServices;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>5A/5B 单屏 DXGI 采集（NlvDxgiCapture.dll）。</summary>
    internal static class DxgiCapture
    {
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiStart(int left, int top, int width, int height, int quality,
            double cursorScale);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiStartH264(int left, int top, int width, int height,
            int bitrate, double cursorScale);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiFrame(byte[] buf, int cap, out int len, out int w,
            out int h, int timeoutMs);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiFrameH264(byte[] buf, int cap, out int len, out int w,
            out int h, int timeoutMs, out int keyframe, out ulong hash, out int changed);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiStill(byte[] buf, int cap, out int len, out int w,
            out int h);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiStillStart();
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiStillPoll(byte[] buf, int cap, out int len, out int w,
            out int h);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void NlvDxgiStillCancel();
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void NlvDxgiSetCursorCompose(int on);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiEncoderInfo(byte[] buf, int cap);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiFlushH264(byte[] buf, int cap, out int len,
            out int w, out int h, out int keyframe);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDxgiEncoderTiming(out long feedAgo, out long outAgo,
            out long feedToOut);
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void NlvDxgiForceKeyframe();
        [DllImport("NlvDxgiCapture_572.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void NlvDxgiStop();

        public static int Start(int left, int top, int width, int height, int quality,
            double cursorScale)
        {
            if (!NativeCapture.Ensure()) return -1;
            try { return NlvDxgiStart(left, top, width, height, quality, cursorScale); }
            catch (Exception e) { Log.Write("dxgi capture start: " + e.Message); return -1; }
        }

        public static int StartH264(int left, int top, int width, int height, int bitrate,
            double cursorScale)
        {
            if (!NativeCapture.Ensure()) return -1;
            try { return NlvDxgiStartH264(left, top, width, height, bitrate, cursorScale); }
            catch (Exception e) { Log.Write("dxgi h264 start: " + e.Message); return -1; }
        }

        public static int Frame(byte[] buf, int cap, out int len, out int w, out int h,
            int timeoutMs)
        {
            if (!NativeCapture.Ensure()) { len = w = h = 0; return -1; }
            try { return NlvDxgiFrame(buf, cap, out len, out w, out h, timeoutMs); }
            catch (Exception e) { Log.Write("dxgi capture frame: " + e.Message); len = w = h = 0; return -1; }
        }

        /// <summary>返回 0=有 H.264 包，1=桌面无新帧，3=编码器暂无输出，负=错误。</summary>
        public static int FrameH264(byte[] buf, int cap, out int len, out int w, out int h,
            int timeoutMs, out int keyframe, out ulong hash, out int changed)
        {
            if (!NativeCapture.Ensure())
            {
                len = w = h = keyframe = changed = 0;
                hash = 0;
                return -1;
            }
            try
            {
                return NlvDxgiFrameH264(buf, cap, out len, out w, out h, timeoutMs,
                    out keyframe, out hash, out changed);
            }
            catch (Exception e)
            {
                Log.Write("dxgi h264 frame: " + e.Message);
                len = w = h = keyframe = changed = 0;
                hash = 0;
                return -1;
            }
        }

        public static int Still(byte[] buf, int cap, out int len, out int w, out int h)
        {
            if (!NativeCapture.Ensure()) { len = w = h = 0; return -1; }
            try { return NlvDxgiStill(buf, cap, out len, out w, out h); }
            catch (Exception e) { Log.Write("dxgi still: " + e.Message); len = w = h = 0; return -1; }
        }

        /// <summary>后台 PNG：0=已启动，1=上一任务还在跑，负=失败。</summary>
        public static int StillStart()
        {
            if (!NativeCapture.Ensure()) return -1;
            try { return NlvDxgiStillStart(); }
            catch (Exception e) { Log.Write("dxgi still start: " + e.Message); return -1; }
        }

        /// <summary>0=PNG 就绪，1=仍在编码，-2=失败/已取消，3=空闲。</summary>
        public static int StillPoll(byte[] buf, int cap, out int len, out int w, out int h)
        {
            if (!NativeCapture.Ensure()) { len = w = h = 0; return -2; }
            try { return NlvDxgiStillPoll(buf, cap, out len, out w, out h); }
            catch (Exception e)
            {
                Log.Write("dxgi still poll: " + e.Message);
                len = w = h = 0;
                return -2;
            }
        }

        public static void StillCancel()
        {
            if (!NativeCapture.Ensure()) return;
            try { NlvDxgiStillCancel(); } catch (Exception) { }
        }

        public static void Stop()
        {
            if (!NativeCapture.Ensure()) return;
            try { NlvDxgiStop(); } catch (Exception) { }
        }

        /// <summary>5.7.2：静止前把编码器管线里的最后一帧挤出来；0=有包，3=暂无。</summary>
        public static int FlushH264(byte[] buf, int cap, out int len, out int w,
            out int h, out int keyframe)
        {
            len = w = h = keyframe = 0;
            if (!NativeCapture.Ensure()) return -1;
            try { return NlvDxgiFlushH264(buf, cap, out len, out w, out h, out keyframe); }
            catch (Exception e)
            {
                Log.Write("dxgi flush: " + e.Message);
                len = w = h = keyframe = 0;
                return -1;
            }
        }

        /// <summary>5.7.2：首尾帧 QPC 时间戳，量化最后一帧延迟。</summary>
        public static string EncoderTiming()
        {
            if (!NativeCapture.Ensure()) return "timing=unavailable";
            try
            {
                long feedAgo, outAgo, feedToOut;
                lock (NativeMediaLock.CaptureCallLock)
                    NlvDxgiEncoderTiming(out feedAgo, out outAgo, out feedToOut);
                return "lastFeedAgo=" + feedAgo + "ms lastOutAgo=" + outAgo +
                    "ms feedToOut=" + feedToOut + "ms";
            }
            catch (Exception e) { return "timing_error:" + e.Message; }
        }

        /// <summary>5.7.2：返回编码器属性 HRESULT 与 fed/out 计数，供 viewer.log 核对。</summary>
        public static string EncoderInfo()
        {
            if (!NativeCapture.Ensure()) return "native_unavailable";
            try
            {
                byte[] b = new byte[640];
                int n;
                lock (NativeMediaLock.CaptureCallLock)
                    n = NlvDxgiEncoderInfo(b, b.Length);
                if (n <= 0) return "none";
                if (n > b.Length) n = b.Length;
                return Encoding.ASCII.GetString(b, 0, n);
            }
            catch (Exception e) { return "info_error:" + e.Message; }
        }

        /// <summary>5.7.0：关闭后采集帧不再烘焙光标，光标由 B 端独立叠加。</summary>
        public static bool SetCursorCompose(bool on)
        {
            if (!NativeCapture.Ensure()) return false;
            try
            {
                lock (NativeMediaLock.CaptureCallLock) NlvDxgiSetCursorCompose(on ? 1 : 0);
                return true;
            }
            catch (Exception e) { Log.Write("dxgi cursor compose: " + e.Message); return false; }
        }

        public static void ForceKeyframe()
        {
            if (!NativeCapture.Ensure()) return;
            try { lock (NativeMediaLock.CaptureCallLock) NlvDxgiForceKeyframe(); } catch (Exception) { }
        }
    }
}
