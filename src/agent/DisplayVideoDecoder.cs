using System;
using System.Runtime.InteropServices;

namespace NewLanVnc
{
    /// <summary>5B：Media Foundation H.264 解码（NlvH264Decoder_566.dll，输出 BGRA）。</summary>
    internal static class DisplayVideoDecoder
    {
        [DllImport("NlvH264Decoder_566.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDecStart(int w, int h);
        [DllImport("NlvH264Decoder_566.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int NlvDecFrame(byte[] data, int len, byte[] outBuf, int cap,
            out int outLen, out int outW, out int outH);
        [DllImport("NlvH264Decoder_566.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void NlvDecStop();

        public static int Start(int w, int h)
        {
            try { return NlvDecStart(w, h); }
            catch (Exception e) { Log.Info("h264 decoder start: " + e.Message); return -1; }
        }

        /// <summary>返回 0=已解出一帧，1=需要更多输入，负=错误。</summary>
        public static int Frame(byte[] data, int len, byte[] outBuf, int cap,
            out int outLen, out int outW, out int outH)
        {
            try { return NlvDecFrame(data, len, outBuf, cap, out outLen, out outW, out outH); }
            catch (Exception e)
            {
                Log.Info("h264 decoder frame: " + e.Message);
                outLen = outW = outH = 0;
                return -1;
            }
        }

        public static void Stop()
        {
            try { NlvDecStop(); } catch (Exception) { }
        }
    }
}
