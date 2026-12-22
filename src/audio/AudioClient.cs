using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using NewLanVnc.AppShare;
using NewLanVncViewer;

namespace NewLanVnc.Audio
{
    internal sealed class AudioRemoteSnapshot
    {
        public string HostName = "";
        public List<AudioEndpointInfo> RenderDevices = new List<AudioEndpointInfo>();
        public List<AudioEndpointInfo> CaptureDevices = new List<AudioEndpointInfo>();
        public string RecommendedCaptureRenderId = "";
        public string RecommendedInjectRenderId = "";
        public bool HasVirtualMic;
        public string SuggestedMeetingMicName = "";

        public bool DownlinkActive;
        public bool UplinkActive;
        public string CaptureRenderId = "";
        public string InjectRenderId = "";
        public string CaptureDeviceName = "";
        public string InjectDeviceName = "";
        public string HintMicName = "";
        public string Warning = "";
        public string Error = "";
    }

    /// <summary>
    /// 控制端（笔记本 B）双向远程音频客户端：
    /// - 复用 16000 TLS（SNI = nlv2-audio.local，强证书钉扎 + VNC 密码挑战认证）；
    /// - 下行：接收受控端主机会议/系统声音 → 本地 WASAPI 扬声器/耳机播放；
    /// - 上行：本地 WASAPI 通信麦克风采集（自带系统硬件 AEC/降噪）→ 推送给受控端虚拟麦注入端；
    /// - 支持本地瞬时闭麦、实时电平监控、外放防回声轻度闪避与设备热刷新。
    /// </summary>
    internal sealed class AudioClient : IDisposable
    {
        struct OutFrame { public byte Type; public byte[] Payload; }

        readonly TlsConnection tls;
        readonly Stream stream;
        readonly bool headless;

        readonly object sendLock = new object();
        // P2-51: 闭麦与 WriteLoop 写出上行 PCM 帧的原子门，消除出队与 WriteFrame 之间的在途尾音窗口
        readonly object upSendGate = new object();
        readonly Queue<OutFrame> ctrlQueue = new Queue<OutFrame>();
        readonly Queue<OutFrame> pcmQueue = new Queue<OutFrame>();
        readonly AutoResetEvent sendSig = new AutoResetEvent(false);

        readonly object stateLock = new object();
        readonly AudioRemoteSnapshot snap = new AudioRemoteSnapshot();

        readonly object localAudioLock = new object();
        WasapiPlayer downPlayer;
        WasapiCapturer micCapturer;
        string localMicId = "";
        string localPlayId = "";
        int localRecoverScheduled;

        volatile bool wantDownlink;
        volatile bool wantUplink;
        string selectedCaptureRenderId = "";
        string selectedInjectRenderId = "";
        volatile bool micMuted;
        volatile bool echoGuardEnabled = true;
        long configSeq;
        int recoverGen;

        uint upSeq;
        int upSilentRun;
        int downLevel;
        int upLevel;
        long lastDownLoudTicks;

        Thread readThread;
        Thread writeThread;
        Thread pingThread;
        volatile bool running;
        int stopFlag;

        public long DebugHeadlessRxDownFrames;
        public bool IsConnected { get { return running; } }
        public bool DownlinkEnabled { get { lock (stateLock) return wantDownlink; } }
        public bool UplinkEnabled { get { lock (stateLock) return wantUplink; } }
        public bool MicMuted { get { return micMuted; } }
        public bool EchoGuardEnabled { get { return echoGuardEnabled; } set { echoGuardEnabled = value; } }
        public int DownLevel { get { return Volatile.Read(ref downLevel); } }
        public int UpLevel { get { return Volatile.Read(ref upLevel); } }
        public string LocalMicId { get { lock (localAudioLock) return localMicId; } }
        public string LocalPlayId { get { lock (localAudioLock) return localPlayId; } }
        public string LocalError { get; private set; }

        public event Action StateChanged;
        public event Action<string> Closed;

