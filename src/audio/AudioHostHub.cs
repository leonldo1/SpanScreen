using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using NewLanVnc.AppShare;

namespace NewLanVnc.Audio
{
    /// <summary>
    /// 受控端（主机 A）双向远程音频中枢：
    /// - 运行在交互用户会话（AgentHost）内，通过 16000 TLS SNI nlv2-audio.local 接入；
    /// - 下行：WASAPI Loopback 抓取本机会议/系统播放声音 → 实时推送给控制端笔记本；
    /// - 上行：接收控制端笔记本麦克风语音 → 写入本机虚拟音频驱动渲染端（如 CABLE Input），
    ///   从而让腾讯会议/飞书会议通过配对虚拟麦克风（如 CABLE Output）正常拾音；
    /// - 内置防同端点回声自环守卫与静音帧抑制，单活跃会话互斥、断开即释声卡。
    /// </summary>
    internal sealed class AudioHostHub
    {
        sealed class ActiveSession : IDisposable
        {
            struct OutFrame { public byte Type; public byte[] Payload; }

            readonly Stream stream;
            readonly bool headless;
            readonly object sendLock = new object();
            readonly Queue<OutFrame> ctrlQueue = new Queue<OutFrame>();
            readonly Queue<OutFrame> pcmQueue = new Queue<OutFrame>();
            readonly AutoResetEvent sendSig = new AutoResetEvent(false);

            readonly object audioLock = new object();
            WasapiCapturer downCapturer;
            WasapiPlayer upPlayer;

            List<AudioEndpointInfo> lastRenderList = new List<AudioEndpointInfo>();
            List<AudioEndpointInfo> lastCaptureList = new List<AudioEndpointInfo>();

            bool downlinkWanted;
            bool uplinkWanted;
            string captureRenderId = "";
            string injectRenderId = "";
            string activeCaptureName = "";
            string activeInjectName = "";
            string hintMicName = "";
            string lastWarning = "";
            string lastError = "";
            long lastConfigSeq;

            uint downSeq;
            int silentRunCount;
            long lastRxTicks;
            Thread writeThread;
            volatile bool running;
            int stopFlag;
            readonly Action<bool, bool> onIndicatorChanged;

            public long HeadlessRxUpFrames;

            public ActiveSession(Stream s, bool isHeadless, Action<bool, bool> indicatorChanged)
            {
                stream = s;
                headless = isHeadless;
                onIndicatorChanged = indicatorChanged;
            }

            public void Run()
            {
                running = true;
                lastRxTicks = DateTime.UtcNow.Ticks;
                writeThread = new Thread(WriteLoop);
                writeThread.IsBackground = true;
                writeThread.Name = "AudioHostWrite";
                writeThread.Start();

                try
                {
                    // 先行推送设备列表（兼容收到 MsgHello 后再推送，双保险）
                    while (running)
                    {
                        byte type;
                        byte[] payload;
                        if (!AudioProtocol.ReadFrame(stream, out type, out payload)) break;
                        Interlocked.Exchange(ref lastRxTicks, DateTime.UtcNow.Ticks);
                        HandleMessage(type, payload);
                    }
                }
                catch (Exception e)
                {
                    if (running) Log.Info("audio host read ended: " + e.Message);
                }
                finally
                {
                    Stop("会话结束");
                }
            }

            void HandleMessage(byte type, byte[] payload)
            {
                switch (type)
                {
                    case AudioProtocol.MsgHello:
                    case AudioProtocol.MsgRefreshDevices:
                        SendDeviceList();
                        SendStatus();
                        break;

                    case AudioProtocol.MsgConfig:
                        ApplyConfig(payload);
                        break;

                    case AudioProtocol.MsgUpPcm:
                        HandleUpPcm(payload);
                        break;

                    case AudioProtocol.MsgPing:
                        Enqueue(AudioProtocol.MsgPong, null, false);
                        break;

                    case AudioProtocol.MsgPong:
                        break;

                    case AudioProtocol.MsgBye:
                        Stop("控制端断开音频");
                        break;
                }
            }

