using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NewLanVnc.Collab;

namespace NewLanVnc.AppShare
{
    /// <summary>
    /// 宿主（A 端）物理键鼠观察器（只观察、绝不拦截 A 本机操作）：
    /// - 一旦 A 物理移动鼠标或敲击键盘，立即进入 3 秒礼让窗口（IsYielding = true），暂停向 A 注入 B 的鼠标键盘，杜绝双方抢光标；
    /// - 监听全局紧急收回热键 Ctrl+Alt+Shift+F12。
    /// </summary>
    internal sealed class HostActivityGuard : IDisposable
    {
        const int WH_KEYBOARD_LL = 13;
        const int WH_MOUSE_LL = 14;
        const int WM_QUIT = 0x0012;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const uint LLMHF_INJECTED = 0x00000001;
        const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
        const uint LLKHF_INJECTED = 0x00000010;
        const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;
        const int YieldWindowMs = 3000;

        delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string lpModuleName);
        [DllImport("user32.dll")] static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG lpMsg);
        [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

        long lastPhysicalTicks;
        Thread hookThread;
        uint hookThreadId;
        IntPtr mouseHook;
        IntPtr kbdHook;
        HookProc mouseProc;
        HookProc kbdProc;
        volatile bool running;

        public event Action EmergencyStopRequested;

        public bool IsYielding
        {
            get
            {
                long last = Interlocked.Read(ref lastPhysicalTicks);
                if (last == 0) return false;
                long elapsedMs = (DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond;
                return elapsedMs >= 0 && elapsedMs < YieldWindowMs;
            }
        }

        public int RemainingYieldMs
        {
            get
            {
                long last = Interlocked.Read(ref lastPhysicalTicks);
                if (last == 0) return 0;
                long elapsedMs = (DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond;
                int rem = YieldWindowMs - (int)elapsedMs;
                return rem > 0 ? rem : 0;
            }
        }

        /// <summary>纯逻辑触发入口（也供单机自检验证礼让超时逻辑）。</summary>
        public void RecordPhysicalActivity(long utcTicks)
        {
            Interlocked.Exchange(ref lastPhysicalTicks, utcTicks);
        }

        public void Start()
        {
            if (running) return;
            running = true;
            hookThread = new Thread(RunLoop);
            hookThread.IsBackground = true;
            hookThread.Name = "AppShareHostGuard";
            hookThread.Start();
        }

        void RunLoop()
        {
            hookThreadId = GetCurrentThreadId();
            mouseProc = OnMouse;
            kbdProc = OnKeyboard;
            IntPtr mod = GetModuleHandleW(null);
            mouseHook = SetWindowsHookExW(WH_MOUSE_LL, mouseProc, mod, 0);
            kbdHook = SetWindowsHookExW(WH_KEYBOARD_LL, kbdProc, mod, 0);
            try
            {
                MSG msg;
                while (running && GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch (Exception) { }
            finally
            {
                if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
                if (kbdHook != IntPtr.Zero) { UnhookWindowsHookEx(kbdHook); kbdHook = IntPtr.Zero; }
            }
        }

        IntPtr OnMouse(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && running)
            {
                try
                {
                    MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    if ((info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0)
                        RecordPhysicalActivity(DateTime.UtcNow.Ticks);
                }
                catch (Exception) { }
            }
            return CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }

        IntPtr OnKeyboard(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && running)
            {
                try
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    if ((info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) == 0)
                    {
                        int m = wParam.ToInt32();
                        if ((m == WM_KEYDOWN || m == WM_SYSKEYDOWN) && info.vkCode == 0x7B &&
                            (GetAsyncKeyState(0x11) & 0x8000) != 0 &&
                            (GetAsyncKeyState(0x12) & 0x8000) != 0 &&
                            (GetAsyncKeyState(0x10) & 0x8000) != 0)
                        {
                            Action cb = EmergencyStopRequested;
                            if (cb != null) ThreadPool.QueueUserWorkItem(delegate { cb(); });
                        }
                        else
                        {
                            RecordPhysicalActivity(DateTime.UtcNow.Ticks);
                        }
                    }
                }
                catch (Exception) { }
            }
            return CallNextHookEx(kbdHook, nCode, wParam, lParam);
        }

        public void Stop()
        {
            running = false;
            uint tid = hookThreadId;
            if (tid != 0) { try { PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { } }
            Thread t = hookThread;
            if (t != null && t.IsAlive) { try { t.Join(800); } catch (Exception) { } }
            hookThread = null;
            hookThreadId = 0;
        }

        public void Dispose() { Stop(); }
    }

    /// <summary>
    /// 宿主（A 端）顶部极简提示条：明确显示正在出借哪个应用给谁，一键暂停 AI 或收回应用。
    /// </summary>
    internal sealed class AppShareHostBarWindow : Window
    {
        readonly TextBlock statusText;
        readonly Button btnPause;
        bool paused;
        bool closingByCode;

        public event Action<bool> PauseToggled;
        public event Action StopRequested;

        public AppShareHostBarWindow(string appSummary, string borrowerName)
        {
            Title = "SpanScreen 应用共享（出借中）";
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
            pill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(195, 16, 185, 129));
            pill.BorderThickness = new Thickness(1);
            pill.CornerRadius = new CornerRadius(18);
            pill.Padding = new Thickness(12, 6, 10, 6);
            pill.Cursor = Cursors.SizeAll;

            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.VerticalAlignment = VerticalAlignment.Center;

            Border dot = new Border();
            dot.Width = 8; dot.Height = 8; dot.CornerRadius = new CornerRadius(4);
            dot.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
            dot.Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(dot);

            statusText = new TextBlock();
            statusText.Text = string.Format("正在共享「{0}」给 {1}（你动鼠标自动礼让）",
                string.IsNullOrEmpty(appSummary) ? "所选应用" : appSummary,
                string.IsNullOrEmpty(borrowerName) ? "同事" : borrowerName);
            statusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(241, 245, 249));
            statusText.FontWeight = FontWeights.SemiBold;
            statusText.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(statusText);

            btnPause = MakeBtn("暂停 AI", System.Windows.Media.Color.FromRgb(217, 119, 6));
            btnPause.Margin = new Thickness(10, 0, 0, 0);
            btnPause.Click += delegate
            {
                paused = !paused;
                btnPause.Content = paused ? "恢复 AI" : "暂停 AI";
                Action<bool> cb = PauseToggled;
                if (cb != null) cb(paused);
            };
            row.Children.Add(btnPause);

            Button btnStop = MakeBtn("收回并断开", System.Windows.Media.Color.FromRgb(220, 38, 38));
            btnStop.Margin = new Thickness(6, 0, 0, 0);
            btnStop.Click += delegate
            {
                Action cb = StopRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnStop);

            pill.Child = row;
            pill.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.OriginalSource is Button) return;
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
                    Action cb = StopRequested;
                    if (cb != null) cb();
                }
            };
        }

        static Button MakeBtn(string text, System.Windows.Media.Color bg)
        {
            Button b = new Button();
            b.Content = text;
            b.Foreground = System.Windows.Media.Brushes.White;
            b.Background = new SolidColorBrush(bg);
            b.BorderThickness = new Thickness(0);
            b.Padding = new Thickness(8, 3, 8, 3);
            b.FontSize = 11.5;
            b.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
            b.Cursor = Cursors.Hand;
            b.Focusable = false;
            return b;
        }

        public void ForceClose()
        {
            closingByCode = true;
            try { Close(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 宿主（A 端）单进程应用共享会话：
    /// 1) 仅将白名单进程窗口迁入 A 的后台 VDD 舞台并编码推流给 B（绝不泄露 A 桌面或其他进程）；
    /// 2) 实现 IAppShareMcpBackend：A 本机 AI 调用 MCP 工具时，经加密通道转发给 B 端沙箱执行器并返回结果；
    /// 3) 监听 A 本机物理鼠标键盘，A 操作时自动礼让暂停 B 点击注入；
    /// 4) 结束时自动将共享窗口归回 A 主屏、关闭舞台、清空 MCP 工具暴露。
    /// </summary>
    internal sealed class AppShareHostSession : IAppShareMcpBackend, IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string cls, string window);

        [DllImport("user32.dll")]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        static extern int GetWindowLongW(IntPtr hwnd, int nIndex);

        [DllImport("user32.dll")]
        static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        const uint GA_ROOT = 2;
        const int GWL_EXSTYLE = -20;
        const uint WS_EX_TRANSPARENT = 0x00000020;
        const uint WM_CLOSE = 0x0010;

        sealed class PendingRpc
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public bool Ok;
            public string ResultJson = "{}";
        }

        struct OutFrame { public byte Type; public byte[] Payload; }

        readonly Stream ctrlStream;
        readonly Stream vidStream;
        readonly AppShareHello hello;
        readonly AppSharePermissions perms;
        readonly List<ulong> targetHwnds;
        readonly HashSet<uint> allowedPids = new HashSet<uint>();
        readonly string appSummary;
        readonly bool headless;

        readonly object sendLock = new object();
        readonly object streamWriteLock = new object();
        readonly Queue<OutFrame> controlQueue = new Queue<OutFrame>();
        bool hasPendingDroppable;
        OutFrame pendingDroppable;
        readonly AutoResetEvent sendSignal = new AutoResetEvent(false);
        readonly AutoResetEvent layoutSignal = new AutoResetEvent(false);

        readonly object rpcLock = new object();
        readonly Dictionary<uint, PendingRpc> pendingRpcs = new Dictionary<uint, PendingRpc>();
        int nextRpcId;

        readonly CollabStage stage;
        readonly bool stagePreStarted;
        readonly CollabInputInjector injector = new CollabInputInjector();
        readonly HostActivityGuard activityGuard = new HostActivityGuard();

        CollabVideoSender videoSender;
        CollabClipboardSync clipSync;
        AppShareHostBarWindow barWindow;
        Dispatcher ownDispatcher;
        Thread ownUiThread;

        Thread readThread;
        Thread writeThread;
        Thread layoutThread;
        Thread yieldThread;
        Thread heartbeatThread;
        volatile bool running;
        volatile bool stopping;
        int stopFlag;
        long lastRxTicks;
        bool lastYieldSent;
        byte[] lastLayoutBytes;
        readonly HashSet<ushort> remoteHeldModifiers = new HashSet<ushort>();

        public bool IsSharing { get { return running && !stopping; } }
        public string BorrowerName { get { return hello.BorrowerName; } }
        public AppSharePermissions Permissions { get { return perms; } }
        public event Action<string> Closed;

        public AppShareHostSession(
            Stream controlStream,
            Stream videoStream,
            AppShareHello borrowerHello,
            List<ulong> sharedHwnds,
            HashSet<uint> sharedPids,
            string summary,
            bool isHeadlessTest,
            CollabStage preStartedStage = null)
        {
            ctrlStream = controlStream;
            vidStream = videoStream;
            hello = borrowerHello;
            targetHwnds = sharedHwnds ?? new List<ulong>();
            if (sharedPids != null)
            {
                foreach (uint p in sharedPids) allowedPids.Add(p);
            }
            appSummary = summary ?? "共享应用";
            headless = isHeadlessTest;
            stage = preStartedStage ?? new CollabStage();
            stagePreStarted = preStartedStage != null && preStartedStage.Active;

            perms = new AppSharePermissions();
            perms.WorkDir = borrowerHello.WorkDir ?? "";
            perms.AllowFs = borrowerHello.AllowFs;
            perms.AllowGui = borrowerHello.AllowGui;
            perms.AllowExec = borrowerHello.AllowExec;
            perms.ConfirmHighRisk = borrowerHello.ConfirmHighRisk;
        }

        public void Start()
        {
            if (running) return;
            running = true;
            lastRxTicks = DateTime.UtcNow.Ticks;

            if (!headless)
            {
                string err = "";
                bool stageOk = stagePreStarted || stage.Start(hello.ScreenW, hello.ScreenH, hello.DpiPct, true, out err, "应用共享");
                if (stageOk)
                {
                    for (int i = 0; i < targetHwnds.Count; i++)
                    {
                        IntPtr hw = new IntPtr(unchecked((long)targetHwnds[i]));
                        uint pid;
                        GetWindowThreadProcessId(hw, out pid);
                        if (pid != 0) allowedPids.Add(pid);
                        Rectangle placed;
                        stage.MoveWindowToStage(hw, 60 + i * 32, 50 + i * 28, out placed);
                    }
                    if (vidStream != null)
                    {
                        videoSender = new CollabVideoSender(vidStream, stage.StageBounds, "应用共享");
                        videoSender.Start();
                    }
                }
                else
                {
                    Log.Info("appshare host stage unavailable: " + err);
                }

                StartHostBarUi();
                activityGuard.EmergencyStopRequested += delegate { Stop("宿主按急停热键收回应用"); };
                activityGuard.Start();

                clipSync = new CollabClipboardSync(delegate(byte t, byte[] p) { EnqueueSend(t, p, false); });
                clipSync.Start();
            }

            writeThread = new Thread(WriteLoop);
            writeThread.IsBackground = true;
            writeThread.Name = "AppShareHostWrite";
            writeThread.Start();

            readThread = new Thread(ReadLoop);
            readThread.IsBackground = true;
            readThread.Name = "AppShareHostRead";
            readThread.Start();

            heartbeatThread = new Thread(HeartbeatLoop);
            heartbeatThread.IsBackground = true;
            heartbeatThread.Name = "AppShareHostHeartbeat";
            heartbeatThread.Start();

            if (!headless && stage.Active)
            {
                layoutThread = new Thread(LayoutLoop);
                layoutThread.IsBackground = true;
                layoutThread.Name = "AppShareHostLayout";
                layoutThread.Start();

                yieldThread = new Thread(YieldWatchLoop);
                yieldThread.IsBackground = true;
                yieldThread.Name = "AppShareHostYield";
                yieldThread.Start();
            }
        }

        void StartHostBarUi()
        {
            ManualResetEvent ready = new ManualResetEvent(false);
            ownUiThread = new Thread(delegate()
            {
                ownDispatcher = Dispatcher.CurrentDispatcher;
                barWindow = new AppShareHostBarWindow(appSummary, hello.BorrowerName);
                barWindow.PauseToggled += delegate(bool p)
                {
                    perms.LocalPaused = p;
                    EnqueueSend(AppShareProtocol.MsgAiPause, new byte[] { (byte)(p ? 1 : 0) }, false);
                };
                barWindow.StopRequested += delegate { Stop("宿主主动收回应用"); };
                barWindow.Show();
                ready.Set();
                try { Dispatcher.Run(); } catch (Exception) { }
            });
            ownUiThread.SetApartmentState(ApartmentState.STA);
            ownUiThread.IsBackground = true;
            ownUiThread.Name = "AppShareHostBar";
            ownUiThread.Start();
            ready.WaitOne(3000);
        }

        public void InvokeRemoteTool(string toolName, string argsJson, int timeoutMs, out bool ok, out string resultJson)
        {
            ok = false;
            resultJson = "{\"error\":\"共享会话未连接\"}";
            if (!IsSharing) return;
            if (perms.Paused)
            {
                resultJson = "{\"error\":\"当前已暂停 AI 对端操控\"}";
                return;
            }

            uint id = (uint)Interlocked.Increment(ref nextRpcId);
            PendingRpc pr = new PendingRpc();
            lock (rpcLock) pendingRpcs[id] = pr;
            try
            {
                EnqueueSend(AppShareProtocol.MsgRpcReq, AppShareCodec.EncodeRpcReq(id, toolName, argsJson), false);
                // P2-39: 默认超时 58s，大于 B 端 45s 弹窗 + 3s 缓冲 + 网络/执行余量，避免边缘确认产生重复副作用
                if (!pr.Done.WaitOne(timeoutMs > 0 ? timeoutMs : 58000))
                {
                    resultJson = "{\"error\":\"等待借用方（B 端）执行超时\"}";
                    return;
                }
                ok = pr.Ok;
                resultJson = pr.ResultJson;
            }
            finally
            {
                lock (rpcLock) pendingRpcs.Remove(id);
                try { pr.Done.Dispose(); } catch (Exception) { }
            }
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
                    // CA-16: 关键控制/RPC 队列永不因高频包挤丢；仅极端拥塞超限才判死链
                    if (controlQueue.Count >= 4096) overflow = true;
                    else controlQueue.Enqueue(f);
                }
            }
            if (overflow)
            {
                Stop("控制通道发送拥塞超时");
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
                if (running && !stopping) Stop("控制通道写入中断");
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
                        Stop("借用方心跳超时，已自动收回应用");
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
            if (running && !stopping) Stop("借用方已断开连接");
        }

        void LayoutLoop()
        {
            while (running && !stopping)
            {
                try
                {
                    List<ulong> icons;
                    StageLayoutMsg raw = stage.CaptureStageLayout(out icons);
                    // 严格白名单过滤：只发送属于被勾选共享进程（allowedPids）的窗口与同进程弹窗！
                    StageLayoutMsg filtered = new StageLayoutMsg();
                    filtered.StageW = raw.StageW;
                    filtered.StageH = raw.StageH;
                    for (int i = 0; i < raw.Windows.Count; i++)
                    {
                        StageWindowInfo w = raw.Windows[i];
                        IntPtr wh = new IntPtr(unchecked((long)w.Hwnd));
                        if (IsHostCommonFileDialog(wh))
                        {
                            // 若被共享应用弹出了宿主通用文件框，自动关闭以避免隐形模态框把应用永久锁死
                            uint dpid;
                            GetWindowThreadProcessId(wh, out dpid);
                            if (dpid != 0 && allowedPids.Contains(dpid))
                            {
                                try { PostMessageW(wh, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }
                            }
                            continue;
                        }
                        if (IsWhitelistedHwnd(w.Hwnd)) filtered.Windows.Add(w);
                    }
                    byte[] encoded = filtered.Encode();
                    if (!BytesEqual(encoded, lastLayoutBytes))
                    {
                        lastLayoutBytes = encoded;
                        EnqueueSend(AppShareProtocol.MsgStageLayout, encoded, false);
                    }
                    for (int i = 0; i < icons.Count; i++)
                    {
                        ulong hw = icons[i];
                        if (!IsWhitelistedHwnd(hw)) continue;
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            byte[] png = CollabStage.ExtractWindowIconPng(hw);
                            if (png != null && png.Length > 0)
                                EnqueueSend(AppShareProtocol.MsgWindowIcon, CollabCodec.EncodeWindowIcon(hw, png), false);
                        });
                    }
                }
                catch (Exception) { }
                layoutSignal.WaitOne(16);
            }
        }

        void YieldWatchLoop()
        {
            while (running && !stopping)
            {
                bool y = activityGuard.IsYielding;
                if (y != lastYieldSent)
                {
                    lastYieldSent = y;
                    EnqueueSend(AppShareProtocol.MsgYieldState,
                        AppShareCodec.EncodeYieldState(y, activityGuard.RemainingYieldMs), false);
                }
                Thread.Sleep(150);
            }
        }

        bool IsWhitelistedHwnd(ulong hwndVal)
        {
            IntPtr h = new IntPtr(unchecked((long)hwndVal));
            if (IsHostCommonFileDialog(h)) return false;
            if (targetHwnds.Contains(hwndVal)) return true;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            return pid != 0 && allowedPids.Contains(pid);
        }

        /// <summary>CA-02: 拦截宿主系统通用打开/保存文件对话框（#32770 含 Explorer 视图），防止借用端通过 Ctrl+O 浏览宿主全盘。</summary>
        static bool IsHostCommonFileDialog(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                StringBuilder sb = new StringBuilder(64);
                GetClassNameW(hwnd, sb, sb.Capacity);
                if (!string.Equals(sb.ToString(), "#32770", StringComparison.Ordinal)) return false;
                if (FindWindowExW(hwnd, IntPtr.Zero, "DUIViewWndClassName", null) != IntPtr.Zero) return true;
                if (FindWindowExW(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return true;
            }
            catch (Exception) { }
            return false;
        }

        bool IsForbiddenHostEscapeKey(ushort vk, bool down)
        {
            // CA-02: 按具体左右修饰键 VK 追踪集合，防止 LAlt+RAlt 同时按下后松开其中一个绕过修饰键检测。
            if (vk == 0x12 || vk == 0xA4 || vk == 0xA5 ||
                vk == 0x11 || vk == 0xA2 || vk == 0xA3 ||
                vk == 0x10 || vk == 0xA0 || vk == 0xA1)
            {
                if (down) remoteHeldModifiers.Add(vk);
                else remoteHeldModifiers.Remove(vk);
            }
            bool altHeld = remoteHeldModifiers.Contains(0x12) || remoteHeldModifiers.Contains(0xA4) || remoteHeldModifiers.Contains(0xA5);
            bool ctrlHeld = remoteHeldModifiers.Contains(0x11) || remoteHeldModifiers.Contains(0xA2) || remoteHeldModifiers.Contains(0xA3);

            // 严禁 Win 键、Alt+Tab、Alt+Esc、Alt+F4、Alt+Space、Ctrl+Esc、Ctrl+Shift+Esc
            if (vk == 0x5B || vk == 0x5C) return true;
            if (altHeld && (vk == 0x09 || vk == 0x1B || vk == 0x73 || vk == 0x20)) return true;
            if (ctrlHeld && vk == 0x1B) return true;
            return false;
        }

        bool IsForegroundWhitelisted()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            return IsWhitelistedHwnd((ulong)fg.ToInt64());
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
                    Stop("对方已结束应用共享");
                    break;
                case AppShareProtocol.MsgAiPause:
                    if (payload != null && payload.Length >= 1)
                        perms.RemotePaused = payload[0] != 0;
                    break;
                case AppShareProtocol.MsgRpcResp:
                    {
                        uint reqId; bool ok; string resJson;
                        AppShareCodec.DecodeRpcResp(payload, out reqId, out ok, out resJson);
                        PendingRpc pr;
                        lock (rpcLock) pendingRpcs.TryGetValue(reqId, out pr);
                        if (pr != null)
                        {
                            pr.Ok = ok;
                            pr.ResultJson = resJson;
                            try { pr.Done.Set(); } catch (Exception) { }
                        }
                    }
                    break;
                case AppShareProtocol.MsgProxyMouse:
                    if (headless || !stage.Active || activityGuard.IsYielding) break;
                    {
                        ulong hw; int sx, sy; byte act; int btn;
                        CollabCodec.DecodeProxyMouse(payload, out hw, out sx, out sy, out act, out btn);
                        if (!IsWhitelistedHwnd(hw)) break;
                        // CA-02: 严禁负坐标或越界坐标逸出舞台点击宿主物理主屏
                        Rectangle sb = stage.StageBounds;
                        if (sb.Width <= 0 || sb.Height <= 0) break;
                        Rectangle winRect = CollabStage.GetVisualBounds(new IntPtr(unchecked((long)hw)));
                        Rectangle allowedRect = Rectangle.Intersect(sb, winRect);
                        if (allowedRect.Width <= 0 || allowedRect.Height <= 0) allowedRect = sb;
                        int absX = Math.Max(allowedRect.Left, Math.Min(allowedRect.Right - 1, sb.Left + sx));
                        int absY = Math.Max(allowedRect.Top, Math.Min(allowedRect.Bottom - 1, sb.Top + sy));
                        if (!sb.Contains(absX, absY)) break;

                        if (act == CollabProtocol.MouseDown || act == CollabProtocol.MouseWheel || act == CollabProtocol.MouseHWheel)
                        {
                            stage.ActivateStageWindow(hw, true);
                            POINT pt; pt.X = absX; pt.Y = absY;
                            IntPtr hit = WindowFromPoint(pt);
                            if (hit != IntPtr.Zero)
                            {
                                IntPtr rootHit = GetAncestor(hit, GA_ROOT);
                                IntPtr checkHw = rootHit == IntPtr.Zero ? hit : rootHit;
                                if (IsHostCommonFileDialog(checkHw))
                                {
                                    try { PostMessageW(checkHw, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }
                                    break;
                                }
                                // 忽略 WS_EX_TRANSPARENT 鼠标穿透浮层（如企业屏幕水印 TFollowDesktopClass），
                                // 防止它挡在白名单共享应用上方导致借用端点击全部被拦截失灵！
                                int hitEx = GetWindowLongW(checkHw, GWL_EXSTYLE);
                                if (((uint)hitEx & WS_EX_TRANSPARENT) == 0)
                                {
                                    uint hitPid;
                                    GetWindowThreadProcessId(checkHw, out hitPid);
                                    if (hitPid != 0 && !allowedPids.Contains(hitPid)) break;
                                }
                            }
                        }
                        injector.MoveAbsolute(absX, absY);
                        if (act == CollabProtocol.MouseDown) injector.MouseButton((byte)btn, true);
                        else if (act == CollabProtocol.MouseUp)
                        {
                            injector.MouseButton((byte)btn, false);
                            try { layoutSignal.Set(); } catch (Exception) { }
                        }
                        else if (act == CollabProtocol.MouseMove)
                        {
                            if (injector.HeldKeyCount > 0) { try { layoutSignal.Set(); } catch (Exception) { } }
                        }
                        else if (act == CollabProtocol.MouseWheel) injector.MouseWheel(btn, false);
                        else if (act == CollabProtocol.MouseHWheel) injector.MouseWheel(btn, true);
                    }
                    break;
                case AppShareProtocol.MsgProxyKey:
                    if (headless || !stage.Active || activityGuard.IsYielding) break;
                    {
                        ulong hw; ushort vk, scan; bool down, ext;
                        CollabCodec.DecodeProxyKey(payload, out hw, out vk, out scan, out down, out ext);
                        if (!IsWhitelistedHwnd(hw)) break;
                        if (IsForbiddenHostEscapeKey(vk, down)) break;
                        if (down)
                        {
                            stage.ActivateStageWindow(hw, true);
                            if (!IsForegroundWhitelisted()) break;
                        }
                        injector.Key(vk, scan, down, ext);
                    }
                    break;
                case AppShareProtocol.MsgProxyText:
                    if (headless || !stage.Active || activityGuard.IsYielding) break;
                    {
                        ulong hw; string txt;
                        CollabCodec.DecodeProxyText(payload, out hw, out txt);
                        if (!IsWhitelistedHwnd(hw)) break;
                        stage.ActivateStageWindow(hw, true);
                        if (!IsForegroundWhitelisted()) break;
                        injector.UnicodeText(txt);
                    }
                    break;
                case AppShareProtocol.MsgProxyActivate:
                    if (headless || !stage.Active || activityGuard.IsYielding) break;
                    {
                        ulong hw; bool active;
                        CollabCodec.DecodeProxyActivate(payload, out hw, out active);
                        if (IsWhitelistedHwnd(hw)) stage.ActivateStageWindow(hw, active);
                    }
                    break;
                case AppShareProtocol.MsgProxyAction:
                    if (headless || !stage.Active || activityGuard.IsYielding) break;
                    {
                        ulong hw; byte act; int x, y, w, h;
                        CollabCodec.DecodeProxyAction(payload, out hw, out act, out x, out y, out w, out h);
                        if (IsWhitelistedHwnd(hw) && act != CollabProtocol.ProxyActionClose)
                        {
                            stage.ApplyProxyAction(hw, act, x, y, w, h);
                            try { layoutSignal.Set(); } catch (Exception) { }
                        }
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

        static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public void Stop(string reason)
        {
            if (Interlocked.Exchange(ref stopFlag, 1) != 0) return;
            stopping = true;
            running = false;
            Log.Info("appshare host stop: " + (reason ?? ""));

            // 立刻唤醒所有等待中的 MCP RPC 调用，返回会话已结束。
            lock (rpcLock)
            {
                foreach (PendingRpc pr in pendingRpcs.Values)
                {
                    pr.Ok = false;
                    pr.ResultJson = "{\"error\":\"应用共享已结束\"}";
                    try { pr.Done.Set(); } catch (Exception) { }
                }
            }

            try { activityGuard.Dispose(); } catch (Exception) { }
            try { injector.ReleaseAll(); } catch (Exception) { }

            CollabVideoSender vs = videoSender;
            videoSender = null;
            try { if (vs != null) vs.BeginStop(); } catch (Exception) { }

            // CA-11: 不得在 UI 线程无限期争抢 streamWriteLock；仅短暂尝试发 Bye，随后立即关流打断阻塞写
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
            try { layoutSignal.Set(); } catch (Exception) { }
            try { if (clipSync != null) clipSync.Dispose(); } catch (Exception) { }
            clipSync = null;
            try { if (vs != null) vs.Dispose(); } catch (Exception) { }

            AppShareHostBarWindow bar = barWindow;
            Dispatcher disp = ownDispatcher;
            barWindow = null;
            ownDispatcher = null;
            if (bar != null && disp != null)
            {
                try { disp.BeginInvoke((Action)delegate { bar.ForceClose(); }); } catch (Exception) { }
            }
            if (disp != null)
            {
                try { disp.BeginInvokeShutdown(DispatcherPriority.Normal); } catch (Exception) { }
            }

            // 将共享的应用窗口安全归还回 A 主机物理主屏并关掉 VDD。
            try { stage.Dispose(); } catch (Exception) { }

            Action<string> cb = Closed;
            Closed = null;
            if (cb != null) { try { cb(reason ?? "已结束"); } catch (Exception) { } }
        }

        public void Dispose()
        {
            Stop("已关闭");
            try { sendSignal.Dispose(); } catch (Exception) { }
            try { layoutSignal.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 宿主（A 端）应用共享接入枢纽 + 全局本地回环 MCP 服务端托管。
    /// </summary>
    internal sealed class AppShareHub
    {
        sealed class PendingVid
        {
            public readonly string SessionId;
            public readonly ManualResetEvent VidReady = new ManualResetEvent(false);
            public readonly ManualResetEvent SessionEnded = new ManualResetEvent(false);
            public Stream Vid;
            public PendingVid(string id) { SessionId = id; }
        }

        readonly object lk = new object();
        readonly Dictionary<string, PendingVid> pending = new Dictionary<string, PendingVid>();
        AppShareHostSession activeSession;
        bool handshakeBusy;
        AppShareMcpDispatcher mcpDispatcher;
        AppShareMcpHttpServer mcpServer;

        public bool HeadlessForTest;
        public AppShareHostSession ActiveSession { get { lock (lk) return activeSession; } }
        public AppShareMcpDispatcher McpDispatcher { get { EnsureMcp(); return mcpDispatcher; } }
        public int McpPort { get { return mcpServer != null && mcpServer.IsRunning ? mcpServer.Port : AppShareProtocol.DefaultMcpPort; } }

        public void EnsureMcp(bool startHttp = true)
        {
            lock (lk)
            {
                if (mcpDispatcher == null)
                    mcpDispatcher = new AppShareMcpDispatcher(delegate { lock (lk) return activeSession; });
                if (startHttp && !HeadlessForTest)
                {
                    // CA-17: 端口绑定失败不缓存死实例，下次或解锁时允许重试拉起
                    if (mcpServer != null && !mcpServer.IsRunning)
                    {
                        try { mcpServer.Dispose(); } catch (Exception) { }
                        mcpServer = null;
                    }
                    if (mcpServer == null)
                    {
                        AppShareMcpHttpServer srv = new AppShareMcpHttpServer(mcpDispatcher, true);
                        if (srv.Start(AppShareProtocol.DefaultMcpPort)) mcpServer = srv;
                        else { try { srv.Dispose(); } catch (Exception) { } }
                    }
                }
            }
        }

        public void HandleControl(Stream ssl)
        {
            PendingVid pend = null;
            AppShareHostSession session = null;
            CollabStage preStage = null;
            bool slotTaken = false;
            try
            {
                EnsureMcp(!HeadlessForTest);
                if (ssl.CanTimeout) { ssl.ReadTimeout = 15000; ssl.WriteTimeout = 15000; }

                byte type;
                byte[] payload;
                if (!CollabProtocol.ReadFrame(ssl, out type, out payload) || type != AppShareProtocol.MsgHello)
                    return;

                AppShareHello req = AppShareHello.Decode(payload);
                if (req.Version != AppShareProtocol.Version || string.IsNullOrEmpty(req.SessionId))
                {
                    SendReject(ssl, "应用共享协议版本不匹配");
                    return;
                }

                // CA-10: 在弹出授权框前原子占槽互斥，防并发刷屏弹窗与覆盖前序活跃会话
                lock (lk)
                {
                    if (handshakeBusy || (activeSession != null && activeSession.IsSharing))
                    {
                        SendReject(ssl, "宿主正在处理或进行另一场应用共享，请稍后再试");
                        return;
                    }
                    handshakeBusy = true;
                    slotTaken = true;
                }

                if (!AppShareConsent.Allow)
                {
                    SendReject(ssl, "对方未开启「应用共享」（请让对方在左卡点击「应用共享」勾选要出借的软件）");
                    return;
                }

                List<ulong> matchedHwnds = new List<ulong>();
                HashSet<uint> matchedPids = new HashSet<uint>();
                string summary;
                if (!HeadlessForTest)
                {
                    ResolveTargetApps(matchedHwnds, matchedPids, out summary);
                    if (matchedHwnds.Count == 0)
                    {
                        SendReject(ssl, "对方勾选共享的应用窗口当前未运行（或已重启需重新勾选）");
                        return;
                    }
                }
                else
                {
                    summary = "WorkBuddy(测试)";
                }

                if (!AppShareConsent.RequestHostApproval(req.BorrowerName, summary, req))
                {
                    SendReject(ssl, "对方拒绝了本次应用借用请求");
                    return;
                }

                // CA-17: 在回复 HasVideo 之前先启动虚拟舞台，若 VDD 不可用/被占用则如实拒绝或反馈
                if (!HeadlessForTest)
                {
                    preStage = new CollabStage();
                    string stageErr;
                    if (!preStage.Start(req.ScreenW, req.ScreenH, req.DpiPct, true, out stageErr, "应用共享"))
                    {
                        try { preStage.Dispose(); } catch (Exception) { }
                        preStage = null;
                        SendReject(ssl, "无法启动应用共享虚拟舞台：" + (string.IsNullOrEmpty(stageErr) ? "虚拟显示驱动未就绪" : stageErr));
                        return;
                    }
                }

                pend = new PendingVid(req.SessionId);
                lock (lk) pending[req.SessionId] = pend;

                AppShareHelloAck ack = new AppShareHelloAck();
                ack.Allow = true;
                ack.HostName = Environment.MachineName;
                ack.SharedAppSummary = summary;
                ack.McpPort = McpPort;
                ack.HasVideo = !HeadlessForTest && preStage != null && preStage.Active;
                try { ack.HostExePath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName; } catch (Exception) { }
                CollabProtocol.WriteFrame(ssl, AppShareProtocol.MsgHelloAck, ack.Encode(), null);

                if (ack.HasVideo) pend.VidReady.WaitOne(6000);
                lock (lk) pending.Remove(req.SessionId);

                if (ssl.CanTimeout) { ssl.ReadTimeout = Timeout.Infinite; ssl.WriteTimeout = Timeout.Infinite; }

                ManualResetEvent done = new ManualResetEvent(false);
                session = new AppShareHostSession(ssl, pend.Vid, req, matchedHwnds, matchedPids, summary, HeadlessForTest, preStage);
                preStage = null; // 生命周期已移交 session
                session.Closed += delegate { try { done.Set(); } catch (Exception) { } };
                AppShareHostSession prev = null;
                lock (lk)
                {
                    prev = activeSession;
                    activeSession = session;
                }
                if (prev != null && !ReferenceEquals(prev, session))
                {
                    try { prev.Stop("被新会话替换"); } catch (Exception) { }
                }
                session.Start();
                done.WaitOne();
            }
            catch (Exception e)
            {
                Log.Info("appshare hub ctrl: " + e.Message);
            }
            finally
            {
                if (preStage != null)
                {
                    try { preStage.Dispose(); } catch (Exception) { }
                }
                if (pend != null)
                {
                    lock (lk) pending.Remove(pend.SessionId);
                    try { pend.SessionEnded.Set(); } catch (Exception) { }
                }
                if (session != null)
                {
                    try { session.Dispose(); } catch (Exception) { }
                    lock (lk) { if (ReferenceEquals(activeSession, session)) activeSession = null; }
                }
                if (slotTaken)
                {
                    lock (lk) handshakeBusy = false;
                }
            }
        }

        public void HandleVideo(Stream ssl)
        {
            try
            {
                if (ssl.CanTimeout) ssl.ReadTimeout = 10000;
                byte[] idBuf = new byte[CollabProtocol.SessionIdLength];
                if (CollabProtocol.ReadExact(ssl, idBuf, 0, idBuf.Length) < idBuf.Length) return;
                string sid = Encoding.ASCII.GetString(idBuf);
                PendingVid pend;
                lock (lk) pending.TryGetValue(sid, out pend);
                if (pend == null) return;
                if (ssl.CanTimeout) { ssl.ReadTimeout = Timeout.Infinite; ssl.WriteTimeout = Timeout.Infinite; }
                pend.Vid = ssl;
                pend.VidReady.Set();
                pend.SessionEnded.WaitOne();
            }
            catch (Exception e) { Log.Info("appshare hub vid: " + e.Message); }
        }

        static void ResolveTargetApps(List<ulong> hwnds, HashSet<uint> pids, out string summary)
        {
            // CA-14: 优先按 (Hwnd, Pid, ProcessName) 精确三元组匹配，防止同进程名未勾选私密窗泄露与 HWND 句柄复用
            List<AppShareTargetEntry> savedTargets = AppShareConsent.ReadTargetEntries();
            List<string> procs = AppShareConsent.ReadAllowedProcesses();
            List<ShareableAppInfo> running = AppShareConsent.EnumShareableApps();
            List<string> names = new List<string>();

            if (savedTargets.Count > 0)
            {
                for (int i = 0; i < running.Count; i++)
                {
                    ShareableAppInfo app = running[i];
                    bool exact = false;
                    for (int j = 0; j < savedTargets.Count; j++)
                    {
                        AppShareTargetEntry t = savedTargets[j];
                        if (app.Hwnd == t.Hwnd && app.Pid == t.Pid &&
                            string.Equals(app.ProcessName, t.ProcessName, StringComparison.OrdinalIgnoreCase))
                        { exact = true; break; }
                    }
                    if (exact)
                    {
                        hwnds.Add(app.Hwnd);
                        pids.Add(app.Pid);
                        string label = string.IsNullOrEmpty(app.Title)
                            ? app.ProcessName
                            : (app.ProcessName + "「" + (app.Title.Length > 24 ? app.Title.Substring(0, 24) + "…" : app.Title) + "」");
                        if (!names.Contains(label)) names.Add(label);
                    }
                }
            }
            else
            {
                // 兼容旧配置（未写 Targets 时）按进程名匹配
                for (int i = 0; i < running.Count; i++)
                {
                    ShareableAppInfo app = running[i];
                    bool match = false;
                    for (int j = 0; j < procs.Count; j++)
                    {
                        if (string.Equals(app.ProcessName, procs[j], StringComparison.OrdinalIgnoreCase))
                        { match = true; break; }
                    }
                    if (match)
                    {
                        hwnds.Add(app.Hwnd);
                        pids.Add(app.Pid);
                        string label = string.IsNullOrEmpty(app.Title)
                            ? app.ProcessName
                            : (app.ProcessName + "「" + (app.Title.Length > 24 ? app.Title.Substring(0, 24) + "…" : app.Title) + "」");
                        if (!names.Contains(label)) names.Add(label);
                    }
                }
            }
            summary = names.Count > 0 ? string.Join(" / ", names.ToArray()) : "";
        }

        static void SendReject(Stream ssl, string reason)
        {
            AppShareHelloAck ack = new AppShareHelloAck();
            ack.Allow = false;
            ack.Reason = reason ?? "拒绝共享";
            try { CollabProtocol.WriteFrame(ssl, AppShareProtocol.MsgHelloAck, ack.Encode(), null); } catch (Exception) { }
        }

        public void StopAll()
        {
            AppShareHostSession cur;
            lock (lk) { cur = activeSession; activeSession = null; }
            if (cur != null) { try { cur.Stop("协助已停止"); } catch (Exception) { } }
            lock (lk)
            {
                if (mcpServer != null) { try { mcpServer.Dispose(); } catch (Exception) { } mcpServer = null; }
            }
        }
    }
}
