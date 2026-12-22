using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NewLanVnc.Collab;
using NewLanVncViewer;

namespace NewLanVnc.AppShare
{
    /// <summary>
    /// 借用方（B 端）顶部极简控制条：
    /// 一键复制最新动态协同提示词、打开授权工作目录、暂停/恢复 AI 操控、查看宿主礼让状态与断开。
    /// </summary>
    internal sealed class AppShareBorrowerBarWindow : Window
    {
        readonly TextBlock statusText;
        readonly TextBlock activityBadge;
        readonly System.Windows.Controls.Button btnPause;
        bool paused;
        bool closingByCode;

        public event Action CopyPromptRequested;
        public event Action OpenWorkDirRequested;
        public event Action<bool> PauseToggled;
        public event Action DisconnectRequested;

        public AppShareBorrowerBarWindow(string hostName, string appSummary, string workDir)
        {
            Title = "SpanScreen 应用共享（使用中）";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
            FontSize = 12;

            Border pill = new Border();
            pill.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(236, 20, 25, 34));
            pill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(195, 59, 130, 246));
            pill.BorderThickness = new Thickness(1);
            pill.CornerRadius = new CornerRadius(18);
            pill.Padding = new Thickness(12, 6, 10, 6);
            pill.Cursor = System.Windows.Input.Cursors.SizeAll;

            StackPanel row = new StackPanel();
            row.Orientation = System.Windows.Controls.Orientation.Horizontal;
            row.VerticalAlignment = VerticalAlignment.Center;

