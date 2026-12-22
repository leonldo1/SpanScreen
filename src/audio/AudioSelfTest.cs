using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace NewLanVnc.Audio
{
    /// <summary>
    /// 远程控制双向音频通道单机自动化自检（SpanScreen.exe --audio-selftest）：
    /// 1) 协议帧编解码、PCM 峰值电平与增益限幅校验
    /// 2) PcmRingBuffer 写入/起播阈值/超载低延迟裁剪/欠载填零静音校验
    /// 3) 虚拟音频线识别、会议麦克风推荐与同端点防回声自环守卫校验
    /// 4) 真实本机 Windows WASAPI COM 端点枚举实测（核验 COM vtable 精确零崩溃）
    /// 5) AudioHostHub <-> AudioClient 全双工端到端握手、设备推送、双向 PCM 传输与优雅退出
    /// 6) AudioControlDialog WPF 控制面板构建与状态刷新校验
    /// </summary>
    internal static class AudioSelfTest
    {
        public static int Run(string reportPath = null)
        {
            List<string> lines = new List<string>();
            bool allOk = true;

            allOk &= RunCase("audio_protocol_and_dsp", TestProtocolAndDsp, lines);
            allOk &= RunCase("pcm_ring_buffer_jitter_control", TestRingBuffer, lines);
            allOk &= RunCase("virtual_mic_advisor_and_loop_guard", TestAdvisorAndLoopGuard, lines);
            allOk &= RunCase("wasapi_com_real_enumeration", TestRealWasapiEnum, lines);
            allOk &= RunCase("full_duplex_host_client_e2e", TestFullDuplexE2E, lines);
            allOk &= RunCase("audio_control_dialog_wpf", TestDialogUi, lines);
            allOk &= RunCase("audio_security_and_pcm24_32", TestSecurityAndPcm24_32, lines);

            lines.Add(allOk ? "AUDIO_SELFTEST_OK" : "AUDIO_SELFTEST_FAIL");
            WriteReport(lines, reportPath);
            return allOk ? 0 : 1;
        }

        static bool RunCase(string name, Func<string> fn, List<string> lines)
        {
            try
            {
                string err = fn();
                if (err == null) { lines.Add("PASS " + name); return true; }
                lines.Add("FAIL " + name + ": " + err);
                return false;
            }
            catch (Exception e)
            {
                lines.Add("FAIL " + name + ": " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        static string TestProtocolAndDsp()
        {
            MemoryStream ms = new MemoryStream();
            byte[] pcm = new byte[128];
            for (int i = 0; i < 64; i++)
            {
                short v = (short)(i % 2 == 0 ? 16384 : -16384);
                pcm[i * 2] = (byte)(v & 0xFF);
                pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }
            int lvl = AudioProtocol.ComputePeakLevel(pcm, 0, pcm.Length);
            if (lvl < 48 || lvl > 52) return "peak level wrong: " + lvl;

            byte[] pkt = AudioProtocol.EncodePcmPacket(42, 0, pcm, 0, pcm.Length);
            AudioProtocol.WriteFrame(ms, AudioProtocol.MsgDownPcm, pkt, null);
            ms.Position = 0;

            byte t; byte[] payload;
            if (!AudioProtocol.ReadFrame(ms, out t, out payload) || t != AudioProtocol.MsgDownPcm)
                return "frame roundtrip failed";
            uint seq; byte flags; int off, len;
            if (!AudioProtocol.DecodePcmPacket(payload, out seq, out flags, out off, out len) ||
                seq != 42 || flags != 0 || len != pcm.Length)
                return "pcm decode mismatch";

            AudioProtocol.ApplyGainInPlace(pcm, 0, pcm.Length, 0.25f);
            int atten = AudioProtocol.ComputePeakLevel(pcm, 0, pcm.Length);
            if (atten < 10 || atten > 15) return "gain attenuation wrong: " + atten;
            return null;
        }

        static string TestRingBuffer()
        {
            // 20ms frame = 400 bytes, blockAlign = 4, prebuffer = 800 bytes, maxLatency = 1600 bytes
            PcmRingBuffer rb = new PcmRingBuffer(4000, 4, 800, 1600);
            byte[] f1 = new byte[400];
            for (int i = 0; i < f1.Length; i++) f1[i] = 1;
            rb.Write(f1, 0, f1.Length);

            // 未达 prebuffer 时 Read 应返回 0 并填静音
            byte[] outBuf = new byte[400];
            outBuf[0] = 99;
            int got0 = rb.Read(outBuf, 0, outBuf.Length);
            if (got0 != 0 || outBuf[0] != 0) return "prebuffer did not hold before primed";

            // 写入第 2 帧达到 prebuffer，开始正常出声
            byte[] f2 = new byte[400];
            for (int i = 0; i < f2.Length; i++) f2[i] = 2;
            rb.Write(f2, 0, f2.Length);
            int got1 = rb.Read(outBuf, 0, outBuf.Length);
            if (got1 != 400 || outBuf[0] != 1) return "first primed read mismatch: got=" + got1 + " v=" + outBuf[0];

            // 模拟网络堆积 8 帧（3200B > maxLatency 1600B），必须自动裁剪旧帧保持低延迟
            for (int k = 0; k < 8; k++) rb.Write(f2, 0, f2.Length);
            if (rb.BufferedBytes > 1600) return "jitter buffer did not trim excessive latency: " + rb.BufferedBytes;

            // 读空后自动归零
            rb.Clear();
            outBuf[10] = 77;
            int gotEmpty = rb.Read(outBuf, 0, outBuf.Length);
            if (gotEmpty != 0 || outBuf[10] != 0) return "underrun did not zero-fill silence";
            return null;
        }

        static string TestAdvisorAndLoopGuard()
        {
            List<AudioEndpointInfo> renders = new List<AudioEndpointInfo>();
            renders.Add(new AudioEndpointInfo { Id = "id-cable-in", Name = "CABLE Input (VB-Audio Virtual Cable)", IsDefault = true, IsVirtualCable = true });
            renders.Add(new AudioEndpointInfo { Id = "id-realtek", Name = "扬声器 (Realtek High Definition Audio)", IsDefault = false, IsVirtualCable = false });

            string capId, injId;
            AudioDeviceAdvisor.ChooseRecommendedDevices(renders, out capId, out injId);
            if (injId != "id-cable-in") return "expected CABLE Input as inject target, got " + injId;
            if (capId != "id-realtek") return "expected non-cable speaker as loopback capture target, got " + capId;

            List<AudioEndpointInfo> caps = new List<AudioEndpointInfo>();
            caps.Add(new AudioEndpointInfo { Id = "id-cable-out", Name = "CABLE Output (VB-Audio Virtual Cable)" });
            string mic = AudioDeviceAdvisor.SuggestMeetingMicName("CABLE Input (VB-Audio Virtual Cable)", caps);
            if (mic.IndexOf("CABLE Output", StringComparison.OrdinalIgnoreCase) < 0)
                return "meeting mic suggestion wrong: " + mic;

            if (!AudioDeviceAdvisor.IsSelfLoopConflict(true, true, "id-cable-in", "id-cable-in"))
                return "self-loop guard failed to detect identical render/inject endpoint";
            if (AudioDeviceAdvisor.IsSelfLoopConflict(true, false, "id-cable-in", "id-cable-in"))
                return "downlink-only should not trigger self-loop conflict";
            return null;
        }

        static string TestRealWasapiEnum()
        {
            // 在独立 MTA 线程调用真实 Windows Core Audio COM，严格验证 vtable 与资源释放无崩溃
            string err = null;
            ManualResetEvent done = new ManualResetEvent(false);
            Thread t = new Thread(delegate()
            {
                int hr = WasapiNative.CoInitializeEx(IntPtr.Zero, WasapiNative.COINIT_MULTITHREADED);
                try
                {
                    List<AudioEndpointInfo> renders = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eRender);
                    List<AudioEndpointInfo> captures = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eCapture);
                    if (renders == null || captures == null) err = "endpoint list returned null";
                }
                catch (Exception e) { err = e.ToString(); }
                finally
                {
                    if (hr == 0 || hr == 1) { try { WasapiNative.CoUninitialize(); } catch (Exception) { } }
                    done.Set();
                }
            });
            t.IsBackground = true;
            t.Start();
            if (!done.WaitOne(5000)) return "WASAPI COM enumeration timed out";
            return err;
        }

        static string TestFullDuplexE2E()
        {
            DuplexPipe sHost, sClient;
            DuplexPipe.Create(out sHost, out sClient);

            AudioHostHub hub = new AudioHostHub();
            hub.HeadlessForTest = true;
            ManualResetEvent hubDone = new ManualResetEvent(false);
            Thread tHub = new Thread(delegate()
            {
                try { hub.Handle(sHost); }
                finally { hubDone.Set(); }
            });
            tHub.IsBackground = true;
            tHub.Start();

            AudioClient cli = AudioClient.CreateForTest(sClient);
            try
            {
                DateTime dl = DateTime.UtcNow.AddSeconds(4);
                while (DateTime.UtcNow < dl && cli.GetSnapshot().RenderDevices.Count == 0)
                    Thread.Sleep(25);

                AudioRemoteSnapshot snap = cli.GetSnapshot();
                if (snap.RenderDevices.Count < 2 || !snap.HasVirtualMic)
                    return "device list not synced properly";

                // 1) 故意尝试同端点双向自环 → 必须被服务端防自环守卫拦截并给出 warning
                cli.ApplySettings(true, true, "mock-vbcable-in", "mock-vbcable-in", "", "");
                dl = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < dl && string.IsNullOrEmpty(cli.GetSnapshot().Warning))
                    Thread.Sleep(25);
                if (string.IsNullOrEmpty(cli.GetSnapshot().Warning) || cli.GetSnapshot().UplinkActive)
                    return "server did not block self-loop conflict";

                // 2) 正常分离双端点：听音抓 mock-spk，麦注入 mock-vbcable-in
                cli.ApplySettings(true, true, "mock-spk", "mock-vbcable-in", "", "");
                dl = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < dl &&
                       (!cli.GetSnapshot().DownlinkActive || !cli.GetSnapshot().UplinkActive ||
                        Interlocked.Read(ref cli.DebugHeadlessRxDownFrames) == 0))
                    Thread.Sleep(25);

                AudioRemoteSnapshot active = cli.GetSnapshot();
                if (!active.DownlinkActive || !active.UplinkActive ||
                    active.HintMicName.IndexOf("CABLE Output", StringComparison.OrdinalIgnoreCase) < 0)
                    return "duplex activation failed: down=" + active.DownlinkActive + " up=" + active.UplinkActive;
                if (Interlocked.Read(ref cli.DebugHeadlessRxDownFrames) == 0)
                    return "client did not receive downlink PCM frame";

                // 3) 模拟发送 3 帧上行麦克风 PCM 并核对到达受控端
                byte[] voice = new byte[AudioProtocol.UpFrameBytes];
                voice[0] = 0x00; voice[1] = 0x20;
                cli.DebugSendUpPcmForTest(voice);
                cli.DebugSendUpPcmForTest(voice);
                cli.DebugSendUpPcmForTest(voice);
                Thread.Sleep(150);

                cli.Stop("test done");
                if (!hubDone.WaitOne(3000)) return "host hub did not exit after Bye";
                if (hub.DebugLastHeadlessUpFrames < 3)
                    return "host did not receive uplink frames: " + hub.DebugLastHeadlessUpFrames;
                return null;
            }
            finally
            {
                try { cli.Dispose(); } catch (Exception) { }
                try { hub.StopAll(); } catch (Exception) { }
            }
        }

        static string TestDialogUi()
        {
            string err = null;
            ManualResetEvent done = new ManualResetEvent(false);
            Thread t = new Thread(delegate()
            {
                try
                {
                    Theme.Install();
                    AudioControlDialog dlg = new AudioControlDialog(null, null);
                    dlg.Show();
                    dlg.UpdateLayout();
                    dlg.ForceClose();
                }
                catch (Exception e) { err = e.ToString(); }
                finally { done.Set(); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            if (!done.WaitOne(8000)) return "audio dialog UI test timed out";
            return err;
        }

        static string TestSecurityAndPcm24_32()
        {
            // 1) P2-50: 24-bit 与 32-bit 整型 PCM 原生渲染回退转换必须输出非零有效音频
            byte[] src = new byte[480 * 2 * 2];
            for (int i = 0; i < 480 * 2; i++)
            {
                short v = (short)(i % 2 == 0 ? 12000 : -12000);
                src[i * 2] = (byte)(v & 0xFF);
                src[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }
            IntPtr p24 = System.Runtime.InteropServices.Marshal.AllocHGlobal(480 * 2 * 3);
            IntPtr p32 = System.Runtime.InteropServices.Marshal.AllocHGlobal(480 * 2 * 4);
            try
            {
                WasapiNative.ConvertPcm16ToNative(src, 480, 2, p24, 480, 48000, 2, 24, false, 48000);
                byte[] out24 = new byte[480 * 2 * 3];
                System.Runtime.InteropServices.Marshal.Copy(p24, out24, 0, out24.Length);
                int nz24 = 0;
                for (int i = 0; i < out24.Length; i++) if (out24[i] != 0) nz24++;
                if (nz24 == 0) return "pcm24 native fallback output all zeros";

                WasapiNative.ConvertPcm16ToNative(src, 480, 2, p32, 480, 48000, 2, 32, false, 48000);
                byte[] out32 = new byte[480 * 2 * 4];
                System.Runtime.InteropServices.Marshal.Copy(p32, out32, 0, out32.Length);
                int nz32 = 0;
                for (int i = 0; i < out32.Length; i++) if (out32[i] != 0) nz32++;
                if (nz32 == 0) return "pcm32 native fallback output all zeros";
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(p24);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(p32);
            }

            // 2) P2-53: 恶意指定非虚拟线物理扬声器作为注入端点必须被服务端硬拒绝
            DuplexPipe sHost, sClient;
            DuplexPipe.Create(out sHost, out sClient);
            AudioHostHub hub = new AudioHostHub();
            hub.HeadlessForTest = true;
            Thread tHub = new Thread(delegate() { hub.Handle(sHost); });
            tHub.IsBackground = true;
            tHub.Start();
            AudioClient cli = AudioClient.CreateForTest(sClient);
            try
            {
                DateTime dl = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < dl && cli.GetSnapshot().RenderDevices.Count == 0) Thread.Sleep(20);
                cli.ApplySettings(false, true, "mock-spk", "mock-spk", "", "");
                dl = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < dl && string.IsNullOrEmpty(cli.GetSnapshot().Warning)) Thread.Sleep(20);
                if (cli.GetSnapshot().UplinkActive || string.IsNullOrEmpty(cli.GetSnapshot().Warning))
                    return "physical speaker injection was not blocked";
            }
            finally
            {
                try { cli.Dispose(); } catch (Exception) { }
                try { hub.StopAll(); } catch (Exception) { }
            }

            // 3) P2-52: 锁屏后新连入音频通道必须被立刻拒绝关闭
            DuplexPipe sHost2, sClient2;
            DuplexPipe.Create(out sHost2, out sClient2);
            AudioHostHub lockedHub = new AudioHostHub();
            lockedHub.HeadlessForTest = true;
            lockedHub.SetSessionLocked(true);
            lockedHub.Handle(sHost2);
            byte t; byte[] pl;
            if (AudioProtocol.ReadFrame(sClient2, out t, out pl))
                return "locked audio hub unexpectedly accepted session";

            return null;
        }

        static void WriteReport(List<string> lines, string customPath)
        {
            try
            {
                string path = customPath;
                if (string.IsNullOrEmpty(path))
                {
                    string dir = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                    Directory.CreateDirectory(dir);
                    path = Path.Combine(dir, "audio_selftest.txt");
                }
                else
                {
                    string parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                }
                File.WriteAllLines(path, lines.ToArray(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        sealed class DuplexPipe : Stream
        {
            sealed class Pipe
            {
                readonly object lk = new object();
                readonly Queue<byte> q = new Queue<byte>();
                bool closed;
                public void Write(byte[] buf, int off, int count)
                {
                    lock (lk)
                    {
                        if (closed) throw new IOException("closed");
                        for (int i = 0; i < count; i++) q.Enqueue(buf[off + i]);
                        Monitor.PulseAll(lk);
                    }
                }
                public int Read(byte[] buf, int off, int count)
                {
                    lock (lk)
                    {
                        while (q.Count == 0 && !closed) Monitor.Wait(lk);
                        if (q.Count == 0) return 0;
                        int n = Math.Min(count, q.Count);
                        for (int i = 0; i < n; i++) buf[off + i] = q.Dequeue();
                        return n;
                    }
                }
                public void Close() { lock (lk) { closed = true; Monitor.PulseAll(lk); } }
            }

            readonly Pipe rx, tx;
            DuplexPipe(Pipe r, Pipe w) { rx = r; tx = w; }
            public static void Create(out DuplexPipe a, out DuplexPipe b)
            {
                Pipe ab = new Pipe(), ba = new Pipe();
                a = new DuplexPipe(ba, ab);
                b = new DuplexPipe(ab, ba);
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
            public override int Read(byte[] b, int o, int c) { return rx.Read(b, o, c); }
            public override void Write(byte[] b, int o, int c) { tx.Write(b, o, c); }
            public override void Close() { tx.Close(); rx.Close(); base.Close(); }
        }
    }
}