        AudioClient(TlsConnection conn, Stream s, bool isHeadless)
        {
            tls = conn;
            stream = s;
            headless = isHeadless;
            LocalError = "";
        }

        public static AudioClient Connect(string host, int port, string password)
        {
            TlsConnection conn = null;
            bool ok = false;
            try
            {
                conn = TlsConnection.ConnectAudio(host, port);
                conn.Stream.ReadTimeout = 10000;
                conn.Stream.WriteTimeout = 10000;
                byte[] challenge = new byte[16];
                if (AudioProtocol.ReadExact(conn.Stream, challenge, 0, 16) < 16)
                    throw new Exception("音频通道握手中断（请确认对端已升级支持远程语音的版本）");
                byte[] resp = VncAuth.Response(password ?? "", challenge);
                conn.Stream.Write(resp, 0, resp.Length);
                conn.Stream.Flush();
                int authRes = conn.Stream.ReadByte();
                if (authRes != 0) throw new Exception("音频通道密码认证失败");

                // 认证完成后读保持无限（静音无包），写设有界 3 秒超时（R3-06-1: 避免黑洞/停读永久锁死发送线程）
                conn.Stream.ReadTimeout = Timeout.Infinite;
                conn.Stream.WriteTimeout = 3000;

                AudioClient cli = new AudioClient(conn, conn.Stream, false);
                cli.Start();
                ok = true;
                return cli;
            }
            finally
            {
                if (!ok && conn != null) { try { conn.Dispose(); } catch (Exception) { } }
            }
        }

        internal static AudioClient CreateForTest(Stream duplexStream)
        {
            AudioClient cli = new AudioClient(null, duplexStream, true);
            cli.Start();
            return cli;
        }

        void Start()
        {
            running = true;
            writeThread = new Thread(WriteLoop);
            writeThread.IsBackground = true;
            writeThread.Name = "AudioClientWrite";
            writeThread.Start();

            readThread = new Thread(ReadLoop);
            readThread.IsBackground = true;
            readThread.Name = "AudioClientRead";
            readThread.Start();

            pingThread = new Thread(PingLoop);
            pingThread.IsBackground = true;
            pingThread.Name = "AudioClientPing";
            pingThread.Start();

            Enqueue(AudioProtocol.MsgHello, new byte[] { (byte)AudioProtocol.Version }, false);
        }

        public AudioRemoteSnapshot GetSnapshot()
        {
            lock (stateLock)
            {
                AudioRemoteSnapshot copy = new AudioRemoteSnapshot();
                copy.HostName = snap.HostName;
                copy.RenderDevices = new List<AudioEndpointInfo>(snap.RenderDevices);
                copy.CaptureDevices = new List<AudioEndpointInfo>(snap.CaptureDevices);
                copy.RecommendedCaptureRenderId = snap.RecommendedCaptureRenderId;
                copy.RecommendedInjectRenderId = snap.RecommendedInjectRenderId;
                copy.HasVirtualMic = snap.HasVirtualMic;
                copy.SuggestedMeetingMicName = snap.SuggestedMeetingMicName;
                copy.DownlinkActive = snap.DownlinkActive;
                copy.UplinkActive = snap.UplinkActive;
                copy.CaptureRenderId = snap.CaptureRenderId;
                copy.InjectRenderId = snap.InjectRenderId;
                copy.CaptureDeviceName = snap.CaptureDeviceName;
                copy.InjectDeviceName = snap.InjectDeviceName;
                copy.HintMicName = snap.HintMicName;
                copy.Warning = snap.Warning;
                copy.Error = snap.Error;
                return copy;
            }
        }

        public void RefreshRemoteDevices()
        {
            if (running) Enqueue(AudioProtocol.MsgRefreshDevices, null, false);
        }

