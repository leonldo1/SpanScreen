using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 服务模式运行时：以 SYSTEM 身份运行 15900 TLS 网关，
    /// 转发看屏到 TightVNC 服务（127.0.0.1:端口+10），并提供 SASS 通道。
    /// 聊天/剪贴板需要用户会话助手（后续版本）。
    /// </summary>
    internal sealed class ServiceRuntime
    {
        readonly TlsTunnelServer tunnel = new TlsTunnelServer();
        readonly ManualResetEvent expiryStop = new ManualResetEvent(false);
        Thread expiryThread;
        public int Port { get; private set; }
        /// <summary>会话状态缺失/过期：服务应正常停止（exit 0），不能触发 SCM 失败重启。</summary>
        public bool Refused { get; private set; }
        /// <summary>24 小时到期：由 ServiceRuntime 清理完现场后触发，宿主据此正常停止服务。</summary>
        public event Action Expired;

        public void Start(Action<int> stage)
        {
            Directory.CreateDirectory(ServicePaths.DataDir);
            ServicePaths.EnsureLogDir();
            Log.Init(ServicePaths.ServiceLog);
            CrashDump.Init(ServicePaths.DataDir);

            // 跨重启恢复的前提：assist.state 存在且未过期。
            // 缺失/过期就拒绝提供服务（SCM 记录启动失败），避免"过期后还一直监听"。
            AssistState.State state = AssistState.LoadValid();
            if (state == null)
            {
                // 正常停止（exit 0）而不是抛异常：抛异常会被 SCM 当成启动失败，
                // 触发 5s/30s/60s 恢复动作反复拉起、刷错误日志。
                Log.Info("assist state missing or expired, service stops (no auto-restart)");
                try { ServiceApi.SetStartManual(ServicePaths.TunnelServiceName); } catch (Exception) { }
                // VS-04: 离线到期停服时同样撤销三类免弹窗授权并刷新 HKLM\ConsentRevokedUtc。
                try { DisplayConsent.ClearAllAssistConsents(); } catch (Exception) { }
                Refused = true;
                return;
            }
            Log.Info("assist state ok, expire=" + state.ExpireUtc.ToString("u"));

            Port = RegStore.ReadServicePort();
            if (state.Port != 0 && state.Port != Port)
                Log.Info("assist state port mismatch: state=" + state.Port + " reg=" + Port + " (use reg)");
            if (stage != null) stage(2);
            RegStore.RemoveAgentPassword();
            RegStore.EnsureSasDefaultOnce();
            RegStore.EnsureAgentToken();
            string pw = RegStore.ReadServicePassword();
            if (string.IsNullOrEmpty(pw)) throw new Exception("服务模式密码未配置");
            Log.Info(string.Format("service starting port={0} engine={1} x64={2}",
                Port, Port + 10, Environment.Is64BitOperatingSystem));

            if (stage != null) stage(3);
            EngineExtractor.Ensure(ServicePaths.DataDir);
            // 引擎由服务管理生命周期：保持 Manual，服务启动时拉起，到期/停止时先停它。
            ServiceApi.SetStartManual(ServicePaths.EngineServiceName);
            if (!ServiceApi.IsRunning(ServicePaths.EngineServiceName))
            {
                Log.Info("starting engine service");
                ServiceApi.Start(ServicePaths.EngineServiceName);
                if (!WaitPort(Port + 10, 15000))
                    Log.Info("engine port not ready after 15s (tunnel will still start)");
            }
            if (stage != null) stage(4);
            tunnel.SetPasswordProvider(delegate { return RegStore.ReadServicePassword(); });
            string certError = tunnel.Prepare(ServicePaths.DataDir);
            if (certError != null) throw new Exception(certError);
            // 主界面要显示同一个指纹，用户才能和对方核对
            RegStore.WriteTlsFingerprint(tunnel.Fingerprint, true);
            if (stage != null) stage(5);
            tunnel.Start(Port, Port + 10, ServicePaths.DataDir);
            if (stage != null) stage(6);
            Log.Info("service tunnel running");
            // 上次若引擎崩溃过，crash.dmp 会留在 TightVNC 目录；后台搬到 logs，别拖慢服务启动。
            ThreadPool.QueueUserWorkItem(delegate { CrashDump.AdoptEngineDump(); });

            // 本机控制通道：助手用它查剩余时间、请求停止协助（回环 + 双向 HMAC 校验）。
            // AG-01: 端口被抢占/绑定失败时必须中止服务启动，避免拉起后的 AgentHost 连到仿冒监听者。
            if (!AssistControl.Start(delegate(string cmd)
            {
                if (cmd == "STATUS")
                {
                    AssistState.State st = AssistState.LoadValid();
                    if (st == null) return "ok remaining=0";
                    if (st.Unlimited) return "ok unlimited=1";
                    long remain = (long)(st.ExpireUtc - DateTime.UtcNow).TotalSeconds;
                    return "ok remaining=" + (remain > 0 ? remain : 0);
                }
                if (cmd == "STOP")
                {
                    // 先回包再异步停服：同步 Shutdown 会断开这条连接，助手侧只会看到超时并误报失败。
                    ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(300); Shutdown("user"); });
                    return "ok stopped";
                }
                if (cmd == "EXTEND")
                {
                    long remain;
                    if (!AssistState.ExtendOnce(out remain)) return "err already-extended";
                    return "ok remaining=" + remain;
                }
                return "err unknown";
            }))
            {
                try { tunnel.Stop(); } catch (Exception) { }
                throw new Exception("本机控制通道端口 " + AssistControl.Port + " 绑定失败");
            }

            // 服务启动时若已有用户登录（重启后自动恢复的场景），立即把助手拉到活动会话。
            try { AgentLauncher.Start(AgentLauncher.ResolveSession()); } catch (Exception) { }

            expiryStop.Reset();
            expiryThread = new Thread(ExpiryLoop);
            expiryThread.IsBackground = true;
            expiryThread.Start();
        }

        /// <summary>
        /// 每 60 秒检查一次 assist.state：到期就清状态、停引擎、Tunnel 改回手动，
        /// 然后通知宿主正常停止（exit code 0，不触发 SCM 恢复动作）。
        /// </summary>
        void ExpiryLoop()
        {
            while (!expiryStop.WaitOne(60000))
            {
                if (AssistState.LoadValid() != null)
                {
                    AssistState.Touch();
                    continue;
                }
                Shutdown("expired");
                return;
            }
        }

        int stopping;

        /// <summary>到期或用户点「停止协助」：清现场后通知宿主正常退出。</summary>
        void Shutdown(string reason)
        {
            if (Interlocked.Exchange(ref stopping, 1) != 0) return;
            Log.Info("assist shutdown: " + reason);
            Log.Audit("assist_stop", "reason", reason);
            AssistState.Clear();
            try { DisplayConsent.ClearAllAssistConsents(); } catch (Exception) { }
            try { ServiceApi.Stop(ServicePaths.EngineServiceName); } catch (Exception) { }
            try { ServiceApi.SetStartManual(ServicePaths.TunnelServiceName); } catch (Exception) { }
            try { AgentLauncher.SignalActiveExit(); } catch (Exception) { }
            try { LogonChatLauncher.SignalActiveExit(); } catch (Exception) { }
            try { tunnel.Stop(); } catch (Exception) { }
            Action h = Expired;
            if (h != null) { try { h(); } catch (Exception) { } }
        }

        static bool WaitPort(int port, int ms)
        {
            DateTime end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end)
            {
                try
                {
                    using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                    {
                        IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(300) && c.Connected) return true;
                    }
                }
                catch (Exception) { }
                Thread.Sleep(300);
            }
            return false;
        }

        public void Stop()
        {
            // 注意：SCM 停机（含关机/重启）不清 assist.state，否则重启后无法恢复。
            // 只有到期或用户点「停止协助」才清。
            expiryStop.Set();
            AssistControl.Stop();
            try { AgentLauncher.SignalActiveExit(); } catch (Exception) { }
            try { LogonChatLauncher.SignalActiveExit(); } catch (Exception) { }
            tunnel.Stop();
            Log.Info("service tunnel stopped");
        }
    }

    internal static class ServiceHost
    {
        const int SERVICE_WIN32_OWN_PROCESS = 0x10;
        const int SERVICE_STOPPED = 1;
        const int SERVICE_START_PENDING = 2;
        const int SERVICE_STOP_PENDING = 3;
        const int SERVICE_RUNNING = 4;
        const int SERVICE_ACCEPT_STOP = 1;
        const int SERVICE_ACCEPT_SHUTDOWN = 4;
        const int SERVICE_ACCEPT_SESSIONCHANGE = 0x80;   // 接受掩码（uwControlsAccepted）
        // SCM 传给 Handler 的控制码是 14，不是接受掩码 0x80；写成 0x80 分支永远不会命中。
        const int SERVICE_CONTROL_SESSIONCHANGE = 14;

        [StructLayout(LayoutKind.Sequential)]
        struct SERVICE_STATUS
        {
            public int dwServiceType;
            public int dwCurrentState;
            public int dwControlsAccepted;
            public int dwWin32ExitCode;
            public int dwServiceSpecificExitCode;
            public int dwCheckPoint;
            public int dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SERVICE_TABLE_ENTRY
        {
            public string lpServiceName;
            public IntPtr lpServiceProc;
        }

        delegate void ServiceMainDelegate(int argc, IntPtr argv);
        delegate int HandlerDelegate(int control, int eventType, IntPtr eventData, IntPtr context);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool StartServiceCtrlDispatcherW(IntPtr entries);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerDelegate handler, IntPtr context);
        [DllImport("advapi32.dll")]
        static extern bool SetServiceStatus(IntPtr handle, ref SERVICE_STATUS status);

        static IntPtr statusHandle = IntPtr.Zero;
        static ManualResetEvent stopEvent = new ManualResetEvent(false);
        static ServiceRuntime runtime;
        static ServiceMainDelegate mainDelegate;
        static HandlerDelegate handlerDelegate;

        public static int Run()
        {
            mainDelegate = ServiceMain;
            handlerDelegate = Handler;
            IntPtr fn = Marshal.GetFunctionPointerForDelegate(mainDelegate);
            SERVICE_TABLE_ENTRY[] table = new SERVICE_TABLE_ENTRY[2];
            table[0].lpServiceName = ServicePaths.TunnelServiceName;
            table[0].lpServiceProc = fn;
            table[1].lpServiceName = null;
            table[1].lpServiceProc = IntPtr.Zero;
            int size = Marshal.SizeOf(typeof(SERVICE_TABLE_ENTRY));
            IntPtr memory = Marshal.AllocHGlobal(size * 2);
            try
            {
                for (int i = 0; i < 2; i++)
                    Marshal.StructureToPtr(table[i], new IntPtr(memory.ToInt64() + i * size), false);
                bool ok = StartServiceCtrlDispatcherW(memory);
                if (!ok) return Marshal.GetLastWin32Error();
                return 0;
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
                GC.KeepAlive(mainDelegate);
                GC.KeepAlive(handlerDelegate);
            }
        }

        static void ServiceMain(int argc, IntPtr argv)
        {
            statusHandle = RegisterServiceCtrlHandlerExW(ServicePaths.TunnelServiceName, handlerDelegate, IntPtr.Zero);
            if (statusHandle == IntPtr.Zero) return;
            Report(SERVICE_START_PENDING, 15000, 1);
            try
            {
                runtime = new ServiceRuntime();
                // 24 小时到期：ServiceRuntime 清理完现场后，让宿主走正常停止流程。
                runtime.Expired += delegate { stopEvent.Set(); };
                runtime.Start(delegate(int stage) { Report(SERVICE_START_PENDING, 15000, stage); });
                if (runtime.Refused)
                {
                    // 会话已过期/未启动：正常停止，避免 SCM 恢复动作反复拉起。
                    Report(SERVICE_STOPPED, 0);
                    return;
                }
                Report(SERVICE_RUNNING, 0);
                EventLogger.Info("SpanScreen 服务已启动，端口 " + runtime.Port);
            }
            catch (Exception e)
            {
                try
                {
                    Directory.CreateDirectory(ServicePaths.DataDir);
                    ServicePaths.EnsureLogDir();
                    Log.Init(ServicePaths.ServiceLog);
                    CrashDump.Init(ServicePaths.DataDir);
                }
                catch (Exception) { }
                Log.Info("service start failed: " + e);
                EventLogger.Error("SpanScreen 服务启动失败：" + e.Message);
                // 带失败码上报：否则 SCM/事件日志只显示"启动后停止"，排障时看不出原因。
                Report(SERVICE_STOPPED, 0, 0, 1);
                return;
            }
            stopEvent.WaitOne();
            Report(SERVICE_STOP_PENDING, 5000);
            try { runtime.Stop(); }
            catch (Exception e) { Log.Info("service stop: " + e.Message); }
            EventLogger.Info("SpanScreen 服务已停止");
            Report(SERVICE_STOPPED, 0);
        }

        static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
        {
            // 1 = SERVICE_CONTROL_STOP，5 = SERVICE_CONTROL_SHUTDOWN（原代码写成 0 是未定义值）。
            if (control == 1 || control == 5)
            {
                stopEvent.Set();
                return 0;
            }
            // 会话变更：登录/解锁/控制台/远程连接时把助手拉到当前活动会话。
            // WTS 事件：1=控制台连接、3=远程连接、4=远程断开、5=登录、8=解锁。
            if (control == SERVICE_CONTROL_SESSIONCHANGE)
            {
                if (eventType == 1 || eventType == 3 || eventType == 4 || eventType == 5 || eventType == 8)
                {
                    // 登录/解锁后登录屏助手必须退出，改由当前用户会话助手接管。
                    try { LogonChatLauncher.SignalActiveExit(); } catch (Exception) { }
                    // 登录瞬间 Explorer 可能还没起，延后 1.5 秒再拉起，避免托盘图标丢失。
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            Thread.Sleep(1500);
                            AgentLauncher.Start(AgentLauncher.ResolveSession());
                        }
                        catch (Exception) { }
                    });
                }
            }
            return 0;
        }

        static void Report(int state, int waitHint, int checkpoint = 0, int exitCode = 0)
        {
            if (statusHandle == IntPtr.Zero) return;
            SERVICE_STATUS st = new SERVICE_STATUS();
            st.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
            st.dwCurrentState = state;
            st.dwControlsAccepted = state == SERVICE_RUNNING
                ? (SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE)
                : 0;
            if (exitCode != 0)
            {
                st.dwWin32ExitCode = 1066;            // ERROR_SERVICE_SPECIFIC_ERROR
                st.dwServiceSpecificExitCode = exitCode;
            }
            st.dwCheckPoint = checkpoint;
            st.dwWaitHint = waitHint;
            SetServiceStatus(statusHandle, ref st);
        }
    }
}