            void SendDeviceList()
            {
                List<AudioEndpointInfo> renders;
                List<AudioEndpointInfo> captures;
                if (headless)
                {
                    renders = new List<AudioEndpointInfo>();
                    AudioEndpointInfo r1 = new AudioEndpointInfo { Id = "mock-spk", Name = "扬声器 (Realtek Audio)", IsDefault = true, IsVirtualCable = false };
                    AudioEndpointInfo r2 = new AudioEndpointInfo { Id = "mock-vbcable-in", Name = "CABLE Input (VB-Audio Virtual Cable)", IsDefault = false, IsVirtualCable = true };
                    renders.Add(r1); renders.Add(r2);
                    captures = new List<AudioEndpointInfo>();
                    captures.Add(new AudioEndpointInfo { Id = "mock-vbcable-out", Name = "CABLE Output (VB-Audio Virtual Cable)", IsDefault = true, IsVirtualCable = false });
                }
                else
                {
                    renders = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eRender);
                    captures = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eCapture);
                }

                lastRenderList = renders;
                lastCaptureList = captures;

                string recCapId, recInjId;
                AudioDeviceAdvisor.ChooseRecommendedDevices(renders, out recCapId, out recInjId);

                string recInjName = FindNameById(renders, recInjId);
                string suggestedMic = AudioDeviceAdvisor.SuggestMeetingMicName(recInjName, captures);

                List<object> rList = new List<object>();
                for (int i = 0; i < renders.Count; i++) rList.Add(renders[i].ToMap());
                List<object> cList = new List<object>();
                for (int i = 0; i < captures.Count; i++) cList.Add(captures[i].ToMap());

                Dictionary<string, object> o = new Dictionary<string, object>();
                o["version"] = AudioProtocol.Version;
                o["hostName"] = Environment.MachineName;
                o["renderDevices"] = rList;
                o["captureDevices"] = cList;
                o["recommendedCaptureRenderId"] = recCapId;
                o["recommendedInjectRenderId"] = recInjId;
                o["hasVirtualMic"] = !string.IsNullOrEmpty(recInjId);
                o["suggestedMeetingMicName"] = suggestedMic;
                Enqueue(AudioProtocol.MsgDeviceList, Encoding.UTF8.GetBytes(MiniJson.Serialize(o)), false);
            }