        public void SetMicMuted(bool muted)
        {
            if (muted)
            {
                // P2-51 + R3-06-1: 先原子置位闭麦并清队列，再短限时（30ms）尝试拿 upSendGate 确认在途帧结束；
                // 若对端停读导致 Writer 正卡在网络写，绝不阻塞 WPF UI 线程，转后台限时兜底（超时即断链保护隐私）。
                micMuted = true;
                Volatile.Write(ref upLevel, 0);
                lock (sendLock) pcmQueue.Clear();

                bool acquired = false;
                try
                {
                    acquired = Monitor.TryEnter(upSendGate, 30);
                    if (acquired)
                    {
                        lock (sendLock) pcmQueue.Clear();
                    }
                }
                finally
                {
                    if (acquired) Monitor.Exit(upSendGate);
                }
                if (!acquired && running)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool got = false;
                        try
                        {
                            got = Monitor.TryEnter(upSendGate, 400);
                            if (got)
                            {
                                lock (sendLock) pcmQueue.Clear();
                            }
                            else if (micMuted && running)
                            {
                                Stop("闭麦时发送通道阻塞，已自动断开音频以防泄露");
                            }
                        }
                        catch (Exception) { }
                        finally
                        {
                            if (got) Monitor.Exit(upSendGate);
                        }
                    });
                }
            }
            else
            {
                micMuted = false;
            }
            NotifyState();
        }

        public void ApplySettings(bool downlink, bool uplink, string remoteCaptureRenderId,
            string remoteInjectRenderId, string newLocalPlayId, string newLocalMicId)
        {
            if (!running) return;
            LocalError = "";

            long mySeq;
            // N07-1 / P2-49: 在 stateLock 内原子递增 configSeq 并更新期望状态，消除锁外读序号竞态
            lock (stateLock)
            {
                mySeq = Interlocked.Increment(ref configSeq);
                Interlocked.Increment(ref recoverGen);
                wantDownlink = downlink;
                wantUplink = uplink;
                if (remoteCaptureRenderId != null) selectedCaptureRenderId = remoteCaptureRenderId;
                if (remoteInjectRenderId != null) selectedInjectRenderId = remoteInjectRenderId;
            }

            bool downStartFailed = false;
            bool upStartFailed = false;
            if (!headless)
            {
                // P2-46: 严格禁止在持有 localAudioLock 期间获取 stateLock（消除与 ParseStatus 的 ABBA 死锁）
                lock (localAudioLock)
                {
                    bool playChanged = newLocalPlayId != null && !string.Equals(localPlayId, newLocalPlayId, StringComparison.OrdinalIgnoreCase);
                    if (newLocalPlayId != null) localPlayId = newLocalPlayId;
                    // P2-48: 若已有播放对象因热拔插报错停止（!IsRunning），必须清理并重建
                    if (!downlink || playChanged || (downPlayer != null && !downPlayer.IsRunning))
                    {
                        if (downPlayer != null) { try { downPlayer.Dispose(); } catch (Exception) { } downPlayer = null; }
                        Volatile.Write(ref downLevel, 0);
                    }
                    if (downlink && downPlayer == null)
                    {
                        WasapiPlayer ply = new WasapiPlayer(localPlayId, AudioProtocol.SampleRate, AudioProtocol.DownChannels,
                            delegate(string err)
                            {
                                LocalError = "本机扬声器播放中断，正在自动恢复：" + err;
                                NotifyState();
                                ScheduleLocalAutoRecover();
                            });
                        string devName, errMsg;
                        if (ply.Start(out devName, out errMsg))
                            downPlayer = ply;
                        else
                        {
                            ply.Dispose();
                            LocalError = "无法打开本机扬声器：" + (errMsg ?? "未知错误");
                            downStartFailed = true;
                        }
                    }

                    bool micChanged = newLocalMicId != null && !string.Equals(localMicId, newLocalMicId, StringComparison.OrdinalIgnoreCase);
                    if (newLocalMicId != null) localMicId = newLocalMicId;
                    if (!uplink || micChanged || (micCapturer != null && !micCapturer.IsRunning))
                    {
                        if (micCapturer != null) { try { micCapturer.Dispose(); } catch (Exception) { } micCapturer = null; }
                        Volatile.Write(ref upLevel, 0);
                    }
                    if (uplink && micCapturer == null)
                    {
                        WasapiCapturer cap = new WasapiCapturer(false, localMicId, AudioProtocol.SampleRate, AudioProtocol.UpChannels,
                            OnLocalMicFrame,
                            delegate(string err)
                            {
                                LocalError = "本机麦克风采集中断，正在自动恢复：" + err;
                                NotifyState();
                                ScheduleLocalAutoRecover();
                            });
                        string devName, errMsg;
                        if (cap.Start(out devName, out errMsg))
                            micCapturer = cap;
                        else
                        {
                            cap.Dispose();
                            LocalError = "无法打开本机麦克风：" + (errMsg ?? "请检查麦克风权限与连接");
                            upStartFailed = true;
                        }
                    }
                }
            }

            if (downStartFailed || upStartFailed)
            {
                lock (stateLock)
                {
                    if (Interlocked.Read(ref configSeq) == mySeq)
                    {
                        if (downStartFailed) wantDownlink = false;
                        if (upStartFailed) wantUplink = false;
                    }
                }
            }

            SendConfigToRemote(mySeq);
            NotifyState();
        }

        static readonly int[] RecoverBackoffMs = new int[] { 1500, 2500, 4000, 5000, 5000, 5000, 5000, 5000 };

        /// <summary>
        /// P2-48 + R3-06-2: 控制端本机耳机/麦克风热拔插报错后自动退避重试（最多 8 次覆盖约 33 秒拔插窗口），
        /// 且在进入 localAudioLock 后与 Start 完成后实时复查最新 wantDownlink/wantUplink，绝不重开用户已关闭的设备！
        /// </summary>
        void ScheduleLocalAutoRecover(int attempt = 0)
        {
            if (headless || !running) return;
            if (attempt < 0 || attempt >= RecoverBackoffMs.Length) return;
            if (Interlocked.Exchange(ref localRecoverScheduled, 1) != 0) return;
            int myGen = Interlocked.CompareExchange(ref recoverGen, 0, 0);
            int delayMs = RecoverBackoffMs[attempt];
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool shouldRetry = false;
                try
                {
                    Thread.Sleep(delayMs);
                    if (!running || headless) return;
                    if (Interlocked.CompareExchange(ref recoverGen, 0, 0) != myGen) return;
                    if (!wantDownlink && !wantUplink) return;

                    bool recoveredAny = false;
                    bool downStillMissing = false;
                    bool upStillMissing = false;
                    string lastErr = null;
                    lock (localAudioLock)
                    {
                        if (!running || Interlocked.CompareExchange(ref recoverGen, 0, 0) != myGen) return;
                        // R3-06-2: 持 localAudioLock 后实时核查最新 wantDownlink，防止过期快照重开已关设备
                        if (wantDownlink && (downPlayer == null || !downPlayer.IsRunning))
                        {
                            if (downPlayer != null) { try { downPlayer.Dispose(); } catch (Exception) { } downPlayer = null; }
                            WasapiPlayer ply = new WasapiPlayer(localPlayId, AudioProtocol.SampleRate, AudioProtocol.DownChannels,
                                delegate(string err) { LocalError = "本机扬声器播放中断，正在自动恢复：" + err; NotifyState(); ScheduleLocalAutoRecover(0); });
                            string dn, em;
                            if (ply.Start(out dn, out em))
                            {
                                if (wantDownlink && running) { downPlayer = ply; recoveredAny = true; }
                                else { try { ply.Dispose(); } catch (Exception) { } }
                            }
                            else
                            {
                                ply.Dispose();
                                if (wantDownlink && !string.IsNullOrEmpty(localPlayId))
                                {
                                    WasapiPlayer fb = new WasapiPlayer("", AudioProtocol.SampleRate, AudioProtocol.DownChannels,
                                        delegate(string err) { LocalError = "本机扬声器播放中断，正在自动恢复：" + err; NotifyState(); ScheduleLocalAutoRecover(0); });
                                    if (fb.Start(out dn, out em))
                                    {
                                        if (wantDownlink && running) { localPlayId = ""; downPlayer = fb; recoveredAny = true; }
                                        else { try { fb.Dispose(); } catch (Exception) { } }
                                    }
                                    else { fb.Dispose(); downStillMissing = wantDownlink; lastErr = "本机扬声器等待重新插入：" + (em ?? "未检测到可用扬声器"); }
                                }
                                else { downStillMissing = wantDownlink; lastErr = "本机扬声器等待重新插入：" + (em ?? "未检测到可用扬声器"); }
                            }
                        }
                        // R3-06-2: 持 localAudioLock 后实时核查最新 wantUplink，防止过期快照重开已关麦克风
                        if (wantUplink && (micCapturer == null || !micCapturer.IsRunning))
                        {
                            if (micCapturer != null) { try { micCapturer.Dispose(); } catch (Exception) { } micCapturer = null; }
                            WasapiCapturer cap = new WasapiCapturer(false, localMicId, AudioProtocol.SampleRate, AudioProtocol.UpChannels,
                                OnLocalMicFrame,
                                delegate(string err) { LocalError = "本机麦克风采集中断，正在自动恢复：" + err; NotifyState(); ScheduleLocalAutoRecover(0); });
                            string dn, em;
                            if (cap.Start(out dn, out em))
                            {
                                if (wantUplink && running) { micCapturer = cap; recoveredAny = true; }
                                else { try { cap.Dispose(); } catch (Exception) { } }
                            }
                            else
                            {
                                cap.Dispose();
                                if (wantUplink && !string.IsNullOrEmpty(localMicId))
                                {
                                    WasapiCapturer fb = new WasapiCapturer(false, "", AudioProtocol.SampleRate, AudioProtocol.UpChannels,
                                        OnLocalMicFrame,
                                        delegate(string err) { LocalError = "本机麦克风采集中断，正在自动恢复：" + err; NotifyState(); ScheduleLocalAutoRecover(0); });
                                    if (fb.Start(out dn, out em))
                                    {
                                        if (wantUplink && running) { localMicId = ""; micCapturer = fb; recoveredAny = true; }
                                        else { try { fb.Dispose(); } catch (Exception) { } }
                                    }
                                    else { fb.Dispose(); upStillMissing = wantUplink; lastErr = "本机麦克风等待重新插入：" + (em ?? "未检测到可用麦克风"); }
                                }
                                else { upStillMissing = wantUplink; lastErr = "本机麦克风等待重新插入：" + (em ?? "未检测到可用麦克风"); }
                            }
                        }
                    }
                    shouldRetry = (downStillMissing || upStillMissing)
                        && running
                        && Interlocked.CompareExchange(ref recoverGen, 0, 0) == myGen
                        && (attempt + 1 < RecoverBackoffMs.Length);
                    if (lastErr != null) LocalError = lastErr;
                    else if (recoveredAny) LocalError = "";
                    NotifyState();
                }
                catch (Exception) { }
                finally
                {
                    Interlocked.Exchange(ref localRecoverScheduled, 0);
                }
                if (shouldRetry)
                    ScheduleLocalAutoRecover(attempt + 1);
            });
        }

        internal void DebugSendUpPcmForTest(byte[] pcm)
        {
            if (pcm != null && pcm.Length > 0)
                OnLocalMicFrame(pcm, 0, pcm.Length);
        }

        void SendConfigToRemote(long seq)
        {
            Dictionary<string, object> cfg = new Dictionary<string, object>();
            lock (stateLock)
            {
                cfg["seq"] = seq;
                cfg["downlink"] = wantDownlink;
                cfg["uplink"] = wantUplink;
                cfg["captureRenderId"] = selectedCaptureRenderId ?? "";
                cfg["injectRenderId"] = selectedInjectRenderId ?? "";
            }
            Enqueue(AudioProtocol.MsgConfig, Encoding.UTF8.GetBytes(MiniJson.Serialize(cfg)), false);
        }

        void OnLocalMicFrame(byte[] pcm, int offset, int count)
        {
            if (!running) return;
            if (micMuted || !wantUplink)
            {
                Volatile.Write(ref upLevel, 0);
                return;
            }

            byte[] sendBuf = pcm;
            int sendOff = offset;
            // 外放防回声轻度闪避：若下行正在大声播放（距上次高电平 < 180ms），衰减上行麦增益减少外放串音
            if (echoGuardEnabled && wantDownlink)
            {
                long ageMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastDownLoudTicks)) / TimeSpan.TicksPerMillisecond;
                if (ageMs >= 0 && ageMs < 180)
                {
                    sendBuf = new byte[count];
                    Buffer.BlockCopy(pcm, offset, sendBuf, 0, count);
                    sendOff = 0;
                    AudioProtocol.ApplyGainInPlace(sendBuf, 0, count, 0.14f);
                }
            }

            int lvl = AudioProtocol.ComputePeakLevel(sendBuf, sendOff, count);
            Volatile.Write(ref upLevel, lvl);

            if (lvl == 0)
            {
                upSilentRun++;
                if (upSilentRun > 10 && (upSilentRun % 10) != 0) return;
                if (upSilentRun > 10)
                {
                    Enqueue(AudioProtocol.MsgUpPcm, AudioProtocol.EncodePcmPacket(++upSeq, AudioProtocol.PcmFlagSilence, null, 0, 0), true);
                    return;
                }
            }
            else
            {
                upSilentRun = 0;
            }

            byte[] pkt = AudioProtocol.EncodePcmPacket(++upSeq, 0, sendBuf, sendOff, count);
            Enqueue(AudioProtocol.MsgUpPcm, pkt, true);
        }

        void ReadLoop()
        {
            try
            {
                while (running)
                {
                    byte type;
                    byte[] payload;
                    if (!AudioProtocol.ReadFrame(stream, out type, out payload)) break;
                    HandleMessage(type, payload);
                }
            }
            catch (Exception e)
            {
                if (running) Log.Info("audio client read ended: " + e.Message);
            }
            if (running) Stop("音频通道已断开");
        }

        void HandleMessage(byte type, byte[] payload)
        {
            switch (type)
            {
                case AudioProtocol.MsgDeviceList:
                    ParseDeviceList(payload);
                    NotifyState();
                    break;

                case AudioProtocol.MsgStatus:
                    ParseStatus(payload);
                    NotifyState();
                    break;

                case AudioProtocol.MsgDownPcm:
                    HandleDownPcm(payload);
                    break;

                case AudioProtocol.MsgPing:
                    Enqueue(AudioProtocol.MsgPong, null, false);
                    break;

                case AudioProtocol.MsgPong:
                    break;

                case AudioProtocol.MsgBye:
                    Stop("对端已关闭音频");
                    break;
            }
        }

        void ParseDeviceList(byte[] payload)
        {
            string json = (payload != null && payload.Length > 0) ? Encoding.UTF8.GetString(payload) : "{}";
            Dictionary<string, object> o = MiniJson.ParseObject(json);
            if (o == null) return;

            List<AudioEndpointInfo> renders = new List<AudioEndpointInfo>();
            object rRaw;
            if (o.TryGetValue("renderDevices", out rRaw) && rRaw is List<object>)
            {
                List<object> rl = (List<object>)rRaw;
                for (int i = 0; i < rl.Count; i++)
                {
                    Dictionary<string, object> m = rl[i] as Dictionary<string, object>;
                    if (m != null) renders.Add(AudioEndpointInfo.FromMap(m));
                }
            }

            List<AudioEndpointInfo> captures = new List<AudioEndpointInfo>();
            object cRaw;
            if (o.TryGetValue("captureDevices", out cRaw) && cRaw is List<object>)
            {
                List<object> cl = (List<object>)cRaw;
                for (int i = 0; i < cl.Count; i++)
                {
                    Dictionary<string, object> m = cl[i] as Dictionary<string, object>;
                    if (m != null) captures.Add(AudioEndpointInfo.FromMap(m));
                }
            }

            lock (stateLock)
            {
                snap.HostName = MiniJson.GetString(o, "hostName", "");
                snap.RenderDevices = renders;
                snap.CaptureDevices = captures;
                snap.RecommendedCaptureRenderId = MiniJson.GetString(o, "recommendedCaptureRenderId", "");
                snap.RecommendedInjectRenderId = MiniJson.GetString(o, "recommendedInjectRenderId", "");
                snap.HasVirtualMic = MiniJson.GetBool(o, "hasVirtualMic", false);
                snap.SuggestedMeetingMicName = MiniJson.GetString(o, "suggestedMeetingMicName", "");
                if (string.IsNullOrEmpty(selectedCaptureRenderId))
                    selectedCaptureRenderId = snap.RecommendedCaptureRenderId;
                if (string.IsNullOrEmpty(selectedInjectRenderId))
                    selectedInjectRenderId = snap.RecommendedInjectRenderId;
            }
        }

        void ParseStatus(byte[] payload)
        {
            string json = (payload != null && payload.Length > 0) ? Encoding.UTF8.GetString(payload) : "{}";
            Dictionary<string, object> o = MiniJson.ParseObject(json);
            if (o == null) return;
            long respSeq = MiniJson.GetLong(o, "configSeq", 0);
            long matchedSeq = -1;
            bool stopLocalMic = false;
            bool stopLocalPlay = false;

            // P2-46 / P2-49 / N07-1: 在 stateLock 内原子读取 curSeq，绝不用锁外过期序号覆盖新配置
            lock (stateLock)
            {
                long curSeq = Interlocked.Read(ref configSeq);
                snap.DownlinkActive = MiniJson.GetBool(o, "downlinkActive", false);
                snap.UplinkActive = MiniJson.GetBool(o, "uplinkActive", false);
                snap.CaptureRenderId = MiniJson.GetString(o, "captureRenderId", "");
                snap.InjectRenderId = MiniJson.GetString(o, "injectRenderId", "");
                snap.CaptureDeviceName = MiniJson.GetString(o, "captureDeviceName", "");
                snap.InjectDeviceName = MiniJson.GetString(o, "injectDeviceName", "");
                snap.HintMicName = MiniJson.GetString(o, "hintMicName", "");
                snap.Warning = MiniJson.GetString(o, "warning", "");
                snap.Error = MiniJson.GetString(o, "error", "");

                if (respSeq >= curSeq)
                {
                    matchedSeq = curSeq;
                    if (!snap.UplinkActive && wantUplink)
                    {
                        wantUplink = false;
                        stopLocalMic = true;
                        Volatile.Write(ref upLevel, 0);
                    }
                    if (!snap.DownlinkActive && wantDownlink)
                    {
                        wantDownlink = false;
                        stopLocalPlay = true;
                        Volatile.Write(ref downLevel, 0);
                    }
                }
            }

            if (stopLocalMic || stopLocalPlay)
            {
                lock (localAudioLock)
                {
                    // N07-2: 获取 localAudioLock 后二次校验 configSeq 未推进，绝不误 Dispose 刚被新配置重建的本地设备！
                    if (Interlocked.Read(ref configSeq) != matchedSeq) return;
                    if (stopLocalMic && micCapturer != null)
                    {
                        try { micCapturer.Dispose(); } catch (Exception) { }
                        micCapturer = null;
                    }
                    if (stopLocalPlay && downPlayer != null)
                    {
                        try { downPlayer.Dispose(); } catch (Exception) { }
                        downPlayer = null;
                    }
                }
            }
        }

        void HandleDownPcm(byte[] payload)
        {
            uint seq; byte flags; int off, len;
            if (!AudioProtocol.DecodePcmPacket(payload, out seq, out flags, out off, out len)) return;
            if ((flags & AudioProtocol.PcmFlagSilence) != 0 || len <= 0)
            {
                Volatile.Write(ref downLevel, 0);
                return;
            }
            int lvl = AudioProtocol.ComputePeakLevel(payload, off, len);
            Volatile.Write(ref downLevel, lvl);
            if (lvl >= 12)
                Interlocked.Exchange(ref lastDownLoudTicks, DateTime.UtcNow.Ticks);

            if (headless)
            {
                Interlocked.Increment(ref DebugHeadlessRxDownFrames);
                return;
            }

            WasapiPlayer ply;
            lock (localAudioLock) ply = downPlayer;
            if (ply != null) ply.PushPcm(payload, off, len);
        }

        void Enqueue(byte type, byte[] payload, bool isPcm)
        {
            if (!running) return;
            OutFrame f; f.Type = type; f.Payload = payload ?? new byte[0];
            lock (sendLock)
            {
                if (isPcm)
                {
                    while (pcmQueue.Count >= 6) pcmQueue.Dequeue();
                    pcmQueue.Enqueue(f);
                }
                else
                {
                    if (ctrlQueue.Count < 128) ctrlQueue.Enqueue(f);
                }
            }
            try { sendSig.Set(); } catch (Exception) { }
        }

        void WriteLoop()
        {
            try
            {
                while (running)
                {
                    OutFrame f;
                    bool has = false;
                    lock (sendLock)
                    {
                        if (ctrlQueue.Count > 0) { f = ctrlQueue.Dequeue(); has = true; }
                        else if (pcmQueue.Count > 0) { f = pcmQueue.Dequeue(); has = true; }
                        else f = new OutFrame();
                    }
                    if (!has) { sendSig.WaitOne(50); continue; }
                    // P2-51: 上行 PCM 帧发送与 SetMicMuted(true) 共用原子门，彻底消除闭麦瞬间在途单帧发出
                    if (f.Type == AudioProtocol.MsgUpPcm)
                    {
                        lock (upSendGate)
                        {
                            if (micMuted) continue;
                            AudioProtocol.WriteFrame(stream, f.Type, f.Payload, null);
                        }
                    }
                    else
                    {
                        AudioProtocol.WriteFrame(stream, f.Type, f.Payload, null);
                    }
                }
            }
            catch (Exception)
            {
                if (running) Stop("音频发送通道中断");
            }
        }

        void PingLoop()
        {
            while (running)
            {
                Thread.Sleep(5000);
                if (!running) break;
                Enqueue(AudioProtocol.MsgPing, null, false);
            }
        }

        void NotifyState()
        {
            Action cb = StateChanged;
            if (cb != null) { try { cb(); } catch (Exception) { } }
        }

        public void Stop(string reason)
        {
            if (Interlocked.Exchange(ref stopFlag, 1) != 0) return;
            running = false;
            lock (localAudioLock)
            {
                try { if (micCapturer != null) micCapturer.Dispose(); } catch (Exception) { }
                micCapturer = null;
                try { if (downPlayer != null) downPlayer.Dispose(); } catch (Exception) { }
                downPlayer = null;
            }
            try { AudioProtocol.WriteFrame(stream, AudioProtocol.MsgBye, null, null); } catch (Exception) { }
            try { sendSig.Set(); } catch (Exception) { }
            try { if (tls != null) tls.Dispose(); else stream.Close(); } catch (Exception) { }

            Action<string> cb = Closed;
            Closed = null;
            if (cb != null) { try { cb(reason ?? "已断开"); } catch (Exception) { } }
        }

        public void Dispose()
        {
            Stop("已关闭");
            try { sendSig.Dispose(); } catch (Exception) { }
        }
    }
}