            Border dot = new Border();
            dot.Width = 8; dot.Height = 8; dot.CornerRadius = new CornerRadius(4);
            dot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246));
            dot.Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(dot);

            statusText = new TextBlock();
            statusText.Text = string.Format("AI 共享 · {0}（{1}）",
                string.IsNullOrEmpty(hostName) ? "宿主" : hostName,
                string.IsNullOrEmpty(appSummary) ? "共享应用" : appSummary);
            statusText.ToolTip = "当前授权目录：" + (workDir ?? "");
            statusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(241, 245, 249));
            statusText.FontWeight = FontWeights.SemiBold;
            statusText.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(statusText);

            Border chip = new Border();
            chip.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(70, 59, 130, 246));
            chip.CornerRadius = new CornerRadius(10);
            chip.Padding = new Thickness(7, 2, 7, 2);
            chip.Margin = new Thickness(8, 0, 8, 0);
            activityBadge = new TextBlock();
            activityBadge.Text = "目录沙箱已保护";
            activityBadge.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(147, 197, 253));
            activityBadge.FontSize = 11.5;
            chip.Child = activityBadge;
            row.Children.Add(chip);

            System.Windows.Controls.Button btnPrompt = MakeBtn("复制协同提示词", System.Windows.Media.Color.FromRgb(37, 99, 235),
                "复制最新动态协同提示词（自动带上当前工作目录与权限），贴进 AI 对话即可让它操作本机");
            btnPrompt.Click += delegate
            {
                Action cb = CopyPromptRequested;
                if (cb != null) cb();
                SetNotice("已复制提示词，粘贴到 AI 对话即可");
            };
            row.Children.Add(btnPrompt);

            System.Windows.Controls.Button btnDir = MakeBtn("协作目录", System.Windows.Media.Color.FromRgb(51, 65, 85),
                "打开本机授权给 AI 的工作目录：" + (workDir ?? ""));
            btnDir.Margin = new Thickness(5, 0, 0, 0);
            btnDir.Click += delegate
            {
                Action cb = OpenWorkDirRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnDir);

            btnPause = MakeBtn("暂停 AI", System.Windows.Media.Color.FromRgb(217, 119, 6), "立即暂停 AI 对本机的所有读写与界面操控");
            btnPause.Margin = new Thickness(5, 0, 0, 0);
            btnPause.Click += delegate
            {
                paused = !paused;
                btnPause.Content = paused ? "恢复 AI" : "暂停 AI";
                SetNotice(paused ? "已暂停 AI 操作" : "已恢复 AI 操作");
                Action<bool> cb = PauseToggled;
                if (cb != null) cb(paused);
            };
            row.Children.Add(btnPause);

            System.Windows.Controls.Button btnStop = MakeBtn("断开", System.Windows.Media.Color.FromRgb(220, 38, 38),
                "立即结束应用共享并吊销所有本机权限");
            btnStop.Margin = new Thickness(6, 0, 0, 0);
            btnStop.Click += delegate
            {
                Action cb = DisconnectRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnStop);

            pill.Child = row;
            pill.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.OriginalSource is System.Windows.Controls.Button) return;
                try { DragMove(); } catch (Exception) { }
            };
            Content = pill;

            Loaded += delegate
            {
                try
                {
                    Rect wa = SystemParameters.WorkArea;
                    Left = wa.Left + Math.Max(12, (wa.Width - ActualWidth) / 2);
                    Top = wa.Top + 8;
                }
                catch (Exception) { }
            };
            Closing += delegate
            {
                if (!closingByCode)
                {
                    Action cb = DisconnectRequested;
                    if (cb != null) cb();
                }
            };
        }

        static System.Windows.Controls.Button MakeBtn(string text, System.Windows.Media.Color bg, string tip)
        {
            System.Windows.Controls.Button b = new System.Windows.Controls.Button();
            b.Content = text;
            b.Foreground = System.Windows.Media.Brushes.White;
            b.Background = new SolidColorBrush(bg);
            b.BorderThickness = new Thickness(0);
            b.Padding = new Thickness(8, 3, 8, 3);
            b.FontSize = 11.5;
            b.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
            b.Cursor = System.Windows.Input.Cursors.Hand;
            b.Focusable = false;
            b.ToolTip = tip;
            return b;
        }

        public void SetNotice(string text)
        {
            try
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    activityBadge.Text = text ?? "";
                });
            }
            catch (Exception) { }
        }

        public void ForceClose()
        {
            closingByCode = true;
            try { Close(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 借用方（B 端）应用共享客户端会话：
    /// 1) 渲染来自 A 的单应用悬浮代理窗（含本地中文 IME 与弹窗，无跨屏鼠标）；
    /// 2) 运行 B 端沙箱执行器（AppSharePeerExecutor），响应 A 端 MCP 发来的文件/界面/启动 RPC；
    /// 3) 提供「一键复制动态协同提示词」、双向剪贴板、急停暂停与断开即焚权限。
    /// </summary>
    internal sealed class AppShareClientSession : IDisposable
    {
        struct OutFrame { public byte Type; public byte[] Payload; }

        readonly Stream ctrlStream;
        readonly Stream vidStream;
        readonly string hostName;
        readonly string appSummary;
        readonly string hostExePath;
        readonly AppSharePermissions perms;
        readonly Dispatcher uiDispatcher;
        readonly bool headless;

        readonly object sendLock = new object();
        readonly object streamWriteLock = new object();
        readonly Queue<OutFrame> controlQueue = new Queue<OutFrame>();
        bool hasPendingDroppable;
        OutFrame pendingDroppable;
        readonly AutoResetEvent sendSignal = new AutoResetEvent(false);

        readonly CollabFrameStore frameStore = new CollabFrameStore();
        readonly AppSharePeerExecutor executor;
        CollabVideoReceiver videoReceiver;
        CollabProxyManager proxyManager;
        CollabClipboardSync clipSync;
        AppShareBorrowerBarWindow barWindow;

        Thread readThread;
        Thread writeThread;
        Thread heartbeatThread;
        volatile bool running;
        volatile bool stopping;
        int stopFlag;
        long lastRxTicks;

        public bool Active { get { return running && !stopping; } }
        public string HostName { get { return hostName; } }
        public string SharedAppSummary { get { return appSummary; } }
        public AppSharePermissions Permissions { get { return perms; } }
        public AppSharePeerExecutor Executor { get { return executor; } }
        public event Action<string> Closed;

        public AppShareClientSession(
            Stream controlStream,
            Stream videoStream,
            string remoteHostName,
            string sharedSummary,
            AppSharePermissions permissions,
            Dispatcher wpfDispatcher,
            bool isHeadlessTest,
            string remoteHostExePath = "")
        {
            ctrlStream = controlStream;
            vidStream = videoStream;
            hostName = string.IsNullOrEmpty(remoteHostName) ? "宿主电脑" : remoteHostName;
            appSummary = string.IsNullOrEmpty(sharedSummary) ? "共享应用" : sharedSummary;
            hostExePath = remoteHostExePath ?? "";
            perms = permissions ?? new AppSharePermissions();
            uiDispatcher = wpfDispatcher;
            headless = isHeadlessTest;

            executor = new AppSharePeerExecutor(perms, delegate(string msg)
            {
                if (barWindow != null) barWindow.SetNotice(msg);
            });
        }

        public void Start()
        {
            if (running) return;
            running = true;
            lastRxTicks = DateTime.UtcNow.Ticks;

            // 确保授权工作目录存在（方便用户和 AI 直接使用）。
            if (perms.AllowFs && !string.IsNullOrEmpty(perms.WorkDir))
            {
                try { Directory.CreateDirectory(perms.WorkDir); } catch (Exception) { }
            }

            if (!headless && uiDispatcher != null)
            {
                uiDispatcher.Invoke((Action)delegate
                {
                    proxyManager = new CollabProxyManager(
                        uiDispatcher,
                        frameStore,
                        hostName + "·AI共享",
                        delegate(ulong hw, int sx, int sy, byte act, int btn)
                        {
                            EnqueueSend(AppShareProtocol.MsgProxyMouse,
                                CollabCodec.EncodeProxyMouse(hw, sx, sy, act, btn), act == CollabProtocol.MouseMove);
                        },
                        delegate(ulong hw, ushort vk, ushort scan, bool down, bool ext)
                        {
                            EnqueueSend(AppShareProtocol.MsgProxyKey,
                                CollabCodec.EncodeProxyKey(hw, vk, scan, down, ext), false);
                        },
                        delegate(ulong hw, string txt)
                        {
                            EnqueueSend(AppShareProtocol.MsgProxyText,
                                CollabCodec.EncodeProxyText(hw, txt), false);
                        },
                        delegate(ulong hw, bool active)
                        {
                            EnqueueSend(AppShareProtocol.MsgProxyActivate,
                                CollabCodec.EncodeProxyActivate(hw, active), false);
                        },
                        delegate(ulong hw, byte act, int x, int y, int w, int h)
                        {
                            if (act == CollabProtocol.ProxyActionClose) { Stop("用户关闭共享窗口"); return; }
                            EnqueueSend(AppShareProtocol.MsgProxyAction,
                                CollabCodec.EncodeProxyAction(hw, act, x, y, w, h), false);
                        },
                        delegate { Stop("结束应用共享"); },
                        delegate { return Screen.PrimaryScreen.Bounds; },
                        delegate { return CollabEdge.Left; });

                    barWindow = new AppShareBorrowerBarWindow(hostName, appSummary, perms.WorkDir);
                    barWindow.CopyPromptRequested += CopyDynamicPrompt;
                    barWindow.OpenWorkDirRequested += delegate
                    {
                        if (!string.IsNullOrEmpty(perms.WorkDir))
                        {
                            try { Directory.CreateDirectory(perms.WorkDir); ShellLauncher.OpenFolder(perms.WorkDir); }
                            catch (Exception) { }
                        }
                    };
                    barWindow.PauseToggled += delegate(bool p)
                    {
                        perms.LocalPaused = p;
                        // P3-01(d): 暂停时立刻中断全部在途确认弹窗；恢复后重新允许确认
                        if (perms.Paused) executor.CancelPendingConfirms();
                        else executor.ResetConfirmCancel();
                        EnqueueSend(AppShareProtocol.MsgAiPause, new byte[] { (byte)(p ? 1 : 0) }, false);
                    };
                    barWindow.DisconnectRequested += delegate { Stop("用户断开应用共享"); };
                    barWindow.Show();
                });

                if (vidStream != null)
                {
                    videoReceiver = new CollabVideoReceiver(vidStream, frameStore,
                        Screen.PrimaryScreen.Bounds.Width, Screen.PrimaryScreen.Bounds.Height, "应用共享");
                    videoReceiver.Start();
                }

                clipSync = new CollabClipboardSync(delegate(byte t, byte[] p) { EnqueueSend(t, p, false); });
                clipSync.Start();
            }

            writeThread = new Thread(WriteLoop);
            writeThread.IsBackground = true;
            writeThread.Name = "AppShareClientWrite";
            writeThread.Start();

            readThread = new Thread(ReadLoop);
            readThread.IsBackground = true;
            readThread.Name = "AppShareClientRead";
            readThread.Start();

            heartbeatThread = new Thread(HeartbeatLoop);
            heartbeatThread.IsBackground = true;
            heartbeatThread.Name = "AppShareClientHeartbeat";
            heartbeatThread.Start();
        }

        public void CopyDynamicPrompt()
        {
            string prompt = AppSharePromptBuilder.BuildSessionPrompt(Environment.MachineName, perms, hostExePath);
            try { System.Windows.Clipboard.SetText(prompt); } catch (Exception) { }
        }

        void EnqueueSend(byte type, byte[] payload, bool droppable)
        {
            if (!running || stopping) return;
            OutFrame f; f.Type = type; f.Payload = payload ?? new byte[0];
            bool overflow = false;
            lock (sendLock)
            {
                if (droppable)
                {
                    pendingDroppable = f;
                    hasPendingDroppable = true;
                }
                else
                {
                    if (controlQueue.Count >= 4096) overflow = true;
                    else controlQueue.Enqueue(f);
                }
            }
            if (overflow)
            {
                Stop("控制通道发送拥塞");
                return;
            }
            try { sendSignal.Set(); } catch (Exception) { }
        }

        void WriteLoop()
        {
            try
            {
                while (running && !stopping)
                {
                    OutFrame item;
                    bool has = false;
                    lock (sendLock)
                    {
                        if (controlQueue.Count > 0) { item = controlQueue.Dequeue(); has = true; }
                        else if (hasPendingDroppable) { item = pendingDroppable; hasPendingDroppable = false; has = true; }
                        else item = new OutFrame();
                    }
                    if (!has) { sendSignal.WaitOne(80); continue; }
                    CollabProtocol.WriteFrame(ctrlStream, item.Type, item.Payload, streamWriteLock);
                }
            }
            catch (Exception)
            {
                if (running && !stopping) Stop("控制通道发送中断");
            }
        }

        void HeartbeatLoop()
        {
            while (running && !stopping)
            {
                Thread.Sleep(3000);
                if (!running || stopping) break;
                EnqueueSend(AppShareProtocol.MsgPing, new byte[0], true);
                if (!headless)
                {
                    long silenceMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastRxTicks)) / TimeSpan.TicksPerMillisecond;
                    if (silenceMs > 15000)
                    {
                        Stop("宿主心跳超时已断开");
                        return;
                    }
                }
            }
        }

        void ReadLoop()
        {
            try
            {
                while (running && !stopping)
                {
                    byte type;
                    byte[] payload;
                    if (!CollabProtocol.ReadFrame(ctrlStream, out type, out payload)) break;
                    Interlocked.Exchange(ref lastRxTicks, DateTime.UtcNow.Ticks);
                    HandleMessage(type, payload);
                }
            }
            catch (Exception) { }
            if (running && !stopping) Stop("宿主已结束应用共享");
        }

        void HandleMessage(byte type, byte[] payload)
        {
            switch (type)
            {
                case AppShareProtocol.MsgPing:
                    EnqueueSend(AppShareProtocol.MsgPong, null, true);
                    break;
                case AppShareProtocol.MsgPong:
                    break;
                case AppShareProtocol.MsgBye:
                    Stop("宿主已收回应用");
                    break;
                case AppShareProtocol.MsgStageLayout:
                    if (proxyManager != null) proxyManager.ApplyLayout(StageLayoutMsg.Decode(payload));
                    break;
                case AppShareProtocol.MsgWindowIcon:
                    if (proxyManager != null)
                    {
                        ulong hw; byte[] png;
                        CollabCodec.DecodeWindowIcon(payload, out hw, out png);
                        proxyManager.ApplyIcon(hw, png);
                    }
                    break;
                case AppShareProtocol.MsgYieldState:
                    if (barWindow != null)
                    {
                        bool yielding; int rem;
                        AppShareCodec.DecodeYieldState(payload, out yielding, out rem);
                        barWindow.SetNotice(yielding ? "宿主正在操作本机，暂停点击（停手 3 秒恢复）" : "目录沙箱已保护");
                    }
                    break;
                case AppShareProtocol.MsgAiPause:
                    if (payload != null && payload.Length >= 1)
                    {
                        // CA-03: 仅更新对端暂停态，绝不可覆盖 B 端本地急停开关 LocalPaused
                        perms.RemotePaused = payload[0] != 0;
                        if (perms.Paused) executor.CancelPendingConfirms();
                        else executor.ResetConfirmCancel();
                        if (barWindow != null)
                        {
                            string notice = perms.LocalPaused
                                ? "已暂停 AI 操作（本机锁定）"
                                : (perms.RemotePaused ? "宿主已暂停 AI 操控" : "已恢复 AI 操控");
                            barWindow.SetNotice(notice);
                        }
                    }
                    break;
                case AppShareProtocol.MsgRpcReq:
                    {
                        uint reqId; string tool; string args;
                        AppShareCodec.DecodeRpcReq(payload, out reqId, out tool, out args);
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            bool ok;
                            string resJson;
                            executor.Execute(tool, args, out ok, out resJson);
                            EnqueueSend(AppShareProtocol.MsgRpcResp, AppShareCodec.EncodeRpcResp(reqId, ok, resJson), false);
                        });
                    }
                    break;
                case AppShareProtocol.MsgClipText:
                    if (clipSync != null && payload != null) clipSync.ApplyRemoteText(payload);
                    break;
                case AppShareProtocol.MsgClipPng:
                    if (clipSync != null && payload != null) clipSync.ApplyRemotePng(payload);
                    break;
            }
        }

        public void Stop(string reason)
        {
            if (Interlocked.Exchange(ref stopFlag, 1) != 0) return;
            stopping = true;
            running = false;
            perms.LocalPaused = true; // 立刻吊销执行权限
            try { executor.CancelPendingConfirms(); } catch (Exception) { }
            Log.Info("appshare client stop: " + (reason ?? ""));

            CollabVideoReceiver vr = videoReceiver;
            videoReceiver = null;
            try { if (vr != null) vr.BeginStop(); } catch (Exception) { }

            // CA-11: 不阻塞 UI 线程争抢无写超时的 streamWriteLock
            if (ctrlStream != null && Monitor.TryEnter(streamWriteLock, 120))
            {
                try
                {
                    if (ctrlStream.CanTimeout) ctrlStream.WriteTimeout = 300;
                    CollabProtocol.WriteFrame(ctrlStream, AppShareProtocol.MsgBye, new byte[0], null);
                }
                catch (Exception) { }
                finally { Monitor.Exit(streamWriteLock); }
            }
            try { if (ctrlStream != null) ctrlStream.Close(); } catch (Exception) { }
            try { if (vidStream != null) vidStream.Close(); } catch (Exception) { }

            try { sendSignal.Set(); } catch (Exception) { }
            try { if (clipSync != null) clipSync.Dispose(); } catch (Exception) { }
            clipSync = null;
            try { if (vr != null) vr.Dispose(); } catch (Exception) { }
            try { if (proxyManager != null) proxyManager.Dispose(); } catch (Exception) { }
            proxyManager = null;

            AppShareBorrowerBarWindow bar = barWindow;
            barWindow = null;
            if (bar != null && uiDispatcher != null)
            {
                try
                {
                    if (uiDispatcher.CheckAccess()) bar.ForceClose();
                    else uiDispatcher.BeginInvoke((Action)delegate { bar.ForceClose(); });
                }
                catch (Exception) { }
            }

            Action<string> cb = Closed;
            Closed = null;
            if (cb != null) { try { cb(reason ?? "已断开"); } catch (Exception) { } }
        }

        public void Dispose()
        {
            Stop("已关闭");
            try { sendSignal.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>借用方（B 端）TLS 连接器：TOFU 核对 + 密码挑战 + 权限声明 + 视频流配对。</summary>
    internal static class AppShareConnector
    {
        [DllImport("user32.dll")]
        static extern uint GetDpiForSystem();

        public static AppShareClientSession Connect(
            string host,
            int port,
            string password,
            AppSharePermissions perms,
            Window owner)
        {
            TlsConnection ctrl = null;
            TlsConnection vid = null;
            bool ok = false;
            try
            {
                ctrl = ConnectCtrlWithTofu(host, port, owner);
                Authenticate(ctrl.Stream, password);
                // CA-04 + VR-05: 首次连接（TOFU）在密码认证通过后立即落盘钉扎证书，
                // 避免后续视频通道（requirePinned=true）100% 握手失败黑屏！
                if (ctrl.FirstUse && !string.IsNullOrEmpty(ctrl.Fingerprint))
                    CertPinStore.Trust(host, port, ctrl.Fingerprint);

                string sid = CollabProtocol.NewSessionId();
                Rectangle b = Screen.PrimaryScreen.Bounds;

                AppShareHello hello = new AppShareHello();
                hello.SessionId = sid;
                hello.BorrowerName = Environment.MachineName;
                hello.ScreenW = b.Width;
                hello.ScreenH = b.Height;
                hello.DpiPct = ReadDpiPct();
                hello.WorkDir = perms != null ? (perms.WorkDir ?? "") : "";
                hello.AllowFs = perms == null || perms.AllowFs;
                hello.AllowGui = perms == null || perms.AllowGui;
                hello.AllowExec = perms != null && perms.AllowExec;
                hello.ConfirmHighRisk = perms == null || perms.ConfirmHighRisk;

                ctrl.Stream.ReadTimeout = 50000;
                ctrl.Stream.WriteTimeout = 15000;
                CollabProtocol.WriteFrame(ctrl.Stream, AppShareProtocol.MsgHello, hello.Encode(), null);

                byte respType;
                byte[] respPayload;
                if (!CollabProtocol.ReadFrame(ctrl.Stream, out respType, out respPayload) ||
                    respType != AppShareProtocol.MsgHelloAck)
                    throw new Exception("应用共享握手无响应（请确认对方已升级至支持应用共享的版本）");

                AppShareHelloAck ack = AppShareHelloAck.Decode(respPayload);
                if (!ack.Allow)
                    throw new Exception(string.IsNullOrEmpty(ack.Reason) ? "对方拒绝了应用共享请求" : ack.Reason);

                if (ack.HasVideo)
                {
                    try
                    {
                        vid = TlsConnection.ConnectAppShareVid(host, port);
                        Authenticate(vid.Stream, password);
                        byte[] sidBytes = Encoding.ASCII.GetBytes(sid);
                        vid.Stream.Write(sidBytes, 0, sidBytes.Length);
                        vid.Stream.Flush();
                        // 必须恢复无限超时，否则画面静止超过 10 秒会触发 WSAETIMEDOUT 导致共享应用永久卡死冻帧！
                        vid.Stream.ReadTimeout = Timeout.Infinite;
                        vid.Stream.WriteTimeout = Timeout.Infinite;
                    }
                    catch (Exception ex)
                    {
                        NewLanVnc.Log.Info("appshare vid connect failed: " + ex.Message);
                        if (vid != null) { vid.Dispose(); vid = null; }
                    }
                }

                ctrl.Stream.ReadTimeout = Timeout.Infinite;
                ctrl.Stream.WriteTimeout = Timeout.Infinite;

                Dispatcher disp = owner != null ? owner.Dispatcher : null;
                AppShareClientSession session = new AppShareClientSession(
                    ctrl.Stream,
                    vid != null ? vid.Stream : null,
                    ack.HostName,
                    ack.SharedAppSummary,
                    perms,
                    disp,
                    false,
                    ack.HostExePath);
                session.Start();
                ok = true;
                return session;
            }
            finally
            {
                if (!ok)
                {
                    if (vid != null) { try { vid.Dispose(); } catch (Exception) { } }
                    if (ctrl != null) { try { ctrl.Dispose(); } catch (Exception) { } }
                }
            }
        }

        static TlsConnection ConnectCtrlWithTofu(string host, int port, Window owner)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                TlsConnection c = null;
                try
                {
                    c = TlsConnection.ConnectAppShareCtrl(host, port);
                    // P1-02: 首次直连应用共享同样先核对证书指纹（邀请指纹匹配 0 弹窗，不匹配报 MITM，无邀请指纹弹窗核对）
                    if (c.FirstUse)
                    {
                        bool hadExpected;
                        string expectedFp;
                        if (!CertPinStore.CheckExpectedFingerprint(host, port, c.Fingerprint, out hadExpected, out expectedFp))
                        {
                            if (hadExpected)
                            {
                                string actualFp = c.Fingerprint;
                                try { c.Dispose(); } catch (Exception) { }
                                throw new CertMismatchException(host, port, expectedFp, actualFp);
                            }
                            bool approved = false;
                            if (owner != null)
                            {
                                string fpCopy = c.Fingerprint;
                                approved = (bool)owner.Dispatcher.Invoke((Func<bool>)delegate
                                {
                                    return CertTrustDialog.AskFirstUse(owner, host + ":" + port, fpCopy);
                                });
                            }
                            if (!approved)
                            {
                                try { c.Dispose(); } catch (Exception) { }
                                throw new CertNotTrustedException("已取消：未信任该对端证书");
                            }
                        }
                    }
                    return c;
                }
                catch (CertMismatchException ex)
                {
                    if (c != null) { try { c.Dispose(); } catch (Exception) { } }
                    if (owner == null) throw;
                    bool trust = (bool)owner.Dispatcher.Invoke((Func<bool>)delegate
                    {
                        return CertTrustDialog.Ask(owner, ex);
                    });
                    if (!trust) throw;
                    CertPinStore.Trust(ex.Host, ex.Port, ex.NewFingerprint);
                }
            }
            throw new Exception("已信任新证书，但应用共享连接仍未成功，请重试。");
        }

        static void Authenticate(Stream s, string password)
        {
            s.ReadTimeout = 10000;
            s.WriteTimeout = 10000;
            byte[] challenge = new byte[16];
            if (CollabProtocol.ReadExact(s, challenge, 0, 16) < 16)
                throw new Exception("应用共享认证握手中断");
            byte[] response = VncAuth.Response(password ?? "", challenge);
            s.Write(response, 0, response.Length);
            s.Flush();
            if (s.ReadByte() != 0) throw new Exception("应用共享密码认证失败");
        }

        static int ReadDpiPct()
        {
            try { return (int)Math.Round(GetDpiForSystem() * 100.0 / 96.0); }
            catch (Exception) { return 100; }
        }
    }
}
