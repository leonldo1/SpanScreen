using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace NewLanVnc
{
    internal enum ServerState { Idle, Starting, Running, Stopping }

    internal sealed class ServerController
    {
        public const string Title = "SpanScreen 局域网远程协助（被控端）";
        /// <summary>单实例唤起：第二个进程 Set 这个事件，运行中的主界面自己 Show()。</summary>
        public const string ShowEventName = @"Local\NewLanVncShowMain";

        readonly string engine;
        readonly string dataDir;
        readonly object lk = new object();

        public ServerState State = ServerState.Idle;
        public int Port;
        public string Password;
        public ClipboardHub Clipboard { get; private set; }
        public ChatHub Chat { get; private set; }
        public DisplayHub Display { get; private set; }
        public Collab.CollabHub Collab { get; private set; }
        public AppShare.AppShareHub AppShare { get; private set; }
        SafeProcess proc;
        int? pid;
        int gen;
        readonly TlsTunnelServer tunnel = new TlsTunnelServer();

        public event Action<string, object> EventReceived;

        public ServerController(string enginePath, string dataDirPath)
        {
            engine = enginePath;
            dataDir = dataDirPath;
            Port = RegStore.ReadPort();
            Clipboard = new ClipboardHub();
            Display = new DisplayHub();
            Collab = new Collab.CollabHub();
            AppShare = new AppShare.AppShareHub();
            string receiveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LAN-VNC接收");
            Chat = new ChatHub(receiveDir);
        }

        public int EnginePort { get { return Port + 10; } }

        void Emit(string kind, object payload)
        {
            UiDispatcher.Post(delegate
            {
                Action<string, object> h = EventReceived;
                if (h != null) h(kind, payload);
            });
        }

        void SetState(ServerState s)
        {
            State = s;
            Emit("state", s);
        }

        public void Start(int? port, string password)
        {
            int g;
            lock (lk)
            {
                if (State == ServerState.Running)
                {
                    bool alive;
                    if (proc != null) alive = !proc.HasExited && tunnel.IsRunning;
                    else
                    {
                        int? owner = NetInfo.PortOwnerPid(EnginePort);
                        alive = owner != null && IsOwn(owner.Value) && tunnel.IsRunning;
                    }
                    if (alive) { Emit("started", null); return; }
                    Log.Info("server died while RUNNING, restarting");
                    tunnel.Stop();
                    proc = null;
                    pid = null;
                }
                else if (State != ServerState.Idle) return;
                Port = port ?? RegStore.ReadPort();
                if (password != null && PasswordPolicy.IsWeak(password)) password = null;
                Password = password ?? PasswordPolicy.EnsureNormal(Port);
                gen++;
                g = gen;
                SetState(ServerState.Starting);
            }
            Task.Run((Action)delegate { StartWorker(g); });
        }

        void StartWorker(int g)
        {
            lock (lk) if (gen != g) return;
            try
            {
                int enginePort = Port + 10;
                if (Port < 1024 || Port > 65525)
                    throw new Exception("端口需在 1024–65525 之间（内部加密端口为端口+10）。");
                Log.Info(string.Format("start begin public={0} engine={1}", Port, enginePort));

                CleanupLeftover(enginePort);

                int? ownerPublic = NetInfo.PortOwnerPid(Port);
                if (ownerPublic != null)
                    throw new Exception(string.Format("端口 {0} 已被其他程序占用（PID {1}），请改端口或关闭占用程序。", Port, ownerPublic.Value));
                int? ownerEngine = NetInfo.PortOwnerPid(enginePort);
                if (ownerEngine != null)
                    throw new Exception(string.Format("内部端口 {0} 已被占用（PID {1}），请关闭占用程序或更换端口。", enginePort, ownerEngine.Value));

                string certError = tunnel.Prepare(dataDir);
                if (certError != null) throw new Exception("加密通道不可用：" + certError);
                RegStore.WriteTlsFingerprint(tunnel.Fingerprint, false);
                tunnel.SetPasswordProvider(delegate { return Password; });
                tunnel.SetClipboardHub(Clipboard);
                tunnel.SetChatHub(Chat);
                tunnel.SetDisplayHub(Display);
                tunnel.SetCollabHub(Collab);
                tunnel.SetAppShareHub(AppShare);
                AppShare.EnsureMcp(true);

                RegStore.WriteSettings(Port, enginePort, Password);
                SafeProcess started = SafeProcess.StartHidden(engine, "-run");
                lock (lk)
                {
                    if (gen != g) { try { started.Kill(); } catch (Exception) { } return; }
                    proc = started;
                    pid = started.Pid;
                }
                Directory.CreateDirectory(dataDir);
                File.WriteAllText(Path.Combine(dataDir, "server.pid"), pid.Value.ToString());
                Log.Info(string.Format("spawn pid={0} enginePort={1}", pid, enginePort));
                if (!NetInfo.WaitListen(enginePort, 10, delegate { return proc == null || proc.HasExited; }))
                {
                    int spawned = pid.HasValue ? pid.Value : -1;
                    int? ownerNow = NetInfo.PortOwnerPid(enginePort);
                    Log.Info(string.Format("wait listen failed: enginePort={0} spawned={1} exited={2} owner={3}",
                        enginePort, spawned, proc == null ? "null" : proc.HasExited.ToString(),
                        ownerNow.HasValue ? ownerNow.Value.ToString() : "null"));
                    if (ownerNow != null && ownerNow.Value != spawned)
                        throw new Exception(string.Format("内部端口 {0} 已被其他程序占用（PID {1}），请改端口或关闭占用程序。", enginePort, ownerNow.Value));
                    throw new Exception("VNC 服务 10 秒内未就绪，可能被杀软拦截，请重试。");
                }
                string detail;
                if (!RfbClient.AuthCheck("127.0.0.1", enginePort, Password, out detail))
                    throw new Exception("服务自检失败：" + detail);

                tunnel.Start(Port, enginePort, dataDir);
                lock (lk)
                {
                    if (gen != g)
                    {
                        tunnel.Stop();
                        TerminateOwn();
                        return;
                    }
                    SetState(ServerState.Running);
                    Emit("started", null);
                    Log.Info(string.Format("running public={0} tls engine={1}", Port, enginePort));
                }
            }
            catch (Exception e)
            {
                lock (lk)
                {
                    if (gen != g)
                    {
                        tunnel.Stop();
                        return;
                    }
                    Log.Info("start failed: " + e.Message);
                    tunnel.Stop();
                    TerminateOwn();
                    ClearPidfile();
                    SetState(ServerState.Idle);
                }
                Emit("failed", e.Message);
            }
        }

        public void Stop(Action onDone)
        {
            lock (lk)
            {
                if (State != ServerState.Running) return;
                gen++;
                SetState(ServerState.Stopping);
            }
            Task.Run((Action)delegate
            {
                GracefulStop();
                lock (lk) SetState(ServerState.Idle);
                Emit("stopped", null);
                if (onDone != null) onDone();
            });
        }

        void GracefulStop()
        {
            try { if (Display != null) Display.StopAll(); } catch (Exception) { }
            try { if (Collab != null) Collab.StopAll(); } catch (Exception) { }
            try { if (AppShare != null) AppShare.StopAll(); } catch (Exception) { }
            tunnel.Stop();
            int enginePort = EnginePort;
            try
            {
                SafeProcess.RunHidden(engine, "-controlapp -shutdown", 5000);
            }
            catch (Exception e) { Log.Info("controlapp shutdown error: " + e.Message); }
            if (NetInfo.WaitPortFree(enginePort, 5)) Log.Info("graceful shutdown ok");
            else
            {
                Log.Info("graceful shutdown 无效，回退 TerminateProcess 自己的 pid");
                TerminateOwn();
                NetInfo.WaitPortFree(enginePort, 3);
            }
            if (proc != null) { try { proc.WaitForExit(3000); } catch (Exception) { } }
            ClearPidfile();
            proc = null;
            pid = null;
        }

        public void ShutdownForExit()
        {
            lock (lk) gen++;
            if (State == ServerState.Running || State == ServerState.Starting || State == ServerState.Stopping)
                GracefulStop();
            State = ServerState.Idle;
        }

        public void ChangePassword(string pw)
        {
            RegStore.WriteSettings(Port, EnginePort, pw);
            Password = pw;
            if (State != ServerState.Running) { Emit("password_changed", pw); return; }
            // 普通模式 -disconnectall 只断引擎上的看屏连接；聊天/剪贴板是独立 TLS 通道，
            // 这里必须显式踢掉，才能兑现"改密码立即断开所有远程会话"。
            try { if (Chat != null) Chat.KickAll(); } catch (Exception) { }
            try { if (Clipboard != null) Clipboard.KickAll(); } catch (Exception) { }
            try { if (Display != null) Display.StopAll(); } catch (Exception) { }
            try { if (Collab != null) Collab.StopAll(); } catch (Exception) { }
            try { if (AppShare != null) AppShare.StopAll(); } catch (Exception) { }
            int g;
            lock (lk) g = gen;
            Task.Run((Action)delegate
            {
                try
                {
                    SafeProcess.RunHidden(engine, "-controlapp -reload", 5000);
                }
                catch (Exception e) { Log.Info("reload error: " + e.Message); }
                string detail;
                if (RfbClient.AuthCheck("127.0.0.1", EnginePort, pw, out detail))
                {
                    Log.Info("-reload 热更新密码有效");
                    RunDisconnectAll();
                    Emit("password_changed", pw);
                    return;
                }
                Log.Info("-reload 未生效(" + detail + ")，回退 stop+start");
                GracefulStop();
                lock (lk)
                {
                    if (gen != g)
                    {
                        Emit("password_changed", pw);
                        return;
                    }
                    gen++;
                    g = gen;
                    SetState(ServerState.Starting);
                }
                StartWorker(g);
            });
        }

        /// <summary>让引擎重读注册表配置（仅查看密码等），不重启引擎、不断开现有连接。</summary>
        public void ReloadConfig()
        {
            if (State != ServerState.Running) return;
            RunReload();
        }

        void RunReload()
        {
            try { SafeProcess.RunHidden(engine, "-controlapp -reload", 5000); }
            catch (Exception e) { Log.Info("control reload: " + e.Message); }
        }

        void RunDisconnectAll()
        {
            try { SafeProcess.RunHidden(engine, "-controlapp -disconnectall", 5000); }
            catch (Exception e) { Log.Info("control disconnectall: " + e.Message); }
        }

        public void ApplyPort(int port)
        {
            if (port < 1024 || port > 65525)
            {
                Emit("failed", "端口需在 1024–65525 之间（内部加密端口为端口+10）。");
                return;
            }
            RegStore.WritePort(port);
            if (State == ServerState.Running && port != Port)
            {
                string pw = Password;
                Stop(delegate { Start(port, pw); });
            }
            else Port = port;
        }

        int? ReadPidfile()
        {
            try { return int.Parse(File.ReadAllText(Path.Combine(dataDir, "server.pid")).Trim()); }
            catch (Exception) { return null; }
        }

        void ClearPidfile()
        {
            try { File.Delete(Path.Combine(dataDir, "server.pid")); } catch (IOException) { }
        }

        bool IsOwn(int p)
        {
            if (pid != null && p == pid.Value) return true;
            string path = NetInfo.ProcessImagePath(p);
            if (path == null) return false;
            return string.Equals(path, engine, StringComparison.OrdinalIgnoreCase);
        }

        void TerminateOwn()
        {
            int? target = pid ?? ReadPidfile();
            if (target != null && IsOwn(target.Value))
            {
                IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_TERMINATE, false, target.Value);
                if (h != IntPtr.Zero)
                {
                    NativeMethods.TerminateProcess(h, 0);
                    NativeMethods.CloseHandle(h);
                }
            }
            if (proc != null && !proc.HasExited) { try { proc.Kill(); } catch (Exception) { } }
        }

        void CleanupLeftover(int enginePort)
        {
            HashSet<int> candidates = new HashSet<int>();
            int? pf = ReadPidfile();
            if (pf != null) candidates.Add(pf.Value);
            int? owner = NetInfo.PortOwnerPid(enginePort);
            if (owner != null) candidates.Add(owner.Value);
            foreach (int p in candidates)
            {
                if (!IsOwn(p)) continue;
                Log.Info(string.Format("cleaning leftover own server pid={0}", p));
                try
                {
                    SafeProcess.RunHidden(engine, "-controlapp -shutdown", 3000);
                }
                catch (Exception) { }
                if (!NetInfo.WaitPortFree(enginePort, 3))
                {
                    IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_TERMINATE | 0x00100000, false, p);
                    if (h != IntPtr.Zero)
                    {
                        NativeMethods.TerminateProcess(h, 0);
                        NativeMethods.WaitForSingleObject(h, 3000);
                        NativeMethods.CloseHandle(h);
                    }
                    NetInfo.WaitPortFree(enginePort, 3);
                }
            }
            ClearPidfile();
        }
    }
}