            void ApplyConfig(byte[] payload)
            {
                string json = (payload != null && payload.Length > 0) ? Encoding.UTF8.GetString(payload) : "{}";
                Dictionary<string, object> cfg = MiniJson.ParseObject(json) ?? new Dictionary<string, object>();
                bool wantDown = MiniJson.GetBool(cfg, "downlink", false);
                bool wantUp = MiniJson.GetBool(cfg, "uplink", false);
                string capId = MiniJson.GetString(cfg, "captureRenderId", "");
                string injId = MiniJson.GetString(cfg, "injectRenderId", "");
                long cfgSeq = MiniJson.GetLong(cfg, "seq", 0);

                if (!headless)
                {
                    lastRenderList = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eRender);
                    lastCaptureList = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eCapture);
                }

                string recCap, recInj;
                AudioDeviceAdvisor.ChooseRecommendedDevices(lastRenderList, out recCap, out recInj);
                if (string.IsNullOrEmpty(capId)) capId = recCap;
                if (string.IsNullOrEmpty(injId)) injId = recInj;

                lastWarning = "";
                lastError = "";

                // P2-47: 先核实显式请求的端点确实存在于活跃列表中（绝不静默回退默认扬声器导致自环）
                AudioEndpointInfo capEp = FindEndpointById(lastRenderList, capId);
                AudioEndpointInfo injEp = FindEndpointById(lastRenderList, injId);
                if (wantDown && !string.IsNullOrEmpty(capId) && capEp == null)
                {
                    wantDown = false;
                    lastError = "所选主机听音播放设备已不可用或已拔出，请刷新设备列表后重试。";
                }
                if (wantUp)
                {
                    if (string.IsNullOrEmpty(injId) || injEp == null)
                    {
                        wantUp = false;
                        lastError = "所选主机虚拟麦克风驱动不可用（推荐安装免费且具微软 WHQL 签名的 VB-Cable）。";
                    }
                    else if (!injEp.IsVirtualCable)
                    {
                        // P2-53: 协议层硬拦截——上行麦克风仅允许注入已识别虚拟音频线，严禁向物理扬声器公放！
                        wantUp = false;
                        lastWarning = "安全拦截：上行麦克风仅允许注入虚拟音频线（如 VB-Cable），禁止直接向受控端物理扬声器外放。";
                    }
                }

                // 防自环回声铁律：绝不允许同时抓取并写入同一个音频端点！
                if (AudioDeviceAdvisor.IsSelfLoopConflict(wantDown, wantUp, capId, injId))
                {
                    wantUp = false;
                    lastWarning = "为防止产生刺耳回声自环，听音抓取设备与虚拟麦注入设备不能相同；请在主机安装虚拟音频线（如 VB-Cable）或分别选择两个不同播放设备。";
                }

                bool downActiveNow = false;
                bool upActiveNow = false;
                lock (audioLock)
                {
                    if (cfgSeq > lastConfigSeq) lastConfigSeq = cfgSeq;

                    // P2-48: 除设备 ID 切换外，若旧采集/播放对象已因热拔插报错停止（!IsRunning），必须释放并重建！
                    bool needRestartDown = !wantDown
                        || (downCapturer != null && (!downCapturer.IsRunning
                            || !string.Equals(captureRenderId, capId, StringComparison.OrdinalIgnoreCase)));
                    if (needRestartDown && downCapturer != null)
                    {
                        try { downCapturer.Dispose(); } catch (Exception) { }
                        downCapturer = null;
                        activeCaptureName = "";
                    }

                    bool needRestartUp = !wantUp
                        || (upPlayer != null && (!upPlayer.IsRunning
                            || !string.Equals(injectRenderId, injId, StringComparison.OrdinalIgnoreCase)));
                    if (needRestartUp && upPlayer != null)
                    {
                        try { upPlayer.Dispose(); } catch (Exception) { }
                        upPlayer = null;
                        activeInjectName = "";
                    }

                    downlinkWanted = wantDown;
                    uplinkWanted = wantUp;
                    captureRenderId = capId;
                    injectRenderId = injId;

                    if (wantDown && downCapturer == null)
                    {
                        if (headless)
                        {
                            activeCaptureName = FindNameById(lastRenderList, capId);
                            // 无硬件自检模式：立即回发一帧 20ms 测试音
                            byte[] testPcm = new byte[AudioProtocol.DownFrameBytes];
                            testPcm[0] = 0x10; testPcm[1] = 0x08;
                            SendDownPcm(testPcm, 0, testPcm.Length);
                        }
                        else
                        {
                            WasapiCapturer cap = new WasapiCapturer(true, capId,
                                AudioProtocol.SampleRate, AudioProtocol.DownChannels,
                                OnDownPcmCaptured,
                                delegate(string err)
                                {
                                    lastError = "主机听音采集中断：" + err;
                                    SendStatus();
                                    NotifyIndicator();
                                });
                            string devName, errMsg;
                            if (cap.Start(out devName, out errMsg))
                            {
                                downCapturer = cap;
                                activeCaptureName = devName;
                                Log.Info("audio host downlink started: " + devName);
                            }
                            else
                            {
                                cap.Dispose();
                                downlinkWanted = false;
                                lastError = errMsg ?? "无法启动主机听音采集";
                                Log.Info("audio host downlink failed: " + lastError);
                            }
                        }
                    }

                    if (wantUp && upPlayer == null)
                    {
                        if (string.IsNullOrEmpty(injId))
                        {
                            uplinkWanted = false;
                            lastError = "主机未检测到虚拟麦克风驱动（推荐安装免费且具微软 WHQL 签名的 VB-Cable）";
                        }
                        else if (headless)
                        {
                            activeInjectName = FindNameById(lastRenderList, injId);
                            hintMicName = AudioDeviceAdvisor.SuggestMeetingMicName(activeInjectName, lastCaptureList);
                        }
                        else
                        {
                            WasapiPlayer ply = new WasapiPlayer(injId,
                                AudioProtocol.SampleRate, AudioProtocol.UpChannels,
                                delegate(string err)
                                {
                                    lastError = "主机虚拟麦注入中断：" + err;
                                    SendStatus();
                                    NotifyIndicator();
                                });
                            string devName, errMsg;
                            if (ply.Start(out devName, out errMsg))
                            {
                                upPlayer = ply;
                                activeInjectName = devName;
                                hintMicName = AudioDeviceAdvisor.SuggestMeetingMicName(devName, lastCaptureList);
                                Log.Info("audio host uplink inject started: " + devName + " -> mic=" + hintMicName);
                            }
                            else
                            {
                                ply.Dispose();
                                uplinkWanted = false;
                                lastError = errMsg ?? "无法打开虚拟麦克风注入设备";
                                Log.Info("audio host uplink inject failed: " + lastError);
                            }
                        }
                    }
                    else if (!wantUp)
                    {
                        hintMicName = "";
                    }

                    downActiveNow = headless ? downlinkWanted : (downCapturer != null && downCapturer.IsRunning);
                    upActiveNow = headless ? uplinkWanted : (upPlayer != null && upPlayer.IsRunning);
                }

                if (onIndicatorChanged != null)
                {
                    try { onIndicatorChanged(downActiveNow, upActiveNow); } catch (Exception) { }
                }
                SendStatus();
            }

            void NotifyIndicator()
            {
                if (onIndicatorChanged == null) return;
                bool d, u;
                lock (audioLock)
                {
                    d = headless ? downlinkWanted : (downCapturer != null && downCapturer.IsRunning);
                    u = headless ? uplinkWanted : (upPlayer != null && upPlayer.IsRunning);
                }
                try { onIndicatorChanged(d, u); } catch (Exception) { }
            }

            void OnDownPcmCaptured(byte[] pcm, int offset, int count)
            {
                if (!running) return;
                SendDownPcm(pcm, offset, count);
            }

            void SendDownPcm(byte[] pcm, int offset, int count)
            {
                int level = AudioProtocol.ComputePeakLevel(pcm, offset, count);
                if (level == 0)
                {
                    silentRunCount++;
                    // 连续静音超过 10 帧（200ms）后进入省带宽模式，每 10 帧发一次静音心跳包
                    if (silentRunCount > 10 && (silentRunCount % 10) != 0) return;
                    if (silentRunCount > 10)
                    {
                        byte[] pktSil = AudioProtocol.EncodePcmPacket(++downSeq, AudioProtocol.PcmFlagSilence, null, 0, 0);
                        Enqueue(AudioProtocol.MsgDownPcm, pktSil, true);
                        return;
                    }
                }
                else
                {
                    silentRunCount = 0;
                }
                byte[] pkt = AudioProtocol.EncodePcmPacket(++downSeq, 0, pcm, offset, count);
                Enqueue(AudioProtocol.MsgDownPcm, pkt, true);
            }

            void HandleUpPcm(byte[] payload)
            {
                uint seq; byte flags; int off, len;
                if (!AudioProtocol.DecodePcmPacket(payload, out seq, out flags, out off, out len)) return;
                if ((flags & AudioProtocol.PcmFlagSilence) != 0 || len <= 0) return;
                if (headless)
                {
                    Interlocked.Increment(ref HeadlessRxUpFrames);
                    return;
                }
                WasapiPlayer ply;
                lock (audioLock) ply = upPlayer;
                if (ply != null) ply.PushPcm(payload, off, len);
            }

            void SendStatus()
            {
                Dictionary<string, object> o = new Dictionary<string, object>();
                lock (audioLock)
                {
                    o["downlinkActive"] = headless ? downlinkWanted : (downCapturer != null && downCapturer.IsRunning);
                    o["uplinkActive"] = headless ? uplinkWanted : (upPlayer != null && upPlayer.IsRunning);
                    o["configSeq"] = lastConfigSeq;
                    o["captureRenderId"] = captureRenderId ?? "";
                    o["injectRenderId"] = injectRenderId ?? "";
                    o["captureDeviceName"] = activeCaptureName ?? "";
                    o["injectDeviceName"] = activeInjectName ?? "";
                    o["hintMicName"] = hintMicName ?? "";
                    o["warning"] = lastWarning ?? "";
                    o["error"] = lastError ?? "";
                }
                Enqueue(AudioProtocol.MsgStatus, Encoding.UTF8.GetBytes(MiniJson.Serialize(o)), false);
            }

            void Enqueue(byte type, byte[] payload, bool isPcm)
            {
                if (!running) return;
                OutFrame f; f.Type = type; f.Payload = payload ?? new byte[0];
                lock (sendLock)
                {
                    if (isPcm)
                    {
                        // 音频实时优先：发不出去宁可丢最旧帧也绝不堆高延迟（最多排队 6 帧 = 120ms）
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
                        AudioProtocol.WriteFrame(stream, f.Type, f.Payload, null);
                    }
                }
                catch (Exception)
                {
                    if (running) Stop("音频发送通道断开");
                }
            }

            static AudioEndpointInfo FindEndpointById(List<AudioEndpointInfo> list, string id)
            {
                if (list == null || string.IsNullOrEmpty(id)) return null;
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].Id, id, StringComparison.OrdinalIgnoreCase))
                        return list[i];
                }
                return null;
            }

            static string FindNameById(List<AudioEndpointInfo> list, string id)
            {
                AudioEndpointInfo ep = FindEndpointById(list, id);
                return ep != null ? (ep.Name ?? "") : "";
            }

            public void Stop(string reason)
            {
                if (Interlocked.Exchange(ref stopFlag, 1) != 0) return;
                running = false;
                lock (audioLock)
                {
                    try { if (downCapturer != null) downCapturer.Dispose(); } catch (Exception) { }
                    downCapturer = null;
                    try { if (upPlayer != null) upPlayer.Dispose(); } catch (Exception) { }
                    upPlayer = null;
                }
                if (onIndicatorChanged != null)
                {
                    try { onIndicatorChanged(false, false); } catch (Exception) { }
                }
                try { sendSig.Set(); } catch (Exception) { }
                try { stream.Close(); } catch (Exception) { }
            }

            public void Dispose()
            {
                Stop("释放");
                try { sendSig.Dispose(); } catch (Exception) { }
            }
        }

        /// <summary>P1-10: 受控端常驻可见顶置小浮条（不抢焦点，实时提示正在远程听音/虚拟麦注入，支持一键断开）。</summary>
        sealed class AudioActiveBanner : System.Windows.Forms.Form
        {
            readonly System.Windows.Forms.Label label;
            protected override bool ShowWithoutActivation { get { return true; } }

            public AudioActiveBanner(Action onDisconnect)
            {
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = System.Windows.Forms.FormStartPosition.Manual;
                BackColor = System.Drawing.Color.FromArgb(26, 32, 44);
                ForeColor = System.Drawing.Color.White;
                Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
                Size = new System.Drawing.Size(340, 32);

                label = new System.Windows.Forms.Label();
                label.AutoSize = false;
                label.SetBounds(12, 0, 238, 32);
                label.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
                label.ForeColor = System.Drawing.Color.White;
                Controls.Add(label);

                System.Windows.Forms.Button btn = new System.Windows.Forms.Button();
                btn.Text = "立即断开";
                btn.FlatStyle = System.Windows.Forms.FlatStyle.Flat;
                btn.FlatAppearance.BorderSize = 0;
                btn.BackColor = System.Drawing.Color.FromArgb(220, 38, 38);
                btn.ForeColor = System.Drawing.Color.White;
                btn.SetBounds(256, 4, 76, 24);
                btn.Cursor = System.Windows.Forms.Cursors.Hand;
                btn.Click += delegate { if (onDisconnect != null) onDisconnect(); };
                Controls.Add(btn);

                System.Drawing.Rectangle wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                Location = new System.Drawing.Point(wa.Left + (wa.Width - Width) / 2, wa.Top + 6);
            }

            public void UpdateText(bool down, bool up)
            {
                string mode = (down && up) ? "远程听音 + 虚拟麦"
                    : (down ? "远程听音中" : "远程虚拟麦注入中");
                label.Text = "● SpanScreen " + mode;
            }
        }

        readonly object lk = new object();
        ActiveSession current;
        long nextSessionId;
        long currentSessionId;
        volatile bool sessionLocked;
        AudioActiveBanner banner;
        public bool HeadlessForTest;
        public long DebugLastHeadlessUpFrames { get; private set; }
        internal long DebugCurrentBannerSessionId { get { return Interlocked.Read(ref currentSessionId); } }
        internal bool DebugBannerVisible;

        public void SetSessionLocked(bool locked)
        {
            sessionLocked = locked;
            if (locked) StopAll();
        }

        /// <summary>N07-3: 按单调会话代次过滤顶置浮条更新，防止被顶替的旧会话异步收尾误关新会话浮条。</summary>
        void UpdateBanner(long sessionId, bool downActive, bool upActive)
        {
            if (sessionId != 0 && sessionId != Interlocked.Read(ref currentSessionId)) return;
            if (HeadlessForTest)
            {
                DebugBannerVisible = downActive || upActive;
                return;
            }
            UiDispatcher.Post(delegate
            {
                try
                {
                    if (sessionId != 0 && sessionId != Interlocked.Read(ref currentSessionId)) return;
                    if (!downActive && !upActive)
                    {
                        DebugBannerVisible = false;
                        if (banner != null)
                        {
                            try { banner.Close(); banner.Dispose(); } catch (Exception) { }
                            banner = null;
                        }
                        return;
                    }
                    DebugBannerVisible = true;
                    if (banner == null || banner.IsDisposed)
                    {
                        banner = new AudioActiveBanner(delegate { StopAll(); });
                        banner.Show();
                    }
                    banner.UpdateText(downActive, upActive);
                }
                catch (Exception) { }
            });
        }

        public void Handle(Stream stream)
        {
            // P2-52: 受控端锁屏期间拒绝一切新音频连接，防止重连绕过锁屏保护窃听
            if (sessionLocked)
            {
                Log.Audit("audio_blocked_session_locked");
                try { stream.Close(); } catch (Exception) { }
                return;
            }
            long sid = Interlocked.Increment(ref nextSessionId);
            ActiveSession session = new ActiveSession(stream, HeadlessForTest, delegate(bool d, bool u)
            {
                UpdateBanner(sid, d, u);
            });
            ActiveSession prev;
            lock (lk)
            {
                if (sessionLocked)
                {
                    try { stream.Close(); } catch (Exception) { }
                    return;
                }
                prev = current;
                current = session;
                Interlocked.Exchange(ref currentSessionId, sid);
            }
            if (prev != null)
            {
                try { prev.Stop("被新音频连接替代"); } catch (Exception) { }
            }
            try
            {
                session.Run();
            }
            finally
            {
                DebugLastHeadlessUpFrames = Interlocked.Read(ref session.HeadlessRxUpFrames);
                bool wasCurrent = false;
                lock (lk)
                {
                    if (ReferenceEquals(current, session))
                    {
                        current = null;
                        wasCurrent = true;
                    }
                }
                if (wasCurrent) UpdateBanner(sid, false, false);
                try { session.Dispose(); } catch (Exception) { }
            }
        }

        public void StopAll()
        {
            ActiveSession s;
            long invalidated;
            lock (lk)
            {
                s = current;
                current = null;
                invalidated = Interlocked.Increment(ref nextSessionId);
                Interlocked.Exchange(ref currentSessionId, invalidated);
            }
            if (s != null) { try { s.Stop("服务停止"); } catch (Exception) { } }
            // P1-10 / N07-3: 使用锁内生成的 invalidated 代次而非 0 号通配，
            // 若锁外慢速 s.Stop() 期间有新音频会话上位，旧 StopAll 绝不会误关新会话浮条！
            UpdateBanner(invalidated, false, false);
        }
    }
}
