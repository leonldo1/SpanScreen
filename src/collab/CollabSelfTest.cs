using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 多屏协同单机自动化自检（SpanScreen.exe --collab-selftest）：
    /// 1) 协议编解码往返校验
    /// 2) 双向 KVM 边缘穿越、隐藏 VDD 舞台屏障与防抖动冷却
    /// 3) Electron 自绘标题栏拖窗启发式识别（区分拖拽与缩放）
    /// 4) 真实 WPF 悬浮代理窗 + 无焦点弹窗裁切像素精确校验 + 本地中文 IME 提交校验
    /// 5) 全双工双端 CollabSession 联调（剪贴板/窗口布局/方位同步/优雅退出）
    /// 6) 顶部悬浮控制条 CollabBarWindow 布局与关闭校验
    /// </summary>
    internal static class CollabSelfTest
    {
        public static int Run(string reportPath = null)
        {
            List<string> lines = new List<string>();
            bool allOk = true;

            allOk &= RunCase("protocol_roundtrip", TestProtocolRoundtrip, lines);
            allOk &= RunCase("kvm_edge_router", TestKvmEdgeRouter, lines);
            allOk &= RunCase("electron_drag_tracker", TestElectronDragTracker, lines);
            allOk &= RunCase("proxy_crop_and_ime_wpf", TestProxyCropAndIme, lines);
            allOk &= RunCase("full_duplex_sessions", TestFullDuplexSessions, lines);
            allOk &= RunCase("top_bottom_swap_and_codec_bounds", TestTopBottomSwapAndBounds, lines);
            allOk &= RunCase("collab_hub_pairing_and_consent", TestCollabHubPairingAndConsent, lines);
            allOk &= RunCase("collab_bar_ui", TestCollabBarUi, lines);
            allOk &= RunCase("stage_window_filter", TestStageWindowFilter, lines);
            allOk &= RunCase("raw_mouse_and_maximized_drag", TestRawMouseAndMaximizedDrag, lines);
            allOk &= RunCase("popup_dpi_boost_and_flags", TestPopupDpiBoostAndFlags, lines);

            lines.Add(allOk ? "COLLAB_SELFTEST_OK" : "COLLAB_SELFTEST_FAIL");
            WriteReport(lines, reportPath);
            return allOk ? 0 : 1;
        }

        static bool RunCase(string name, Func<string> fn, List<string> lines)
        {
            try
            {
                string err = fn();
                if (err == null)
                {
                    lines.Add("PASS " + name);
                    return true;
                }
                lines.Add("FAIL " + name + ": " + err);
                return false;
            }
            catch (Exception e)
            {
                lines.Add("FAIL " + name + ": " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        static string TestProtocolRoundtrip()
        {
            CollabHello h = new CollabHello();
            h.SessionId = CollabProtocol.NewSessionId();
            h.HostName = "PC-A-工作站";
            h.ScreenW = 2560; h.ScreenH = 1440; h.DpiPct = 150;
            h.WorkX = 0; h.WorkY = 0; h.WorkW = 2560; h.WorkH = 1400;
            h.PeerSide = CollabEdge.Right;
            h.VddReady = true; h.CanVideo = true;
            CollabHello h2 = CollabHello.Decode(h.Encode());
            if (h2.SessionId != h.SessionId || h2.HostName != h.HostName ||
                h2.ScreenW != 2560 || h2.DpiPct != 150 || h2.PeerSide != CollabEdge.Right || !h2.VddReady)
                return "Hello mismatch";

            CollabHelloAck a = new CollabHelloAck();
            a.Allow = true; a.HostName = "PC-B-飞书机"; a.ScreenW = 1920; a.ScreenH = 1080; a.DpiPct = 100;
            CollabHelloAck a2 = CollabHelloAck.Decode(a.Encode());
            if (!a2.Allow || a2.HostName != a.HostName || a2.ScreenW != 1920)
                return "HelloAck mismatch";

            StageLayoutMsg l = new StageLayoutMsg();
            l.StageW = 1920; l.StageH = 1080;
            StageWindowInfo w1 = new StageWindowInfo();
            w1.Hwnd = 0x12345678UL; w1.X = 100; w1.Y = 50; w1.W = 800; w1.H = 600;
            w1.Flags = CollabProtocol.WinFlagActive; w1.ZOrder = 0; w1.Title = "WorkBuddy AI";
            StageWindowInfo w2 = new StageWindowInfo();
            w2.Hwnd = 0x12349999UL; w2.X = 220; w2.Y = 180; w2.W = 160; w2.H = 220;
            w2.Flags = CollabProtocol.WinFlagPopup | CollabProtocol.WinFlagTopmost;
            w2.OwnerHwnd = w1.Hwnd; w2.ZOrder = 1; w2.Title = "";
            l.Windows.Add(w1); l.Windows.Add(w2);

            StageLayoutMsg l2 = StageLayoutMsg.Decode(l.Encode());
            if (l2.Windows.Count != 2 || l2.Windows[0].Title != "WorkBuddy AI" ||
                !l2.Windows[1].IsPopup || l2.Windows[1].OwnerHwnd != w1.Hwnd)
                return "StageLayout mismatch";

            byte[] pt = CollabCodec.EncodeProxyText(0xABCUL, "你好飞书WorkBuddy");
            ulong rh; string rt;
            CollabCodec.DecodeProxyText(pt, out rh, out rt);
            if (rh != 0xABCUL || rt != "你好飞书WorkBuddy") return "ProxyText mismatch";

            byte[] ke = CollabCodec.EncodeKvmEnter(CollabEdge.Right, 0.42f, true, 0x88UL, 120, 18);
            CollabEdge ed; float np; bool car; ulong chw; int gx, gy;
            CollabCodec.DecodeKvmEnter(ke, out ed, out np, out car, out chw, out gx, out gy);
            if (ed != CollabEdge.Right || Math.Abs(np - 0.42f) > 0.001f || !car || chw != 0x88UL || gx != 120 || gy != 18)
                return "KvmEnter mismatch";

            byte[] wr = CollabCodec.EncodeWindowReturn(0x88UL, CollabEdge.Left, 0.3f, 80, 14, true);
            ulong rhw; CollabEdge red; float rnp; int rgx, rgy; bool rmd;
            CollabCodec.DecodeWindowReturn(wr, out rhw, out red, out rnp, out rgx, out rgy, out rmd);
            if (rhw != 0x88UL || red != CollabEdge.Left || !rmd || rgx != 80)
                return "WindowReturn mismatch";

            return null;
        }

        static string TestKvmEdgeRouter()
        {
            Rectangle phys = new Rectangle(0, 0, 1920, 1080);
            Rectangle vdd = new Rectangle(1920, 0, 1920, 1080);
            KvmEdgeRouter r = new KvmEdgeRouter(phys, CollabEdge.Right);
            r.UpdateGeometry(phys, vdd, CollabEdge.Right);

            long t0 = DateTime.UtcNow.Ticks;
            KvmEdgeRouter.LocalMouseResult res1 = r.OnPhysicalMouseMove(500, 400, t0);
            if (res1.Decision != KvmEdgeRouter.LocalMouseDecision.PassThrough)
                return "normal move should pass through";

            // 1) 非穿越方向（PeerEdge=Left）或远端注入落入隐藏 VDD → 必须被夹回物理屏
            r.UpdateGeometry(phys, vdd, CollabEdge.Left);
            KvmEdgeRouter.LocalMouseResult resVddLeft = r.OnPhysicalMouseMove(2300, 400, t0);
            if (resVddLeft.Decision != KvmEdgeRouter.LocalMouseDecision.ClampToPhysical ||
                !phys.Contains(resVddLeft.ClampedPoint))
                return "hidden VDD barrier failed (non-crossing side)";

            r.UpdateGeometry(phys, vdd, CollabEdge.Right);
            r.CursorInVddByRemoteInject = true;
            KvmEdgeRouter.LocalMouseResult resVddInject = r.OnPhysicalMouseMove(2300, 400, t0);
            if (resVddInject.Decision != KvmEdgeRouter.LocalMouseDecision.ClampToPhysical ||
                !phys.Contains(resVddInject.ClampedPoint))
                return "hidden VDD barrier failed (remote inject)";

            // 2) CA-06: 沿 PeerEdge=Right 快速越界滑入隐藏 VDD（x=2300）→ 必须穿越到对端而非被 VDD 拦截
            KvmEdgeRouter.LocalMouseResult resCross = r.OnPhysicalMouseMove(2300, 540, t0);
            if (resCross.Decision != KvmEdgeRouter.LocalMouseDecision.CrossOutToPeer || !r.RemoteActive)
                return "edge cross failed (fast overshoot into VDD)";

            // 远端模式下的相对位移
            KvmEdgeRouter.LocalMouseResult resDelta = r.OnPhysicalMouseMove(r.ParkPoint.X + 15, r.ParkPoint.Y - 9, t0);
            if (resDelta.Decision != KvmEdgeRouter.LocalMouseDecision.ForwardDeltaToPeer ||
                resDelta.Dx != 15 || resDelta.Dy != -9)
                return "delta forward failed";

            // 从对端返回，检查 3px 内缩落点 + 140ms 防反弹冷却
            Point back = r.OnReturnFromPeer(CollabEdge.Left, 0.5f, t0);
            if (r.RemoteActive || back.X != 1916)
                return "return entry point wrong: " + back;
            KvmEdgeRouter.LocalMouseResult bounce = r.OnPhysicalMouseMove(1919, 540, t0 + TimeSpan.FromMilliseconds(40).Ticks);
            if (bounce.Decision == KvmEdgeRouter.LocalMouseDecision.CrossOutToPeer)
                return "cooldown did not suppress edge bounce";

            // 对端鼠标控制我们，然后划回右边界退出
            Point pIn = r.OnPeerEnter(CollabEdge.Left, 0.25f);
            if (!r.PeerControllingUs || pIn.X != 1916)
                return "peer enter wrong: " + pIn;
            int nx, ny; float ln;
            bool stay1 = r.OnPeerMouseDelta(-50, 10, out nx, out ny, out ln);
            if (!stay1 || nx != 1866) return "peer move inside failed";
            bool stay2 = r.OnPeerMouseDelta(80, 0, out nx, out ny, out ln);
            if (stay2 || r.PeerControllingUs) return "peer leave failed";

            return null;
        }

        static string TestElectronDragTracker()
        {
            WindowDragTracker tr = new WindowDragTracker();
            ulong hwnd = 0x55AAUL;

            // 模拟 Electron 无边框窗（飞书/WorkBuddy）拖动 3 帧
            tr.UpdateSample(true, 300, 120, hwnd, new Rectangle(200, 100, 900, 650));
            tr.UpdateSample(true, 312, 122, hwnd, new Rectangle(212, 102, 900, 650));
            tr.UpdateSample(true, 330, 125, hwnd, new Rectangle(230, 105, 900, 650));
            if (!tr.IsDragging || tr.DraggedHwnd != hwnd || tr.GrabOffsetX != 100 || tr.GrabOffsetY != 20)
                return "electron drag not detected accurately";

            // 松开左键应清空
            tr.UpdateSample(false, 330, 125, hwnd, new Rectangle(230, 105, 900, 650));
            if (tr.IsDragging) return "did not reset on mouse up";

            // 模拟拖拽边框缩放窗口（宽高变化）→ 绝不能误判为拖窗迁移
            tr.UpdateSample(true, 1100, 400, hwnd, new Rectangle(200, 100, 900, 650));
            tr.UpdateSample(true, 1120, 400, hwnd, new Rectangle(200, 100, 920, 650));
            tr.UpdateSample(true, 1140, 400, hwnd, new Rectangle(200, 100, 940, 650));
            if (tr.IsDragging) return "resize falsely detected as drag";

            return null;
        }

        static string TestProxyCropAndIme()
        {
            string err = null;
            ManualResetEvent done = new ManualResetEvent(false);
            Thread t = new Thread(delegate()
            {
                CollabProxyManager mgr = null;
                try
                {
                    // 构造 640×480 合成舞台帧：主窗区域蓝(B=220,G=120,R=40)，弹窗区域绿(B=50,G=210,R=80)
                    int w = 640, h = 480, stride = w * 4;
                    byte[] bgra = new byte[stride * h];
                    FillRect(bgra, stride, 40, 30, 200, 150, 220, 120, 40);
                    FillRect(bgra, stride, 100, 80, 90, 70, 50, 210, 80);

                    CollabFrameStore store = new CollabFrameStore();
                    store.PublishBgra(bgra, w, h, stride);

                    string gotText = null;
                    ulong gotTextHwnd = 0;

                    mgr = new CollabProxyManager(
                        Dispatcher.CurrentDispatcher,
                        store,
                        "测试对端",
                        delegate { },
                        delegate { },
                        delegate(ulong hw, string txt) { gotTextHwnd = hw; gotText = txt; },
                        delegate { },
                        delegate { },
                        delegate { },
                        delegate { return new Rectangle(0, 0, 1920, 1080); },
                        delegate { return CollabEdge.Right; });

                    StageLayoutMsg layout = new StageLayoutMsg();
                    layout.StageW = w; layout.StageH = h;
                    StageWindowInfo mainWin = new StageWindowInfo();
                    mainWin.Hwnd = 0x1001UL; mainWin.X = 40; mainWin.Y = 30; mainWin.W = 200; mainWin.H = 150;
                    mainWin.Title = "飞书测试窗";
                    StageWindowInfo popWin = new StageWindowInfo();
                    popWin.Hwnd = 0x1002UL; popWin.X = 100; popWin.Y = 80; popWin.W = 90; popWin.H = 70;
                    popWin.Flags = CollabProtocol.WinFlagPopup | CollabProtocol.WinFlagTopmost;
                    layout.Windows.Add(mainWin);
                    layout.Windows.Add(popWin);

                    mgr.ApplyLayoutUi(layout);
                    if (mgr.ProxyCount != 2) { err = "expected 2 proxies got " + mgr.ProxyCount; return; }

                    CollabProxyWindow pMain = mgr.DebugGetProxy(0x1001UL);
                    CollabProxyWindow pPop = mgr.DebugGetProxy(0x1002UL);
                    if (pMain == null || pPop == null) { err = "missing proxy instance"; return; }
                    if (!pMain.ShowInTaskbar || pPop.ShowInTaskbar || !pPop.Topmost)
                    { err = "taskbar/topmost flags wrong"; return; }

                    // 验证主窗与弹窗从共享帧裁切出的像素精确一致
                    byte b1, g1, r1;
                    if (!pMain.DebugReadBitmapPixel(10, 10, out b1, out g1, out r1) ||
                        b1 != 220 || g1 != 120 || r1 != 40)
                    { err = string.Format("main crop pixel mismatch ({0},{1},{2})", b1, g1, r1); return; }

                    byte b2, g2, r2;
                    if (!pPop.DebugReadBitmapPixel(10, 10, out b2, out g2, out r2) ||
                        b2 != 50 || g2 != 210 || r2 != 80)
                    { err = string.Format("popup crop pixel mismatch ({0},{1},{2})", b2, g2, r2); return; }

                    // 验证本地 IME 过滤规则：普通字母不走 VK（避免双字符），快捷键与控制键走 VK
                    if (CollabProxyWindow.ShouldForwardAsVirtualKey(Key.A, false, false, false))
                    { err = "plain printable key should go through IME TextInput"; return; }
                    if (!CollabProxyWindow.ShouldForwardAsVirtualKey(Key.C, true, false, false) ||
                        !CollabProxyWindow.ShouldForwardAsVirtualKey(Key.Return, false, false, false))
                    { err = "shortcut/control key must forward as VK"; return; }

                    pMain.DebugSimulateImeCommit("你好飞书");
                    if (gotTextHwnd != 0x1001UL || gotText != "你好飞书")
                    { err = "IME commit callback failed"; return; }

                    mgr.CloseAll();
                    if (mgr.ProxyCount != 0) { err = "CloseAll leaked proxies"; return; }
                }
                catch (Exception e)
                {
                    err = e.ToString();
                }
                finally
                {
                    if (mgr != null) { try { mgr.Dispose(); } catch (Exception) { } }
                    done.Set();
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            if (!done.WaitOne(10000)) return "WPF proxy test timed out";
            return err;
        }

        static string TestFullDuplexSessions()
        {
            DuplexMemoryStream streamA, streamB;
            DuplexMemoryStream.CreatePair(out streamA, out streamB);

            ManualResetEvent closedA = new ManualResetEvent(false);
            ManualResetEvent closedB = new ManualResetEvent(false);

            CollabSession sa = new CollabSession(streamA, null, null, "PC-B", 1920, 1080, 100,
                CollabEdge.Right, null, true, false, false, false, false);
            CollabSession sb = new CollabSession(streamB, null, null, "PC-A", 1920, 1080, 100,
                CollabEdge.Left, null, true, false, false, false, false);
            sa.Closed += delegate { closedA.Set(); };
            sb.Closed += delegate { closedB.Set(); };

            try
            {
                sa.Start();
                sb.Start();

                // 1) A → B 剪贴板文本
                sa.EnqueueSend(CollabProtocol.MsgClipText, Encoding.UTF8.GetBytes("双机协同测试文本"), false);

                // 2) B → A 舞台窗口布局（B 的飞书）
                StageLayoutMsg l = new StageLayoutMsg();
                l.StageW = 1920; l.StageH = 1080;
                StageWindowInfo feishu = new StageWindowInfo();
                feishu.Hwnd = 0x7777UL; feishu.X = 50; feishu.Y = 60; feishu.W = 1000; feishu.H = 700;
                feishu.Title = "飞书";
                l.Windows.Add(feishu);
                sb.EnqueueSend(CollabProtocol.MsgStageLayout, l.Encode(), false);

                // 3) A 切换屏幕方位 Right → Left，验证 B 自动同步为 Right
                sa.SwapPeerEdge(true);

                DateTime deadline = DateTime.UtcNow.AddSeconds(4);
                while (DateTime.UtcNow < deadline)
                {
                    if (sb.LastReceivedClipText == "双机协同测试文本" &&
                        sa.LastReceivedLayout != null &&
                        sa.LastReceivedLayout.Windows.Count == 1 &&
                        sa.LastReceivedLayout.Windows[0].Title == "飞书" &&
                        sb.PeerEdge == CollabEdge.Right)
                        break;
                    Thread.Sleep(25);
                }

                if (sb.LastReceivedClipText != "双机协同测试文本")
                    return "clip delivery failed: " + (sb.LastReceivedClipText ?? "<null>");
                if (sa.LastReceivedLayout == null || sa.LastReceivedLayout.Windows.Count != 1 ||
                    sa.LastReceivedLayout.Windows[0].Title != "飞书")
                    return "stage layout delivery failed";
                if (sb.PeerEdge != CollabEdge.Right)
                    return "topology sync failed: expected Right got " + sb.PeerEdge;

                sa.Stop("test done");
                if (!closedA.WaitOne(3000) || !closedB.WaitOne(3000))
                    return "graceful bye shutdown timed out";
                return null;
            }
            finally
            {
                try { sa.Dispose(); } catch (Exception) { }
                try { sb.Dispose(); } catch (Exception) { }
                try { closedA.Dispose(); } catch (Exception) { }
                try { closedB.Dispose(); } catch (Exception) { }
            }
        }

        static string TestTopBottomSwapAndBounds()
        {
            // 1) VN-04: Top/Bottom 上下协同切换方位必须翻转成 Bottom/Top，绝不能坍缩为 Left/Right
            DuplexMemoryStream streamA, streamB;
            DuplexMemoryStream.CreatePair(out streamA, out streamB);
            CollabSession sa = new CollabSession(streamA, null, null, "PC-B", 1920, 1080, 100,
                CollabEdge.Top, null, true, false, false, false, false);
            CollabSession sb = new CollabSession(streamB, null, null, "PC-A", 1920, 1080, 100,
                CollabEdge.Bottom, null, true, false, false, false, false);
            try
            {
                sa.Start();
                sb.Start();
                sa.SwapPeerEdge(true);
                DateTime deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && (sa.PeerEdge != CollabEdge.Bottom || sb.PeerEdge != CollabEdge.Top))
                    Thread.Sleep(25);
                if (sa.PeerEdge != CollabEdge.Bottom || sb.PeerEdge != CollabEdge.Top)
                    return "Top/Bottom swap collapsed: A=" + sa.PeerEdge + " B=" + sb.PeerEdge;
                sa.Stop("done");
            }
            finally
            {
                try { sa.Dispose(); } catch (Exception) { }
                try { sb.Dispose(); } catch (Exception) { }
            }

            // 2) CA-19: CollabCodec 定长解码必须拦截过短负载
            bool threw = false;
            try
            {
                ulong hw; byte act; int sx, sy, wd;
                CollabCodec.DecodeProxyMouse(new byte[3], out hw, out sx, out sy, out act, out wd);
            }
            catch (InvalidDataException) { threw = true; }
            if (!threw) return "DecodeProxyMouse did not reject truncated payload";

            return null;
        }

        static string TestCollabHubPairingAndConsent()
        {
            // 1) 验证拒绝分支：CollabConsent.DebugOverride = false 时返回 Allow=false
            CollabHub hub = new CollabHub();
            hub.HeadlessForTest = true;
            CollabConsent.DebugOverride = false;
            try
            {
                // 验证 CollabConsent.Allow 读取覆盖值
                if (CollabConsent.Allow) return "consent override false failed";
                CollabConsent.DebugOverride = true;
                if (!CollabConsent.Allow) return "consent override true failed";

                // 2) 验证 3 通道（ctrl + vid-ab + vid-ba）按 sessionId 配对与优雅结束
                DuplexMemoryStream cClient, cServer;
                DuplexMemoryStream abClient, abServer;
                DuplexMemoryStream baClient, baServer;
                DuplexMemoryStream.CreatePair(out cClient, out cServer);
                DuplexMemoryStream.CreatePair(out abClient, out abServer);
                DuplexMemoryStream.CreatePair(out baClient, out baServer);

                ManualResetEvent hubExited = new ManualResetEvent(false);
                ManualResetEvent abExited = new ManualResetEvent(false);
                ManualResetEvent baExited = new ManualResetEvent(false);

                Thread tCtrl = new Thread(delegate()
                {
                    try { hub.HandleControl(cServer); }
                    finally { try { cServer.Close(); } catch (Exception) { } hubExited.Set(); }
                });
                tCtrl.IsBackground = true;
                tCtrl.Start();

                string sid = CollabProtocol.NewSessionId();
                CollabHello hello = new CollabHello();
                hello.SessionId = sid;
                hello.HostName = "PC-A-Test";
                hello.ScreenW = 1920; hello.ScreenH = 1080; hello.DpiPct = 100;
                hello.PeerSide = CollabEdge.Right;
                hello.CanVideo = true;
                CollabProtocol.WriteFrame(cClient, CollabProtocol.MsgHello, hello.Encode(), null);

                byte ackType;
                byte[] ackPayload;
                if (!CollabProtocol.ReadFrame(cClient, out ackType, out ackPayload) ||
                    ackType != CollabProtocol.MsgHelloAck)
                    return "hub did not send HelloAck";
                CollabHelloAck ack = CollabHelloAck.Decode(ackPayload);
                if (!ack.Allow) return "hub rejected allowed session: " + ack.Reason;

                byte[] sidBytes = Encoding.ASCII.GetBytes(sid);
                abClient.Write(sidBytes, 0, sidBytes.Length);
                baClient.Write(sidBytes, 0, sidBytes.Length);

                Thread tAb = new Thread(delegate()
                {
                    try { hub.HandleVideoStream(abServer, true); }
                    finally { abExited.Set(); }
                });
                Thread tBa = new Thread(delegate()
                {
                    try { hub.HandleVideoStream(baServer, false); }
                    finally { baExited.Set(); }
                });
                tAb.IsBackground = true; tBa.IsBackground = true;
                tAb.Start(); tBa.Start();

                // 等待 Hub 会话就绪后发一条剪贴板消息并校验送达
                DateTime deadline = DateTime.UtcNow.AddSeconds(4);
                while (DateTime.UtcNow < deadline && (hub.ActiveSession == null || !hub.ActiveSession.Active))
                    Thread.Sleep(25);
                if (hub.ActiveSession == null) return "hub ActiveSession did not start";
                if (hub.ActiveSession.PeerEdge != CollabEdge.Left)
                    return "hub peer edge not mirrored to Left: " + hub.ActiveSession.PeerEdge;

                CollabProtocol.WriteFrame(cClient, CollabProtocol.MsgClipText,
                    Encoding.UTF8.GetBytes("Hub配对验证成功"), null);
                deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && hub.ActiveSession != null &&
                       hub.ActiveSession.LastReceivedClipText != "Hub配对验证成功")
                    Thread.Sleep(25);
                if (hub.ActiveSession == null || hub.ActiveSession.LastReceivedClipText != "Hub配对验证成功")
                    return "hub did not receive clip frame";

                // 发 Bye 并验证控制流 + 两条视频流全部干净退出（无泄露）
                CollabProtocol.WriteFrame(cClient, CollabProtocol.MsgBye, new byte[0], null);
                if (!hubExited.WaitOne(4000) || !abExited.WaitOne(4000) || !baExited.WaitOne(4000))
                    return "hub streams did not exit cleanly after Bye";

                cClient.Close(); abClient.Close(); baClient.Close();
                return null;
            }
            finally
            {
                CollabConsent.DebugOverride = null;
                try { hub.StopAll(); } catch (Exception) { }
            }
        }

        static string TestCollabBarUi()
        {
            string err = null;
            ManualResetEvent done = new ManualResetEvent(false);
            Thread t = new Thread(delegate()
            {
                try
                {
                    CollabBarWindow bar = new CollabBarWindow("测试主机-B", CollabEdge.Right, true);
                    bar.Show();
                    bar.UpdateLayout();
                    bar.UpdateEdge(CollabEdge.Left);
                    bar.UpdateStageReady(false, "fallback");
                    bar.ForceClose();
                }
                catch (Exception e) { err = e.ToString(); }
                finally { done.Set(); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            if (!done.WaitOne(8000)) return "bar UI test timed out";
            return err;
        }

        static string TestStageWindowFilter()
        {
            // 1) 企业屏幕水印/鼠标穿透浮层（如 winrdlv3 TFollowDesktopClass: ex=0x800A8, st=0x9C000000）绝不可收录
            if (CollabStage.ShouldIncludeStageWindow(false, false, 0x9C000000u, 0x000800A8u, "TFollowDesktopClass"))
                return "transparent watermark overlay falsely included";
            if (CollabStage.ShouldIncludeStageWindow(false, true, 0x96000000u, 0x00080020u, "Overlay"))
                return "WS_EX_TRANSPARENT overlay of tracked pid falsely included";

            // 2) 未迁入进程的任意第三方弹窗/覆盖窗绝不可收录
            if (CollabStage.ShouldIncludeStageWindow(false, false, 0x96000000u, 0x00000080u, "RandomPopup"))
                return "untracked third-party popup falsely included";

            // 3) Shell 窗口绝不可收录
            if (CollabStage.ShouldIncludeStageWindow(true, true, 0x10000000u, 0u, "Progman"))
                return "shell class falsely included";

            // 4) 同进程被禁用的辅助浮层不收录，但被模态框暂时禁用的已迁入主窗应保留
            if (CollabStage.ShouldIncludeStageWindow(false, true, 0x98000000u, 0x00000080u, "DisabledHelper"))
                return "untracked disabled popup falsely included";
            if (!CollabStage.ShouldIncludeStageWindow(true, true, 0x1C000000u, 0x00000100u, "Chrome_WidgetWin_1"))
                return "tracked main window disabled by modal dialog should remain included";

            // 5) 正常迁入应用及其右键菜单/弹窗应收录
            if (!CollabStage.ShouldIncludeStageWindow(true, true, 0x14CF0000u, 0x00000100u, "Notepad"))
                return "tracked normal window rejected";
            if (!CollabStage.ShouldIncludeStageWindow(false, true, 0x96000000u, 0x00000088u, "#32768"))
                return "tracked pid context menu rejected";

            return null;
        }

        static string TestRawMouseAndMaximizedDrag()
        {
            // 1) 64 位 RAWINPUT 相对鼠标位移解析
            byte[] buf64 = new byte[48];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)0), 0, buf64, 0, 4);      // RIM_TYPEMOUSE
            Buffer.BlockCopy(BitConverter.GetBytes((long)0x1234), 0, buf64, 8, 8); // hDevice != 0
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)0), 0, buf64, 24, 2);   // MOUSE_MOVE_RELATIVE
            Buffer.BlockCopy(BitConverter.GetBytes(-14), 0, buf64, 24 + 12, 4);    // lLastX
            Buffer.BlockCopy(BitConverter.GetBytes(27), 0, buf64, 24 + 16, 4);     // lLastY
            int dx, dy; bool hasDev;
            if (!CollabKvmHooks.TryParseRawMouseDelta(buf64, 48, 24, 8, out dx, out dy, out hasDev) ||
                dx != -14 || dy != 27 || !hasDev)
                return string.Format("raw64 parse failed dx={0} dy={1} dev={2}", dx, dy, hasDev);

            // 2) SendInput(MOUSEEVENTF_ABSOLUTE) 必须被拒绝，防舞台注入回环
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)1), 0, buf64, 24, 2);   // MOUSE_MOVE_ABSOLUTE
            if (CollabKvmHooks.TryParseRawMouseDelta(buf64, 48, 24, 8, out dx, out dy, out hasDev))
                return "absolute raw mouse event was not filtered";

            // 3) 32 位 RAWINPUT 偏移校验
            byte[] buf32 = new byte[40];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)0), 0, buf32, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((int)0), 0, buf32, 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)0), 0, buf32, 16, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(8), 0, buf32, 16 + 12, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(-3), 0, buf32, 16 + 16, 4);
            if (!CollabKvmHooks.TryParseRawMouseDelta(buf32, 40, 16, 4, out dx, out dy, out hasDev) ||
                dx != 8 || dy != -3 || hasDev)
                return string.Format("raw32 parse failed dx={0} dy={1} dev={2}", dx, dy, hasDev);

            // 4) 最大化窗口拉脱还原后继续拖动应能识别，同时持续缩放仍拒绝
            WindowDragTracker tr = new WindowDragTracker();
            ulong hw = 0x8899UL;
            tr.UpdateSample(true, 600, 15, hw, new Rectangle(0, 0, 1920, 1040));
            tr.UpdateSample(true, 620, 40, hw, new Rectangle(220, 25, 900, 650)); // 还原为 900x650
            tr.UpdateSample(true, 636, 44, hw, new Rectangle(236, 29, 900, 650));
            tr.UpdateSample(true, 652, 48, hw, new Rectangle(252, 33, 900, 650));
            if (!tr.IsDragging || tr.DraggedHwnd != hw)
                return "maximized window drag after restore was not detected";

            // 5) KvmEdgeRouter.SetPeerCursorPos 边界夹持校验
            KvmEdgeRouter router = new KvmEdgeRouter(new Rectangle(0, 0, 2160, 1440), CollabEdge.Left);
            router.SetPeerCursorPos(500, 300);
            if (router.PeerCursorX != 500 || router.PeerCursorY != 300)
                return "SetPeerCursorPos mismatch";
            router.SetPeerCursorPos(9999, -50);
            if (router.PeerCursorX != 2159 || router.PeerCursorY != 0)
                return "SetPeerCursorPos clamp failed";

            return null;
        }

        static string TestPopupDpiBoostAndFlags()
        {
            // 1) 100% 主机 + 200% 舞台下，Win32 #32770 通用文件框标题栏仅 ~31px（未随舞台缩放）→ 应补偿 200%
            int b1 = CollabStage.ComputePopupDpiBoostPct(true, "#32770", 200, 100, 200, 31);
            if (b1 != 200) return "expected 200% boost for unscaled #32770 got " + b1;

            // 2) 若对话框已经按 200% 原生缩放（标题栏 ~62px），绝不可双重放大
            int b2 = CollabStage.ComputePopupDpiBoostPct(true, "#32770", 200, 100, 200, 62);
            if (b2 != 0) return "already scaled #32770 should not boost, got " + b2;

            // 3) 窗体实际 DPI 低于舞台 DPI（winDpi=100, stageDpi=200）→ 应补偿 200%
            int b3 = CollabStage.ComputePopupDpiBoostPct(true, "Chrome_WidgetWin_1", 200, 100, 100, 0);
            if (b3 != 200) return "low winDpi popup should boost 200%, got " + b3;

            // 4) 非弹窗或 100% 舞台不补偿
            if (CollabStage.ComputePopupDpiBoostPct(false, "#32770", 200, 100, 100, 31) != 0)
                return "non-popup should never boost";
            if (CollabStage.ComputePopupDpiBoostPct(true, "#32770", 100, 100, 100, 31) != 0)
                return "100% stage should never boost";

            // 5) StageWindowInfo.Flags 高位编码 DpiBoostPct 往返校验，不破坏低位标志
            StageLayoutMsg layout = new StageLayoutMsg();
            layout.StageW = 2160; layout.StageH = 1440;
            StageWindowInfo dlg = new StageWindowInfo();
            dlg.Hwnd = 0x2233UL; dlg.X = 300; dlg.Y = 200; dlg.W = 600; dlg.H = 420;
            dlg.Flags = CollabProtocol.WinFlagPopup | CollabProtocol.WinFlagTopmost | ((200u & 0xFFu) << CollabProtocol.WinFlagDpiBoostShift);
            dlg.Title = "选择文件夹";
            layout.Windows.Add(dlg);

            StageLayoutMsg decoded = StageLayoutMsg.Decode(layout.Encode());
            if (decoded.Windows.Count != 1) return "decoded window count mismatch";
            StageWindowInfo d0 = decoded.Windows[0];
            if (!d0.IsPopup || !d0.IsTopmost || d0.DpiBoostPct != 200)
                return string.Format("decoded flags/boost mismatch popup={0} top={1} boost={2}",
                    d0.IsPopup, d0.IsTopmost, d0.DpiBoostPct);

            return null;
        }

        static void FillRect(byte[] bgra, int stride, int rx, int ry, int rw, int rh, byte b, byte g, byte r)
        {
            for (int y = ry; y < ry + rh; y++)
            {
                int row = y * stride;
                for (int x = rx; x < rx + rw; x++)
                {
                    int o = row + x * 4;
                    bgra[o] = b; bgra[o + 1] = g; bgra[o + 2] = r; bgra[o + 3] = 255;
                }
            }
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
                    path = Path.Combine(dir, "collab_selftest.txt");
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

        /// <summary>内存全双工流对（供单机无网络沙盒内端到端验证 CollabSession）。</summary>
        sealed class DuplexMemoryStream : Stream
        {
            sealed class BytePipe
            {
                readonly object lk = new object();
                readonly Queue<byte> q = new Queue<byte>();
                bool closed;

                public void Write(byte[] buf, int off, int count)
                {
                    lock (lk)
                    {
                        if (closed) throw new IOException("pipe closed");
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

                public void Close()
                {
                    lock (lk) { closed = true; Monitor.PulseAll(lk); }
                }
            }

            readonly BytePipe rx;
            readonly BytePipe tx;

            DuplexMemoryStream(BytePipe readPipe, BytePipe writePipe)
            {
                rx = readPipe;
                tx = writePipe;
            }

            public static void CreatePair(out DuplexMemoryStream a, out DuplexMemoryStream b)
            {
                BytePipe ab = new BytePipe();
                BytePipe ba = new BytePipe();
                a = new DuplexMemoryStream(ba, ab);
                b = new DuplexMemoryStream(ab, ba);
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) { return rx.Read(buffer, offset, count); }
            public override void Write(byte[] buffer, int offset, int count) { tx.Write(buffer, offset, count); }
            public override void Close()
            {
                tx.Close();
                rx.Close();
                base.Close();
            }
        }
    }
}
