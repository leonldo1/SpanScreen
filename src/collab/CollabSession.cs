using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Threading;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 双向对称的多屏协同会话核心（发起端 A 与接受端 B 运行完全相同的引擎）：
    /// - 异步控制帧队列 + 3s 心跳保活
    /// - 双向软件 KVM（边缘穿越、隐藏舞台屏障、防卡键、紧急释放热键）
    /// - 后台 VDD 舞台管理、窗口/弹窗追踪、双向 H.264/PNG 舞台流
    /// - 悬浮代理窗管理（本地中文 IME、任务栏图标、Z 序同步、拖回原机）
    /// - 双向剪贴板同步
    /// </summary>
    internal sealed class CollabSession : IDisposable
    {
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int x, int y);

        struct OutFrame
        {
            public byte Type;
            public byte[] Payload;
        }

        readonly Stream ctrlStream;
        readonly Stream vidSendStream;
        readonly Stream vidRecvStream;
        readonly string peerName;
        readonly int peerScreenW;
        readonly int peerScreenH;
        readonly int peerDpi;
        readonly bool headless;
        readonly bool enableHooks;
        readonly bool enableVdd;
        readonly bool enableClipboard;
        readonly bool allowVddInstallPrompt;

        readonly object sendLock = new object();
        readonly object streamWriteLock = new object();
        readonly Queue<OutFrame> controlQueue = new Queue<OutFrame>();
        bool hasPendingKvmDelta;
        int pendingKvmDx;
        int pendingKvmDy;
        bool hasPendingDroppable;
        OutFrame pendingDroppable;
        readonly AutoResetEvent sendSignal = new AutoResetEvent(false);
        readonly AutoResetEvent layoutScanSignal = new AutoResetEvent(false);

        readonly CollabStage stage = new CollabStage();
        readonly CollabInputInjector injector = new CollabInputInjector();
        readonly object dragTrackerLock = new object();
        readonly WindowDragTracker dragTracker = new WindowDragTracker();
        readonly AutoResetEvent dragSampleSignal = new AutoResetEvent(false);
        int latestDragX;
        int latestDragY;
        bool latestDragLeftDown;
        bool hasLatestDragSample;
        readonly CollabFrameStore frameStore = new CollabFrameStore();

        KvmEdgeRouter router;
        CollabKvmHooks hooks;
        CollabClipboardSync clipSync;
        CollabVideoSender videoSender;
        CollabVideoReceiver videoReceiver;
        CollabProxyManager proxyManager;
        CollabBarWindow barWindow;

        Dispatcher uiDispatcher;
        Thread ownUiThread;
        bool ownUiDispatcher;

        Thread readThread;
        Thread writeThread;
        Thread layoutThread;
        Thread heartbeatThread;
        Thread dragSampleThread;
        Thread stageInitThread;
        readonly ManualResetEvent stageInitDone = new ManualResetEvent(false);
        readonly object stageRuntimeLock = new object();

        CollabEdge peerEdge;
        volatile bool running;
        volatile bool stopping;
        int stopFlag;
        long lastRxTicks;
        byte[] lastSentLayoutBytes;

        // 供自检观测
        public int ReceivedFramesCount;
        public string LastReceivedClipText;
        public StageLayoutMsg LastReceivedLayout;

        public bool Active { get { return running && !stopping; } }
        public string PeerName { get { return peerName; } }
        public CollabEdge PeerEdge { get { return peerEdge; } }
        public bool StageActive { get { return stage.Active; } }
        public event Action<string> Closed;

        public CollabSession(
            Stream controlStream,
            Stream videoSendStream,
            Stream videoRecvStream,
            string peerDisplayName,
            int peerW,
            int peerH,
            int peerDpiPct,
            CollabEdge edge,
            Dispatcher existingWpfDispatcher,
            bool isHeadlessTest,
            bool useHooks,
            bool useVdd,
            bool useClipboard,
            bool allowInstallVdd)
        {
            ctrlStream = controlStream;
            vidSendStream = videoSendStream;
            vidRecvStream = videoRecvStream;
            peerName = string.IsNullOrEmpty(peerDisplayName) ? "对端电脑" : peerDisplayName;
            peerScreenW = peerW > 0 ? peerW : 1920;
            peerScreenH = peerH > 0 ? peerH : 1080;
            peerDpi = peerDpiPct > 0 ? peerDpiPct : 100;
            peerEdge = edge;
            uiDispatcher = existingWpfDispatcher;
            headless = isHeadlessTest;
            enableHooks = useHooks;
            enableVdd = useVdd;
            enableClipboard = useClipboard;
            allowVddInstallPrompt = allowInstallVdd;
        }

        public void Start()
        {
            if (running) return;
            running = true;
            lastRxTicks = DateTime.UtcNow.Ticks;

            if (!headless) EnsureWpfDispatcher();

            Rectangle phys = stage.PhysicalBounds;
            router = new KvmEdgeRouter(phys, peerEdge);
            router.UpdateGeometry(phys, null, peerEdge, stage.PhysicalMonitors);

            // 1) 初始化悬浮代理窗管理器与顶部控制条（不阻塞控制通道和心跳）
            if (!headless && uiDispatcher != null)
            {
                uiDispatcher.Invoke((Action)delegate
                {
                    proxyManager = new CollabProxyManager(
                        uiDispatcher,
                        frameStore,
                        peerName,
                        OnProxyMouseFromUi,
                        OnProxyKeyFromUi,
                        OnProxyTextFromUi,
                        OnProxyActivateFromUi,
                        OnProxyActionFromUi,
                        OnProxyReturnFromUi,
                        delegate { return stage.PhysicalBounds; },
                        delegate { return peerEdge; });

                    barWindow = new CollabBarWindow(peerName, peerEdge, false);
                    barWindow.PushForegroundRequested += delegate { PushForegroundOrReturn(); };
                    barWindow.RecallAllRequested += delegate { RecallAllMigratedWindows(); };
                    barWindow.SwapEdgeRequested += delegate { SwapPeerEdge(true); };
                    barWindow.DisconnectRequested += delegate { Stop("用户主动断开"); };
                    barWindow.Show();
                });
            }

            // 2) 先启动视频接收流
            if (vidRecvStream != null)
            {
                videoReceiver = new CollabVideoReceiver(vidRecvStream, frameStore,
                    Screen.PrimaryScreen.Bounds.Width, Screen.PrimaryScreen.Bounds.Height);
                videoReceiver.Start();
            }

            // 3) 启动低级键鼠 KVM 钩子（CA-08: 窗口拖拽命中采样走后台线程）
            if (enableHooks)
            {
                hooks = new CollabKvmHooks(router);
                hooks.CrossedOutToPeer += OnLocalCrossedOutToPeer;
                hooks.ForwardMouseDelta += delegate(int dx, int dy)
                {
                    EnqueueKvmDelta(dx, dy);
                };
                hooks.ForwardMouseButton += delegate(byte btn, bool down)
                {
                    EnqueueSend(CollabProtocol.MsgKvmMouseButton, CollabCodec.EncodeKvmMouseButton(btn, down), false);
                };
                hooks.ForwardMouseWheel += delegate(int delta, bool horiz)
                {
                    EnqueueSend(CollabProtocol.MsgKvmMouseWheel, CollabCodec.EncodeKvmMouseWheel(delta, horiz), false);
                };
                hooks.ForwardKey += delegate(ushort vk, ushort scan, bool down, bool ext)
                {
                    EnqueueSend(CollabProtocol.MsgKvmKey, CollabCodec.EncodeKvmKey(vk, scan, down, ext), false);
                };
                hooks.EmergencyRelease += OnEmergencyRelease;
                hooks.PushWindowHotkey += delegate { ThreadPool.QueueUserWorkItem(delegate { PushForegroundOrReturn(); }); };
                hooks.LocalPhysicalMouseActivity += OnLocalPhysicalMouseActivity;
                hooks.Start();
            }

            // 4) 启动双向剪贴板同步
            if (enableClipboard)
            {
                clipSync = new CollabClipboardSync(delegate(byte t, byte[] p) { EnqueueSend(t, p, false); });
                clipSync.Start();
            }

            // 5) 立即启动控制通道读写与心跳线程！
            // 这样即便某一端首次安装/挂载 VDD 需要 15~30 秒，心跳仍持续保活，绝不触发 12 秒误断超时。
            writeThread = new Thread(WriteLoop);
            writeThread.IsBackground = true;
            writeThread.Name = "CollabCtrlWrite";
            writeThread.Start();

            readThread = new Thread(ReadLoop);
            readThread.IsBackground = true;
            readThread.Name = "CollabCtrlRead";
            readThread.Start();

            heartbeatThread = new Thread(HeartbeatLoop);
            heartbeatThread.IsBackground = true;
            heartbeatThread.Name = "CollabHeartbeat";
            heartbeatThread.Start();

            // 6) 异步初始化后台 VDD 隐形舞台（已装驱动时约 1.2s 就绪，未装驱动弹 UAC 也不阻塞心跳）
            if (enableVdd)
            {
                stageInitThread = new Thread(InitStageBackground);
                stageInitThread.IsBackground = true;
                stageInitThread.Name = "CollabStageInit";
                stageInitThread.Start();
                if (!headless) stageInitDone.WaitOne(2500);
            }
            else
            {
                stageInitDone.Set();
            }
        }

        void InitStageBackground()
        {
            try
            {
                string stageErr = "";
                bool ok = stage.Start(peerScreenW, peerScreenH, peerDpi, allowVddInstallPrompt, out stageErr);
                if (!running || stopping)
                {
                    if (ok) { try { stage.Stop(); } catch (Exception) { } }
                    return;
                }
                if (!ok && !string.IsNullOrEmpty(stageErr))
                    Log.Info("collab stage fallback: " + stageErr);

                if (hooks != null)
                {
                    lock (hooks.RouterLock)
                        router.UpdateGeometry(stage.PhysicalBounds, stage.Active ? (Rectangle?)stage.StageBounds : null, peerEdge, stage.PhysicalMonitors);
                }
                else if (router != null)
                {
                    router.UpdateGeometry(stage.PhysicalBounds, stage.Active ? (Rectangle?)stage.StageBounds : null, peerEdge, stage.PhysicalMonitors);
                }

                CollabBarWindow bar = barWindow;
                if (bar != null) bar.UpdateStageReady(stage.Active, stageErr);

                if (!stage.Active) return;

                lock (stageRuntimeLock)
                {
                    if (!running || stopping)
                    {
                        try { stage.Stop(); } catch (Exception) { }
                        return;
                    }
                    if (vidSendStream != null)
                    {
                        videoSender = new CollabVideoSender(vidSendStream, stage.StageBounds);
                        videoSender.Start();
                    }
                    if (enableHooks)
                    {
                        dragSampleThread = new Thread(DragSampleLoop);
                        dragSampleThread.IsBackground = true;
                        dragSampleThread.Name = "CollabDragSample";
                        dragSampleThread.Start();
                    }
                    EnqueueSend(CollabProtocol.MsgStageReady,
                        CollabCodec.EncodeStageReady(stage.StageBounds.Width, stage.StageBounds.Height, videoSender != null),
                        false);
                    layoutThread = new Thread(LayoutScanLoop);
                    layoutThread.IsBackground = true;
                    layoutThread.Name = "CollabStageScan";
                    layoutThread.Start();
                }
            }
            catch (Exception e)
            {
                Log.Info("collab stage init: " + e.Message);
            }
            finally
            {
                try { stageInitDone.Set(); } catch (Exception) { }
            }
        }

        void EnsureWpfDispatcher()
        {
            if (uiDispatcher != null) return;
            ManualResetEvent ready = new ManualResetEvent(false);
            ownUiThread = new Thread(delegate()
            {
                uiDispatcher = Dispatcher.CurrentDispatcher;
                ownUiDispatcher = true;
                ready.Set();
                try { Dispatcher.Run(); } catch (Exception) { }
            });
            ownUiThread.SetApartmentState(ApartmentState.STA);
            ownUiThread.IsBackground = true;
            ownUiThread.Name = "CollabWpfUi";
            ownUiThread.Start();
            ready.WaitOne(3000);
        }

        public void EnqueueKvmDelta(int dx, int dy)
        {
            if (!running || stopping) return;
            lock (sendLock)
            {
                pendingKvmDx += dx;
                pendingKvmDy += dy;
                hasPendingKvmDelta = true;
            }
            try { sendSignal.Set(); } catch (Exception) { }
        }

        public void EnqueueSend(byte type, byte[] payload, bool droppable)
        {
            if (!running || stopping) return;
            OutFrame f;
            f.Type = type;
            f.Payload = payload ?? new byte[0];
            bool overflow = false;
            lock (sendLock)
            {
                if (droppable)
                {
                    // CA-16: 可丢弃帧（如鼠标移动/心跳）走独立合槽，永不挤丢关键按键/控制帧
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
                        if (controlQueue.Count > 0)
                        {
                            item = controlQueue.Dequeue();
                            has = true;
                        }
                        else if (hasPendingKvmDelta)
                        {
                            int dx = pendingKvmDx;
                            int dy = pendingKvmDy;
                            pendingKvmDx = 0;
                            pendingKvmDy = 0;
                            hasPendingKvmDelta = false;
                            item.Type = CollabProtocol.MsgKvmMouseMove;
                            item.Payload = CollabCodec.EncodeKvmMouseMove(dx, dy);
                            has = true;
                        }
                        else if (hasPendingDroppable)
                        {
                            item = pendingDroppable;
                            hasPendingDroppable = false;
                            has = true;
                        }
                        else item = new OutFrame();
                    }
                    if (!has)
                    {
                        sendSignal.WaitOne(100);
                        continue;
                    }
                    CollabProtocol.WriteFrame(ctrlStream, item.Type, item.Payload, streamWriteLock);
                }
            }
            catch (Exception e)
            {
                if (running && !stopping)
                {
                    Log.Info("collab write error: " + e.Message);
                    Stop("控制通道发送中断");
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
                    if (!CollabProtocol.ReadFrame(ctrlStream, out type, out payload))
                        break;
                    lastRxTicks = DateTime.UtcNow.Ticks;
                    Interlocked.Increment(ref ReceivedFramesCount);
                    HandleMessage(type, payload);
                }
            }
            catch (Exception e)
            {
                if (running && !stopping) Log.Info("collab read error: " + e.Message);
            }
            if (running && !stopping) Stop("对端已断开多屏协同");
        }

        void HeartbeatLoop()
        {
            try
            {
                while (running && !stopping)
                {
                    Thread.Sleep(3000);
                    if (!running || stopping) break;
                    long silentSec = (DateTime.UtcNow.Ticks - lastRxTicks) / TimeSpan.TicksPerSecond;
                    if (silentSec >= 12)
                    {
                        Log.Info("collab heartbeat timeout sec=" + silentSec);
                        Stop("多屏协同连接超时");
                        return;
                    }
                    EnqueueSend(CollabProtocol.MsgPing, null, true);
                }
            }
            catch (Exception) { }
        }

        void LayoutScanLoop()
        {
            try
            {
                while (running && !stopping)
                {
                    PushStageLayoutIfChanged(false);
                    layoutScanSignal.WaitOne(16);
                }
            }
            catch (Exception) { }
        }

        void PushStageLayoutIfChanged(bool force)
        {
            if (!stage.Active) return;
            List<ulong> needIcons;
            StageLayoutMsg layout = stage.CaptureStageLayout(out needIcons);
            byte[] encoded = layout.Encode();
            if (force || !BytesEqual(encoded, lastSentLayoutBytes))
            {
                lastSentLayoutBytes = encoded;
                EnqueueSend(CollabProtocol.MsgStageLayout, encoded, false);
            }
            for (int i = 0; i < needIcons.Count; i++)
            {
                ulong hw = needIcons[i];
                ThreadPool.QueueUserWorkItem(delegate
                {
                    byte[] png = CollabStage.ExtractWindowIconPng(hw);
                    if (png != null && png.Length > 0)
                        EnqueueSend(CollabProtocol.MsgWindowIcon, CollabCodec.EncodeWindowIcon(hw, png), false);
                });
            }
        }

        void HandleMessage(byte type, byte[] payload)
        {
            switch (type)
            {
                case CollabProtocol.MsgPing:
                    EnqueueSend(CollabProtocol.MsgPong, null, true);
                    break;
                case CollabProtocol.MsgPong:
                    break;
                case CollabProtocol.MsgBye:
                    Stop("对方已结束多屏协同");
                    break;
                case CollabProtocol.MsgTopologyUpdate:
                    if (payload != null && payload.Length >= 1)
                    {
                        CollabEdge peerChosen = (CollabEdge)payload[0];
                        ApplyEdgeLocal(CollabEdgeUtil.Opposite(peerChosen));
                    }
                    break;
                case CollabProtocol.MsgKvmEnter:
                    HandleKvmEnter(payload);
                    break;
                case CollabProtocol.MsgKvmLeave:
                    HandleKvmLeave(payload);
                    break;
                case CollabProtocol.MsgKvmMouseMove:
                    HandleKvmMouseMove(payload);
                    break;
                case CollabProtocol.MsgKvmMouseButton:
                    {
                        byte btn; bool down;
                        CollabCodec.DecodeKvmMouseButton(payload, out btn, out down);
                        lock (inputGate)
                        {
                            if (remoteInputBlocked || router == null || !router.PeerControllingUs) break;
                            if (!headless) injector.MouseButton(btn, down);
                        }
                    }
                    break;
                case CollabProtocol.MsgKvmMouseWheel:
                    {
                        int delta; bool horiz;
                        CollabCodec.DecodeKvmMouseWheel(payload, out delta, out horiz);
                        lock (inputGate)
                        {
                            if (remoteInputBlocked || router == null || !router.PeerControllingUs) break;
                            if (!headless) injector.MouseWheel(delta, horiz);
                        }
                    }
                    break;
                case CollabProtocol.MsgKvmKey:
                    {
                        ushort vk, scan; bool down, ext;
                        CollabCodec.DecodeKvmKey(payload, out vk, out scan, out down, out ext);
                        lock (inputGate)
                        {
                            if (remoteInputBlocked || router == null || !router.PeerControllingUs) break;
                            if (!headless) injector.Key(vk, scan, down, ext);
                        }
                    }
                    break;
                case CollabProtocol.MsgKvmUnicode:
                    // P2-27 + P2-29: 在 inputGate 内校验控制态且限制单帧 <= 4096 字节防巨型 INPUT[] OOM
                    if (payload != null && payload.Length > 0 && payload.Length <= 4096)
                    {
                        string txt = Encoding.UTF8.GetString(payload);
                        lock (inputGate)
                        {
                            if (!headless && !remoteInputBlocked && router != null && router.PeerControllingUs)
                                injector.UnicodeText(txt);
                        }
                    }
                    break;
                case CollabProtocol.MsgKvmReleaseAll:
                    if (!headless) injector.ReleaseAll();
                    break;
                case CollabProtocol.MsgStageLayout:
                    {
                        StageLayoutMsg layout = StageLayoutMsg.Decode(payload);
                        LastReceivedLayout = layout;
                        if (proxyManager != null) proxyManager.ApplyLayout(layout);
                    }
                    break;
                case CollabProtocol.MsgWindowIcon:
                    {
                        ulong hw; byte[] png;
                        CollabCodec.DecodeWindowIcon(payload, out hw, out png);
                        if (proxyManager != null) proxyManager.ApplyIcon(hw, png);
                    }
                    break;
                case CollabProtocol.MsgProxyMouse:
                    HandleProxyMouse(payload);
                    break;
                case CollabProtocol.MsgProxyKey:
                    HandleProxyKey(payload);
                    break;
                case CollabProtocol.MsgProxyText:
                    HandleProxyText(payload);
                    break;
                case CollabProtocol.MsgProxyActivate:
                    {
                        if (remoteInputBlocked) break;
                        ulong hw; bool active;
                        CollabCodec.DecodeProxyActivate(payload, out hw, out active);
                        if (!headless) stage.ActivateStageWindow(hw, active);
                    }
                    break;
                case CollabProtocol.MsgProxyAction:
                    {
                        if (remoteInputBlocked) break;
                        ulong hw; byte action; int x, y, w, h;
                        CollabCodec.DecodeProxyAction(payload, out hw, out action, out x, out y, out w, out h);
                        if (!headless) stage.ApplyProxyAction(hw, action, x, y, w, h);
                    }
                    break;
                case CollabProtocol.MsgWindowReturn:
                    HandleWindowReturn(payload);
                    break;
                case CollabProtocol.MsgClipText:
                    if (payload != null)
                    {
                        LastReceivedClipText = Encoding.UTF8.GetString(payload);
                        if (clipSync != null) clipSync.ApplyRemoteText(payload);
                    }
                    break;
                case CollabProtocol.MsgClipPng:
                    if (clipSync != null && payload != null)
                        clipSync.ApplyRemotePng(payload);
                    break;
            }
        }

        // ------------------------------------------------------------------
        // KVM 边缘穿越与跨屏拖窗交接
        // ------------------------------------------------------------------
        void OnLocalPhysicalMouseActivity(int x, int y, bool leftDown)
        {
            if (!stage.Active) return;
            // CA-08: 低级鼠标钩子线程绝不同步调用 WindowFromPoint / DwmGetWindowAttribute！
            // 仅原子写入最新坐标并唤醒后台采样线程。
            lock (dragTrackerLock)
            {
                latestDragX = x;
                latestDragY = y;
                latestDragLeftDown = leftDown;
                hasLatestDragSample = true;
                if (!leftDown) dragTracker.Reset();
            }
            try { dragSampleSignal.Set(); } catch (Exception) { }
        }

        void DragSampleLoop()
        {
            while (running && !stopping)
            {
                dragSampleSignal.WaitOne(50);
                if (!running || stopping) break;
                int x, y; bool down; ulong curHwnd;
                lock (dragTrackerLock)
                {
                    if (!hasLatestDragSample) continue;
                    hasLatestDragSample = false;
                    x = latestDragX;
                    y = latestDragY;
                    down = latestDragLeftDown;
                    curHwnd = dragTracker.DraggedHwnd;
                }
                if (!down || !stage.Active) continue;
                try
                {
                    IntPtr h;
                    Rectangle r;
                    if (curHwnd != 0)
                    {
                        h = new IntPtr(unchecked((long)curHwnd));
                        r = CollabStage.GetVisualBounds(h);
                        if (r.Width <= 0 || r.Height <= 0)
                        {
                            lock (dragTrackerLock) dragTracker.Reset();
                            continue;
                        }
                    }
                    else
                    {
                        h = stage.GetDraggableWindowAt(x, y, out r);
                        if (h == IntPtr.Zero) continue;
                    }
                    lock (dragTrackerLock)
                    {
                        if (latestDragLeftDown)
                            dragTracker.UpdateSample(true, x, y, (ulong)h.ToInt64(), r);
                    }
                }
                catch (Exception) { }
            }
        }

        void OnLocalCrossedOutToPeer(CollabEdge edge, float normPos, bool leftDown)
        {
            bool carrying;
            ulong carryHwnd;
            int grabX, grabY;
            lock (dragTrackerLock)
            {
                carrying = leftDown && dragTracker.IsDragging && stage.Active;
                carryHwnd = carrying ? dragTracker.DraggedHwnd : 0UL;
                grabX = carrying ? dragTracker.GrabOffsetX : 0;
                grabY = carrying ? dragTracker.GrabOffsetY : 0;
                dragTracker.Reset();
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (carrying && carryHwnd != 0)
                    {
                        IntPtr hwnd = new IntPtr(unchecked((long)carryHwnd));
                        // 先干净结束本机窗口的本地拖放循环并释放系统左键状态，
                        // 否则对端回传 MouseDown 时 Windows 会因本机左键仍处于按下态而丢弃拖拽！
                        if (!headless)
                        {
                            injector.MouseButton(1, false);
                            if (hooks != null) hooks.MarkLocalLeftReleased();
                            Thread.Sleep(20);
                        }
                        int sx, sy;
                        ComputeStageHandoffOrigin(edge, normPos, grabX, grabY, out sx, out sy);
                        Rectangle placed;
                        if (stage.MoveWindowToStage(hwnd, sx, sy, out placed))
                        {
                            int safeGrabX = Math.Max(40, Math.Min(Math.Max(40, placed.Width - 150), grabX));
                            int safeGrabY = Math.Max(10, Math.Min(Math.Min(28, Math.Max(10, placed.Height - 10)), grabY));
                            PushStageLayoutIfChanged(true);
                            EnqueueSend(CollabProtocol.MsgKvmEnter,
                                CollabCodec.EncodeKvmEnter(edge, normPos, true, carryHwnd, safeGrabX, safeGrabY), false);
                            return;
                        }
                    }
                    EnqueueSend(CollabProtocol.MsgKvmEnter,
                        CollabCodec.EncodeKvmEnter(edge, normPos, false, 0, 0, 0), false);
                }
                catch (Exception) { }
            });
        }

        void ComputeStageHandoffOrigin(CollabEdge exitEdge, float normPos, int grabX, int grabY,
            out int sx, out int sy)
        {
            int sw = Math.Max(320, stage.StageBounds.Width);
            int sh = Math.Max(200, stage.StageBounds.Height);
            CollabEdge peerEntry = CollabEdgeUtil.Opposite(exitEdge);
            Point entry = KvmEdgeRouter.ComputeEntryPoint(new Rectangle(0, 0, sw, sh), peerEntry, normPos, 24);
            sx = Math.Max(0, Math.Min(sw - 200, entry.X - grabX));
            sy = Math.Max(0, Math.Min(sh - 120, entry.Y - grabY));
        }

        readonly object inputGate = new object();
        volatile bool remoteInputBlocked;

        void HandleKvmEnter(byte[] payload)
        {
            // P2-27: 本机按下 Ctrl+Alt+Shift+F12 紧急释放后，禁止对端再通过 MsgKvmEnter 自授权重入控制
            if (remoteInputBlocked) return;
            CollabEdge senderExit; float normPos; bool carrying; ulong carryHwnd; int grabX, grabY;
            CollabCodec.DecodeKvmEnter(payload, out senderExit, out normPos,
                out carrying, out carryHwnd, out grabX, out grabY);
            Point entry;
            if (hooks != null)
            {
                lock (hooks.RouterLock) entry = router.OnPeerEnter(senderExit, normPos);
            }
            else
            {
                entry = router.OnPeerEnter(senderExit, normPos);
            }
            if (!headless)
            {
                injector.MoveAbsolute(entry.X, entry.Y);
                if (carrying && carryHwnd != 0 && proxyManager != null)
                {
                    // 等待对端迁入窗口的代理窗就位，精准对准标题栏抓点（避开 3px 缩放边框与关闭按钮）再衔接左键拖动
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Rectangle pr = Rectangle.Empty;
                        int tw = 0, th = 0;
                        bool found = false;
                        for (int attempt = 0; attempt < 24 && running && !stopping; attempt++)
                        {
                            if (proxyManager != null && proxyManager.TryGetProxyStageRect(carryHwnd, out pr, out tw, out th))
                            {
                                found = true;
                                break;
                            }
                            Thread.Sleep(15);
                        }
                        if (!found || !running || stopping) return;
                        Thread.Sleep(30); // 等待 WPF Show() 完成布局
                        if (!running || stopping) return;

                        Rectangle primary = Screen.PrimaryScreen.Bounds;
                        double scaleX = (tw > 0 && primary.Width > 0) ? ((double)primary.Width / tw) : 1.0;
                        double scaleY = (th > 0 && primary.Height > 0) ? ((double)primary.Height / th) : 1.0;
                        int cx = Math.Max(32, Math.Min(Math.Max(32, pr.Width - 140), grabX));
                        int cy = Math.Max(8, Math.Min(Math.Min(28, Math.Max(8, pr.Height - 8)), grabY));
                        int tx = primary.Left + (int)Math.Round((pr.Left + cx) * scaleX);
                        int ty = primary.Top + (int)Math.Round((pr.Top + cy) * scaleY);

                        if (hooks != null)
                        {
                            lock (hooks.RouterLock) router.SetPeerCursorPos(tx, ty);
                        }
                        else if (router != null)
                        {
                            router.SetPeerCursorPos(tx, ty);
                        }
                        injector.MoveAbsolute(tx, ty);
                        Thread.Sleep(15);
                        injector.MouseButton(1, true);
                    });
                }
            }
        }

        void HandleKvmLeave(byte[] payload)
        {
            // P2-27: 锁存期间忽略恶意对端发来的 MsgKvmLeave，防止重置或劫持本机光标位置
            if (remoteInputBlocked) return;
            CollabEdge exitOnPeer; float normPos;
            CollabCodec.DecodeKvmLeave(payload, out exitOnPeer, out normPos);
            Point entry;
            if (hooks != null)
            {
                hooks.ReleaseAllRemoteForwarded();
                lock (hooks.RouterLock) entry = router.OnReturnFromPeer(exitOnPeer, normPos, DateTime.UtcNow.Ticks);
                hooks.PositionCursor(entry);
            }
            else
            {
                router.OnReturnFromPeer(exitOnPeer, normPos, DateTime.UtcNow.Ticks);
            }
            EnqueueSend(CollabProtocol.MsgKvmReleaseAll, null, false);
        }

        void HandleKvmMouseMove(byte[] payload)
        {
            if (remoteInputBlocked || router == null || !router.PeerControllingUs) return;
            int dx, dy;
            CollabCodec.DecodeKvmMouseMove(payload, out dx, out dy);
            int nx, ny; float leaveNorm;
            bool stay;
            if (hooks != null)
            {
                lock (hooks.RouterLock) stay = router.OnPeerMouseDelta(dx, dy, out nx, out ny, out leaveNorm);
            }
            else
            {
                stay = router.OnPeerMouseDelta(dx, dy, out nx, out ny, out leaveNorm);
            }
            if (stay)
            {
                lock (inputGate)
                {
                    if (!remoteInputBlocked && !headless) injector.MoveAbsolute(nx, ny);
                }
            }
            else
            {
                if (proxyManager != null) proxyManager.TryReturnDraggedProxyAsync();
                if (!headless) injector.ReleaseAll();
                EnqueueSend(CollabProtocol.MsgKvmLeave, CollabCodec.EncodeKvmLeave(peerEdge, leaveNorm), false);
            }
        }

        public bool RemoteInputBlocked { get { return remoteInputBlocked; } }

        public void SetRemoteInputBlocked(bool blocked)
        {
            remoteInputBlocked = blocked;
            if (barWindow != null)
                barWindow.UpdateRemoteLockState(blocked);
        }

        void OnEmergencyRelease()
        {
            // P2-27 + N05-1: 在 inputGate 内原子置锁并 ReleaseAll，彻底阻断读线程检查-注入竞态；
            // 首次锁存时补发 MsgKvmLeave 让对端优雅退出 RemoteActive 回到对端本屏，
            // 再次按热键解锁后对端只需划过边缘即可正常重新发 MsgKvmEnter 无缝恢复协同！
            bool nowBlocked;
            lock (inputGate)
            {
                if (remoteInputBlocked)
                {
                    remoteInputBlocked = false;
                    nowBlocked = false;
                }
                else
                {
                    remoteInputBlocked = true;
                    nowBlocked = true;
                    if (hooks != null)
                    {
                        lock (hooks.RouterLock) router.ForceReleaseToLocal(DateTime.UtcNow.Ticks);
                        hooks.ReleaseAllRemoteForwarded();
                    }
                    else if (router != null)
                    {
                        router.ForceReleaseToLocal(DateTime.UtcNow.Ticks);
                    }
                    injector.ReleaseAll();
                }
            }
            if (barWindow != null) barWindow.UpdateRemoteLockState(nowBlocked);
            if (!nowBlocked)
            {
                Log.Info("collab emergency release: remote input unlocked");
                return;
            }
            EnqueueSend(CollabProtocol.MsgKvmReleaseAll, null, false);
            EnqueueSend(CollabProtocol.MsgKvmLeave, CollabCodec.EncodeKvmLeave(peerEdge, 0.5f), false);
            Log.Info("collab emergency release: remote input locked");
        }

        // ------------------------------------------------------------------
        // 代理窗交互与拖回处理
        // ------------------------------------------------------------------
        void HandleProxyMouse(byte[] payload)
        {
            if (headless || remoteInputBlocked || !stage.Active) return;
            ulong hwndVal; int sx, sy; byte action; int btnOrDelta;
            CollabCodec.DecodeProxyMouse(payload, out hwndVal, out sx, out sy, out action, out btnOrDelta);

            Rectangle sb = stage.StageBounds;
            if (sb.Width <= 0 || sb.Height <= 0) return;
            int absX = Math.Max(sb.Left, Math.Min(sb.Right - 1, sb.Left + sx));
            int absY = Math.Max(sb.Top, Math.Min(sb.Bottom - 1, sb.Top + sy));
            if (action == CollabProtocol.MouseDown)
                stage.ActivateStageWindow(hwndVal, true);

            lock (inputGate)
            {
                if (remoteInputBlocked) return;
                if (router != null) router.CursorInVddByRemoteInject = true;
                injector.MoveAbsolute(absX, absY);

                switch (action)
                {
                    case CollabProtocol.MouseMove:
                        // 拖动窗口期间唤醒布局线程立刻推送新坐标，确保布局帧永远早于 H.264 视频帧到达，消除壁纸残影
                        if (injector.HeldKeyCount > 0) { try { layoutScanSignal.Set(); } catch (Exception) { } }
                        break;
                    case CollabProtocol.MouseDown:
                        injector.MouseButton((byte)btnOrDelta, true);
                        break;
                    case CollabProtocol.MouseUp:
                        injector.MouseButton((byte)btnOrDelta, false);
                        try { layoutScanSignal.Set(); } catch (Exception) { }
                        break;
                    case CollabProtocol.MouseWheel:
                        injector.MouseWheel(btnOrDelta, false);
                        break;
                    case CollabProtocol.MouseHWheel:
                        injector.MouseWheel(btnOrDelta, true);
                        break;
                }
            }
        }

        void HandleProxyKey(byte[] payload)
        {
            if (headless || !stage.Active) return;
            ulong hwndVal; ushort vk, scan; bool down, ext;
            CollabCodec.DecodeProxyKey(payload, out hwndVal, out vk, out scan, out down, out ext);
            if (down)
            {
                if (remoteInputBlocked) return;
                if (hwndVal != 0 && !stage.IsManagedStageWindow(new IntPtr(unchecked((long)hwndVal)))) return;
                if (hwndVal != 0) stage.ActivateStageWindow(hwndVal, true);
                lock (inputGate)
                {
                    if (remoteInputBlocked) return;
                    injector.Key(vk, scan, true, ext);
                }
            }
            else
            {
                // N05-2 + R3-05-3: key-up 仅放行本注入器确曾按下的键（heldKeys），
                // 既防止窗口关闭后粘键，又绝不允许锁存期或恶意对端注入任意 KEYUP 干扰本机修饰键！
                lock (inputGate)
                {
                    injector.ReleaseKeyIfHeld(vk, scan, ext);
                }
            }
        }

        void HandleProxyText(byte[] payload)
        {
            if (headless || remoteInputBlocked || !stage.Active) return;
            ulong hwndVal; string text;
            CollabCodec.DecodeProxyText(payload, out hwndVal, out text);
            if (hwndVal != 0 && !stage.IsManagedStageWindow(new IntPtr(unchecked((long)hwndVal)))) return;
            if (string.IsNullOrEmpty(text) || text.Length > 4096) return;
            if (hwndVal != 0) stage.ActivateStageWindow(hwndVal, true);
            lock (inputGate)
            {
                if (remoteInputBlocked) return;
                injector.UnicodeText(text);
            }
        }

        void HandleWindowReturn(byte[] payload)
        {
            if (remoteInputBlocked) return;
            ulong hwndVal; CollabEdge edgeOnPeer; float normPos; int grabX, grabY; bool mouseDown;
            CollabCodec.DecodeWindowReturn(payload, out hwndVal, out edgeOnPeer, out normPos,
                out grabX, out grabY, out mouseDown);
            if (headless) return;

            IntPtr hwnd = new IntPtr(unchecked((long)hwndVal));
            Rectangle phys = stage.PhysicalBounds;
            Point entry = KvmEdgeRouter.ComputeEntryPoint(phys, peerEdge, normPos, 28);
            int targetX = entry.X - Math.Max(0, grabX);
            int targetY = entry.Y - Math.Max(0, grabY);

            // 结束残留的远端按住态再拉回物理主屏
            injector.ReleaseAll();
            stage.ReturnWindowFromStage(hwnd, targetX, targetY);
            PushStageLayoutIfChanged(true);

            // 若当前是我方鼠标在对方屏上拖回来的，同时顺滑切回本机光标。
            bool wasRemote = false;
            if (hooks != null)
            {
                lock (hooks.RouterLock)
                {
                    wasRemote = router.RemoteActive;
                    if (wasRemote)
                    {
                        Point p = router.OnReturnFromPeer(edgeOnPeer, normPos, DateTime.UtcNow.Ticks);
                        hooks.PositionCursor(p);
                    }
                }
            }
        }

        void OnProxyMouseFromUi(ulong hwnd, int sx, int sy, byte action, int btnOrDelta)
        {
            bool droppable = (action == CollabProtocol.MouseMove);
            EnqueueSend(CollabProtocol.MsgProxyMouse,
                CollabCodec.EncodeProxyMouse(hwnd, sx, sy, action, btnOrDelta), droppable);
        }

        void OnProxyKeyFromUi(ulong hwnd, ushort vk, ushort scan, bool down, bool ext)
        {
            EnqueueSend(CollabProtocol.MsgProxyKey,
                CollabCodec.EncodeProxyKey(hwnd, vk, scan, down, ext), false);
        }

        void OnProxyTextFromUi(ulong hwnd, string text)
        {
            EnqueueSend(CollabProtocol.MsgProxyText, CollabCodec.EncodeProxyText(hwnd, text), false);
        }

        void OnProxyActivateFromUi(ulong hwnd, bool active)
        {
            EnqueueSend(CollabProtocol.MsgProxyActivate, CollabCodec.EncodeProxyActivate(hwnd, active), false);
        }

        void OnProxyActionFromUi(ulong hwnd, byte action, int x, int y, int w, int h)
        {
            EnqueueSend(CollabProtocol.MsgProxyAction, CollabCodec.EncodeProxyAction(hwnd, action, x, y, w, h), false);
        }

        void OnProxyReturnFromUi(ulong hwnd, CollabEdge edge, float norm, int grabX, int grabY, bool mouseDown)
        {
            EnqueueSend(CollabProtocol.MsgWindowReturn,
                CollabCodec.EncodeWindowReturn(hwnd, edge, norm, grabX, grabY, mouseDown), false);
        }

        // ------------------------------------------------------------------
        // 快捷操作（悬浮条 & 全局热键）
        // ------------------------------------------------------------------
        public void PushForegroundOrReturn()
        {
            if (headless) return;
            try
            {
                IntPtr fg = GetForegroundWindow();
                CollabProxyManager pm = proxyManager;
                if (fg != IntPtr.Zero && pm != null)
                {
                    ulong remoteHwnd = pm.FindProxyByNativeHandle(fg);
                    if (remoteHwnd != 0)
                    {
                        EnqueueSend(CollabProtocol.MsgWindowReturn,
                            CollabCodec.EncodeWindowReturn(remoteHwnd, peerEdge, 0.5f, 120, 20, false), false);
                        return;
                    }
                }
                if (!stage.Active) return;
                IntPtr app = stage.GetForegroundMigratableWindow();
                if (app == IntPtr.Zero) return;
                Rectangle vis = CollabStage.GetVisualBounds(app);
                int sx = Math.Max(20, (stage.StageBounds.Width - Math.Min(vis.Width, stage.StageBounds.Width)) / 2);
                int sy = Math.Max(20, (stage.StageBounds.Height - Math.Min(vis.Height, stage.StageBounds.Height)) / 2);
                Rectangle placed;
                if (stage.MoveWindowToStage(app, sx, sy, out placed))
                    PushStageLayoutIfChanged(true);
            }
            catch (Exception e) { Log.Info("collab push/return hotkey: " + e.Message); }
        }

        public void RecallAllMigratedWindows()
        {
            if (!stage.Active) return;
            stage.RestoreAllWindows();
            PushStageLayoutIfChanged(true);
        }

        public void SwapPeerEdge(bool notifyPeer)
        {
            // VN-04: 统一使用 Opposite(peerEdge)，上下双屏互换时不再错误坍缩为左右布局
            CollabEdge next = CollabEdgeUtil.Opposite(peerEdge);
            ApplyEdgeLocal(next);
            if (notifyPeer)
                EnqueueSend(CollabProtocol.MsgTopologyUpdate, new byte[] { (byte)next }, false);
        }

        void ApplyEdgeLocal(CollabEdge next)
        {
            peerEdge = next;
            if (hooks != null)
            {
                lock (hooks.RouterLock)
                    router.UpdateGeometry(stage.PhysicalBounds, stage.Active ? (Rectangle?)stage.StageBounds : null, peerEdge, stage.PhysicalMonitors);
            }
            else if (router != null)
            {
                router.UpdateGeometry(stage.PhysicalBounds, stage.Active ? (Rectangle?)stage.StageBounds : null, peerEdge, stage.PhysicalMonitors);
            }
            if (barWindow != null) barWindow.UpdateEdge(peerEdge);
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
            Log.Info("collab stop: " + (reason ?? ""));

            // 1) 最先卸载钩子并释放按键，绝对防止鼠标卡死！
            try
            {
                if (hooks != null)
                {
                    hooks.ReleaseAllRemoteForwarded();
                    hooks.Dispose();
                }
            }
            catch (Exception) { }
            hooks = null;
            try { injector.ReleaseAll(); } catch (Exception) { }
            try { dragSampleSignal.Set(); } catch (Exception) { }

            // 2) 先标记视频收发线程进入停止态再关流，避免正常断开产生误导性的 WSACancelBlockingCall 报错日志
            CollabVideoSender vs;
            CollabVideoReceiver vr;
            lock (stageRuntimeLock)
            {
                vs = videoSender;
                videoSender = null;
            }
            vr = videoReceiver;
            videoReceiver = null;
            try { if (vs != null) vs.BeginStop(); } catch (Exception) { }
            try { if (vr != null) vr.BeginStop(); } catch (Exception) { }

            // CA-11: 不在 UI 线程无限阻塞争抢 streamWriteLock；短超时发 Bye 后立刻关流打断阻塞写
            if (ctrlStream != null && Monitor.TryEnter(streamWriteLock, 120))
            {
                try
                {
                    if (ctrlStream.CanTimeout) ctrlStream.WriteTimeout = 300;
                    CollabProtocol.WriteFrame(ctrlStream, CollabProtocol.MsgBye, new byte[0], null);
                }
                catch (Exception) { }
                finally { Monitor.Exit(streamWriteLock); }
            }
            try { if (ctrlStream != null) ctrlStream.Close(); } catch (Exception) { }
            try { if (vidSendStream != null) vidSendStream.Close(); } catch (Exception) { }
            try { if (vidRecvStream != null) vidRecvStream.Close(); } catch (Exception) { }

            try { sendSignal.Set(); } catch (Exception) { }
            try { layoutScanSignal.Set(); } catch (Exception) { }
            try { if (clipSync != null) clipSync.Dispose(); } catch (Exception) { }
            clipSync = null;
            try { if (vs != null) vs.Dispose(); } catch (Exception) { }
            try { if (vr != null) vr.Dispose(); } catch (Exception) { }

            // 3) 关闭代理窗与悬浮条
            try { if (proxyManager != null) proxyManager.Dispose(); } catch (Exception) { }
            proxyManager = null;
            CollabBarWindow bar = barWindow;
            Dispatcher disp = uiDispatcher;
            bool ownDisp = ownUiDispatcher;
            barWindow = null;
            ownUiDispatcher = false;
            if (bar != null && disp != null)
            {
                try
                {
                    if (disp.CheckAccess()) bar.ForceClose();
                    else disp.BeginInvoke((Action)delegate { bar.ForceClose(); });
                }
                catch (Exception) { }
            }
            if (ownDisp && disp != null)
            {
                try { disp.BeginInvokeShutdown(DispatcherPriority.Normal); } catch (Exception) { }
            }

            // 4) 若后台 VDD 初始化线程仍在收尾，稍等片刻再把本机舞台窗口安全搬回物理主屏并关闭 VDD！
            Thread sit = stageInitThread;
            if (sit != null && sit.IsAlive && sit != Thread.CurrentThread)
            {
                try { sit.Join(3000); } catch (Exception) { }
            }
            try { stage.Dispose(); } catch (Exception) { }

            Action<string> cb = Closed;
            Closed = null;
            if (cb != null) { try { cb(reason ?? "已断开"); } catch (Exception) { } }
        }

        public void Dispose()
        {
            Stop("已关闭");
            try { sendSignal.Dispose(); } catch (Exception) { }
            try { layoutScanSignal.Dispose(); } catch (Exception) { }
            try { dragSampleSignal.Dispose(); } catch (Exception) { }
            try { stageInitDone.Dispose(); } catch (Exception) { }
        }
    }
}
