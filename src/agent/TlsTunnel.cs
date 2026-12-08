using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NewLanVnc
{
    /// <summary>
    /// tunnel.pfx 的口令：每机随机，用 DPAPI(LocalMachine) 加密后存 ProgramData\tunnel.key。
    /// 旧实现是二进制里的常量，等于把私钥保护完全押在目录 ACL 上——ACL 被误改、
    /// 备份/目录副本外泄时，任何本地用户都能提取私钥，以相同指纹做 MITM 而 TOFU 不报警。
    /// DPAPI 加密后即使文件被拷走，脱离本机也解不开。
    /// </summary>
    internal static class PfxSecret
    {
        internal const string Legacy = "NewLanVncTunnelPfx#2026";
        const string FileName = "tunnel.key";
        const int CryptProtectLocalMachine = 0x4;

        static string cached;
        static bool saveFailed;

        public static string TryGet(string dataDir)
        {
            if (cached != null) return cached;
            string v = Read(Path.Combine(dataDir, FileName));
            if (v != null) cached = v;
            return v;
        }

        public static string GetOrCreate(string dataDir)
        {
            string v = TryGet(dataDir);
            if (v != null) return v;
            if (saveFailed) return Legacy;   // 存不下随机口令时必须退回确定性口令，否则重启后读不回证书
            string secret = Convert.ToBase64String(NewRandom(32));
            string path = Path.Combine(dataDir, FileName);
            try
            {
                Directory.CreateDirectory(dataDir);
                File.WriteAllBytes(path, Protect(Encoding.UTF8.GetBytes(secret)));
                // 立刻回读校验：写失败/被重定向时不能让证书和口令脱钩。
                if (Read(path) != secret) throw new Exception("回读校验不一致");
                Log.Info("pfx 口令已生成为每机随机口令");
                cached = secret;
                return secret;
            }
            catch (Exception e)
            {
                saveFailed = true;
                Log.Info("pfx 口令保存失败，退回内置口令: " + e.Message);
                return Legacy;
            }
        }

        static string Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string v = Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(path)));
                return string.IsNullOrEmpty(v) ? null : v;
            }
            catch (Exception) { return null; }
        }

        static byte[] NewRandom(int count)
        {
            byte[] b = new byte[count];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        static extern bool CryptProtectData(ref DataBlob pDataIn, IntPtr szDataDescr,
            IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true)]
        static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        static byte[] Protect(byte[] plain)
        {
            return Transform(plain, true);
        }

        static byte[] Unprotect(byte[] cipher)
        {
            return Transform(cipher, false);
        }

        static byte[] Transform(byte[] input, bool protect)
        {
            GCHandle pin = GCHandle.Alloc(input, GCHandleType.Pinned);
            DataBlob inBlob = new DataBlob();
            inBlob.cbData = input.Length;
            inBlob.pbData = pin.AddrOfPinnedObject();
            DataBlob outBlob = new DataBlob();
            try
            {
                bool ok = protect
                    ? CryptProtectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        CryptProtectLocalMachine, out outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        CryptProtectLocalMachine, out outBlob);
                if (!ok) throw new Exception("DPAPI 调用失败：" + Marshal.GetLastWin32Error());
                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                pin.Free();
            }
        }
    }

    internal static class TlsCert
    {
        static X509Certificate2 cached;

        public static X509Certificate2 Ensure(string dataDir)
        {
            if (cached != null) return cached;
            string path = Path.Combine(dataDir, "tunnel.pfx");
            bool legacy;
            X509Certificate2 cert = TryLoad(path, dataDir, out legacy);
            if (cert != null && legacy) UpgradePassword(path, dataDir, cert);
            if (cert == null)
            {
                Generate(path, dataDir);
                cert = TryLoad(path, dataDir, out legacy);
            }
            if (cert == null) throw new Exception("自签证书生成失败，加密模式不可用");
            cached = cert;
            return cert;
        }

        static X509Certificate2 TryLoad(string path, string dataDir, out bool usedLegacy)
        {
            usedLegacy = false;
            if (!File.Exists(path)) return null;
            X509Certificate2 cert = LoadWith(path, PfxSecret.TryGet(dataDir));
            if (cert == null)
            {
                cert = LoadWith(path, PfxSecret.Legacy);
                usedLegacy = cert != null;
            }
            return cert;
        }

        static X509Certificate2 LoadWith(string path, string password)
        {
            if (password == null) return null;
            try
            {
                if (!File.Exists(path)) return null;
                X509Certificate2 cert = new X509Certificate2(path, password);
                if (!cert.HasPrivateKey) return null;
                if (cert.NotAfter <= DateTime.Now.AddDays(30)) return null;
                return cert;
            }
            catch (Exception) { return null; }
        }

        /// <summary>旧包升级：证书不变（指纹不变），只把外层口令换成每机随机口令。</summary>
        static void UpgradePassword(string path, string dataDir, X509Certificate2 cert)
        {
            try
            {
                string secret = PfxSecret.GetOrCreate(dataDir);
                if (secret == PfxSecret.Legacy) return;
                byte[] pfx = cert.Export(X509ContentType.Pfx, secret);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, pfx);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                Log.Info("tunnel.pfx 口令已升级为每机随机口令（证书与指纹不变）");
            }
            catch (Exception e)
            {
                Log.Info("tunnel.pfx 口令升级失败（保持旧口令）: " + e.Message);
            }
        }

        static void Generate(string pfxPath, string dataDir)
        {
            try { if (File.Exists(pfxPath)) File.Delete(pfxPath); } catch (Exception) { }
            if (GenerateDotNet(pfxPath, dataDir)) return;
            if (!File.Exists(pfxPath)) throw new Exception("未能生成 TLS 自签证书");
        }

        /// <summary>纯 .NET 4.8 生成自签证书（Win7 可用，无需 PowerShell）。</summary>
        static bool GenerateDotNet(string pfxPath, string dataDir)
        {
            try
            {
                string password = PfxSecret.GetOrCreate(dataDir);
                using (RSA rsa = RSA.Create(2048))
                {
                    CertificateRequest req = new CertificateRequest(
                        "CN=newlanvnc.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    OidCollection eku = new OidCollection();
                    eku.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
                    req.CertificateExtensions.Add(new X509KeyUsageExtension(
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
                    req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
                    using (X509Certificate2 cert = req.CreateSelfSigned(
                        DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(5)))
                    {
                        byte[] pfx = cert.Export(X509ContentType.Pfx, password);
                        File.WriteAllBytes(pfxPath, pfx);
                    }
                }
                Log.Info("cert generated via .NET CertificateRequest");
                return true;
            }
            catch (Exception e)
            {
                Log.Info("cert .NET generate failed: " + e.Message);
                return false;
            }
        }

    }

    internal sealed class TlsTunnelServer
    {
        readonly object lk = new object();
        readonly List<TcpClient> clients = new List<TcpClient>();
        TcpListener listener;
        X509Certificate2 cert;
        Thread acceptThread;
        volatile bool running;
        int vncPort;
        Func<string> passwordProvider;
        ClipboardHub clipboardHub;
        ChatHub chatHub;
        DisplayHub displayHub;

        public bool IsRunning { get { return running; } }

        public void SetPasswordProvider(Func<string> provider)
        {
            passwordProvider = provider;
        }

        public void SetClipboardHub(ClipboardHub hub)
        {
            clipboardHub = hub;
        }

        public void SetChatHub(ChatHub hub)
        {
            chatHub = hub;
        }

        public void SetDisplayHub(DisplayHub hub)
        {
            displayHub = hub;
        }

        /// <summary>证书 SHA-256 指纹（大写无分隔），用于主界面对外核对。</summary>
        public string Fingerprint { get; private set; }

        public string Prepare(string dataDir)
        {
            try
            {
                cert = TlsCert.Ensure(dataDir);
                using (System.Security.Cryptography.SHA256 sha =
                    System.Security.Cryptography.SHA256.Create())
                {
                    Fingerprint = BitConverter.ToString(
                        sha.ComputeHash(cert.GetRawCertData())).Replace("-", "");
                }
                Log.Info("tls cert fingerprint " + Fingerprint);
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        public void Start(int listenPort, int port, string dataDir)
        {
            Stop();
            if (cert == null) cert = TlsCert.Ensure(dataDir);
            vncPort = port;
            listener = new TcpListener(IPAddress.Any, listenPort);
            listener.Start();
            running = true;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
            Log.Info(string.Format("tls tunnel listening port={0} forward=127.0.0.1:{1}", listenPort, vncPort));
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            listener = null;
            lock (lk)
            {
                foreach (TcpClient c in clients) { try { c.Close(); } catch (Exception) { } }
                clients.Clear();
            }
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (Exception)
                {
                    if (!running) return;
                    Thread.Sleep(100);
                    continue;
                }
                lock (lk)
                {
                    if (clients.Count >= 16)
                    {
                        try { c.Close(); } catch (Exception) { }
                        Log.Info("tls reject: too many connections");
                        continue;
                    }
                    // 单来源 IP 的并发上限：一个控制端最多占 3 条（看屏/聊天/剪贴板），
                    // 8 条够两台同时使用；防止异常慢连接把全局 16 个槽位占满。
                    string ip = null;
                    try
                    {
                        IPEndPoint ep = c.Client.RemoteEndPoint as IPEndPoint;
                        if (ep != null) ip = ep.Address.ToString();
                    }
                    catch (Exception) { }
                    if (ip != null)
                    {
                        int same = 0;
                        for (int i = 0; i < clients.Count; i++)
                        {
                            try
                            {
                                IPEndPoint ep = clients[i].Client.RemoteEndPoint as IPEndPoint;
                                if (ep != null && ep.Address.ToString() == ip) same++;
                            }
                            catch (Exception) { }
                        }
                        if (same >= 8)
                        {
                            try { c.Close(); } catch (Exception) { }
                            Log.Info("tls reject: too many connections from " + ip);
                            Log.Audit("conn_reject", "ip", ip, "reason", "per_ip_limit");
                            continue;
                        }
                    }
                    clients.Add(c);
                }
                Thread t = new Thread(delegate() { Handle(c); });
                t.IsBackground = true;
                t.Start();
            }
        }

        void Handle(TcpClient client)
        {
            TcpClient upstream = null;
            string ip = "?";
            int remotePort = 0;
            string sni = "";
            DateTime started = DateTime.Now;
            CountingStream counted = null;
            try
            {
                IPEndPoint ep = client.Client.RemoteEndPoint as IPEndPoint;
                if (ep != null) { ip = ep.Address.ToString(); remotePort = ep.Port; }
                if (!AuthGuard.AllowConnection(ip))
                {
                    Log.Info("tls reject: rate limited ip=" + ip);
                    return;
                }

                client.NoDelay = true;
                client.ReceiveTimeout = 15000;

                using (SslStream ssl = new SslStream(client.GetStream(), false))
                {
                    sni = PeekSni(client);
                    if (!string.IsNullOrEmpty(sni)) Log.Info("tls sni=" + sni);
                    ssl.AuthenticateAsServer(cert, false, SslProtocols.Tls12, false);
                    client.ReceiveTimeout = 0;
                    ssl.ReadTimeout = Timeout.Infinite;
                    ssl.WriteTimeout = Timeout.Infinite;
                    counted = new CountingStream(ssl);
                    Log.Info("tls session from " + ip + ":" + remotePort + " sni=[" + (sni ?? "") + "]");
                    Log.Audit("session_open", "ip", ip, "port", remotePort, "sni", sni ?? "");

                    if (sni == "nlv2-clip2.local")
                    {
                        if (!AuthenticateChannel(counted, "clip")) { AuthGuard.Fail(ip, "clip"); return; }
                        AuthGuard.Success(ip);
                        // 兜底：发送已移到独立线程 + 有界队列，这里再给"对端活着但不读"设上限，
                        // 避免那条线程永久卡在一个 20MB 的图片帧上。超时后写失败即断开连接。
                        client.SendTimeout = 60000;
                        if (clipboardHub != null)
                        {
                            ClipboardChannel.Handle(counted, clipboardHub);
                            return;
                        }
                        if (TryAgent(counted, 2)) return;
                        throw new Exception("剪贴板通道不可用：用户会话助手未运行");
                    }
                    if (sni == "nlv2-chat.local")
                    {
                        if (!AuthenticateChannel(counted, "chat")) { AuthGuard.Fail(ip, "chat"); return; }
                        AuthGuard.Success(ip);
                        if (chatHub != null)
                        {
                            chatHub.Handle(counted);
                            return;
                        }
                        uint chatSession = AgentLauncher.ResolveSession();
                        bool secureDesktop = chatSession != 0xFFFFFFFF &&
                            LogonChatLauncher.IsSecureDesktopSession((int)chatSession);
                        if (secureDesktop && TryLogonChat(counted))
                            return;
                        if (TryAgent(counted, 1)) return;
                        throw new Exception(secureDesktop
                            ? "登录屏聊天不可用：无法启动登录屏助手"
                            : "聊天通道不可用：用户会话助手未运行");
                    }
                    if (sni == "nlv2-display.local")
                    {
                        if (!AuthenticateChannel(counted, "display")) { AuthGuard.Fail(ip, "display"); return; }
                        AuthGuard.Success(ip);
                        if (displayHub != null)
                        {
                            displayHub.Handle(counted);
                            return;
                        }
                        // 服务模式：网关在 session 0，必须转发到用户会话助手，
                        // 否则全屏接收窗会开在不可见的 session 0。
                        if (TryAgent(counted, 3)) return;
                        throw new Exception("扩展屏通道不可用：用户会话助手未运行");
                    }
                    if (sni == "nlv2-sas.local")
                    {
                        bool sasOk;
                        try { counted.ReadTimeout = 10000; } catch (Exception) { }
                        try { sasOk = SasChannel.Handle(counted, passwordProvider); }
                        finally { try { counted.ReadTimeout = Timeout.Infinite; } catch (Exception) { } }
                        if (!sasOk) AuthGuard.Fail(ip, "sas");
                        else AuthGuard.Success(ip);
                        return;
                    }

                    Log.Info("tls forward vnc sni=[" + (sni ?? "") + "]");
                    upstream = new TcpClient();
                    upstream.NoDelay = true;
                    upstream.Connect(IPAddress.Loopback, vncPort);
                    RfbAuthTap tap = new RfbAuthTap(ip);
                    TapStream engineRead = new TapStream(upstream.GetStream(), tap.OnServerBytes);
                    TunnelPump.TwoWay(counted, engineRead);
                }
            }
            catch (Exception e)
            {
                Log.Info("tls client closed: " + e.Message);
            }
            finally
            {
                if (counted != null)
                {
                    Log.Info(string.Format("tls session closed from {0} sni=[{1}] dur={2:F0}s rx={3} tx={4}",
                        ip, sni ?? "", (DateTime.Now - started).TotalSeconds,
                        counted.BytesRead, counted.BytesWritten));
                    Log.Audit("session_close", "ip", ip, "sni", sni ?? "",
                        "dur", (DateTime.Now - started).TotalSeconds,
                        "rx", counted.BytesRead, "tx", counted.BytesWritten);
                }
                try { client.Close(); } catch (Exception) { }
                if (upstream != null) { try { upstream.Close(); } catch (Exception) { } }
                lock (lk) clients.Remove(client);
            }
        }

        /// <summary>在服务端完成 VNC 挑战应答；控制器协议保持不变。</summary>
        bool AuthenticateChannel(Stream s, string channel)
        {
            try { s.ReadTimeout = 10000; } catch (Exception) { }
            try
            {
                byte[] challenge = new byte[16];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(challenge);
                s.Write(challenge, 0, challenge.Length);
                s.Flush();
                byte[] response = new byte[16];
                if (ChatFrames.ReadExact(s, response, 0, 16) < 16)
                {
                    Log.Info(channel + " auth: short response");
                    return false;
                }
                string pw = passwordProvider != null ? passwordProvider() : null;
                if (string.IsNullOrEmpty(pw)) { s.WriteByte(1); s.Flush(); return false; }
                byte[] expected = VncCrypto.RfbResponse(pw, challenge);
                int diff = 0;
                for (int i = 0; i < 16; i++) diff |= expected[i] ^ response[i];
                if (diff != 0) { s.WriteByte(1); s.Flush(); return false; }
                s.WriteByte(0);
                s.Flush();
                Log.Info(channel + " auth: ok");
                return true;
            }
            catch (Exception e)
            {
                Log.Info(channel + " auth: " + e.Message);
                return false;
            }
            finally
            {
                try { s.ReadTimeout = Timeout.Infinite; } catch (Exception) { }
            }
        }

        /// <summary>服务模式下把聊天/剪贴板明文流转发给当前会话的用户助手。</summary>
        static bool TryAgent(Stream ssl, byte channel)
        {
            uint session = AgentLauncher.ResolveSession();
            if (session == 0xFFFFFFFF) { Log.Info("agent: no active session"); return false; }
            if (TryAgentPipe(ssl, channel, session)) return true;
            AgentLauncher.Start(session);
            Thread.Sleep(1200);
            return TryAgentPipe(ssl, channel, session);
        }

        static bool TryAgentPipe(Stream ssl, byte channel, uint session)
        {
            TcpClient client = null;
            try
            {
                int port = ServicePaths.AgentPortBase + (int)session;
                Log.Info("agent: connecting 127.0.0.1:" + port + " channel=" + channel);
                client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000)) throw new TimeoutException("agent connect timeout");
                client.EndConnect(ar);
                client.NoDelay = true;
                NetworkStream ns = client.GetStream();
                string token = RegStore.ReadAgentToken();
                if (string.IsNullOrEmpty(token)) throw new Exception("agent token missing");
                ns.ReadTimeout = 5000;
                ns.WriteTimeout = 5000;

                // 助手先出示 nonce；网关回自己的 nonce + 客户端证明；助手再回服务端证明。
                byte[] serverNonce = new byte[AgentAuth.NonceSize];
                AgentAuth.ReadExact(ns, serverNonce, serverNonce.Length);
                byte[] clientNonce = AgentAuth.NewNonce();
                byte[] clientProof = AgentAuth.Proof(token, "client", serverNonce, clientNonce);
                ns.Write(clientNonce, 0, clientNonce.Length);
                ns.Write(clientProof, 0, clientProof.Length);
                ns.Flush();
                byte[] serverProof = new byte[AgentAuth.ProofSize];
                AgentAuth.ReadExact(ns, serverProof, serverProof.Length);
                if (!AgentAuth.Equal(serverProof,
                    AgentAuth.Proof(token, "server", serverNonce, clientNonce)))
                {
                    Log.Info("agent auth: bad server proof");
                    return false;
                }
                ns.WriteByte(channel);
                ns.Flush();
                ns.ReadTimeout = Timeout.Infinite;
                ns.WriteTimeout = Timeout.Infinite;
                Log.Info("agent auth: ok");
                Log.Info("agent: connected, pumping");
                TunnelPump.TwoWay(ssl, ns);
                return true;
            }
            catch (Exception e)
            {
                Log.Info("agent connect failed: " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                if (client != null) { try { client.Close(); } catch (Exception) { } }
            }
        }

        /// <summary>
        /// 登录屏（Winlogon 安全桌面）文字聊天：先连已有助手，失败则以 SYSTEM 启动助手，
        /// 再通过回环 + HMAC 转发聊天流。只支持文字，文件在助手侧拒绝。
        /// </summary>
        static bool TryLogonChat(Stream ssl)
        {
            uint session = AgentLauncher.ResolveSession();
            if (session == 0xFFFFFFFF) return false;
            int port = LogonChatLauncher.PortForSession((int)session);
            if (TryLogonChatPipe(ssl, port)) return true;
            Log.Info("logon chat: starting helper session=" + session);
            if (!LogonChatLauncher.Start((int)session)) return false;
            Thread.Sleep(2500);
            return TryLogonChatPipe(ssl, port);
        }

        static bool TryLogonChatPipe(Stream ssl, int port)
        {
            TcpClient client = null;
            try
            {
                Log.Info("logon chat: connecting 127.0.0.1:" + port);
                client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000)) throw new TimeoutException("logon chat connect timeout");
                client.EndConnect(ar);
                client.NoDelay = true;
                NetworkStream ns = client.GetStream();
                string token = RegStore.ReadAgentToken();
                if (string.IsNullOrEmpty(token)) throw new Exception("agent token missing");
                ns.ReadTimeout = 5000;
                ns.WriteTimeout = 5000;

                byte[] serverNonce = new byte[AgentAuth.NonceSize];
                AgentAuth.ReadExact(ns, serverNonce, serverNonce.Length);
                byte[] clientNonce = AgentAuth.NewNonce();
                byte[] clientProof = AgentAuth.Proof(token, "client", serverNonce, clientNonce);
                ns.Write(clientNonce, 0, clientNonce.Length);
                ns.Write(clientProof, 0, clientProof.Length);
                ns.Flush();
                byte[] serverProof = new byte[AgentAuth.ProofSize];
                AgentAuth.ReadExact(ns, serverProof, serverProof.Length);
                if (!AgentAuth.Equal(serverProof,
                    AgentAuth.Proof(token, "server", serverNonce, clientNonce)))
                {
                    Log.Info("logon chat auth: bad server proof");
                    return false;
                }
                ns.WriteByte(1);
                ns.Flush();
                ns.ReadTimeout = Timeout.Infinite;
                ns.WriteTimeout = Timeout.Infinite;
                Log.Info("logon chat auth: ok");
                TunnelPump.TwoWay(ssl, ns);
                return true;
            }
            catch (Exception e)
            {
                Log.Info("logon chat connect failed: " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                if (client != null) { try { client.Close(); } catch (Exception) { } }
            }
        }

        /// <summary>
        /// 在 TLS 握手前用 Socket.Peek 看 ClientHello 的 SNI：
        /// 聊天/剪贴板用 nlv2-chat.local / nlv2-clip2.local，看屏客户端用真实主机名/无 SNI。
        /// Peek 不消费字节，SslStream 仍能正常完成握手。
        /// </summary>
        static string PeekSni(TcpClient client)
        {
            try
            {
                Socket sock = client.Client;
                byte[] buf = new byte[4096];
                DateTime end = DateTime.Now.AddMilliseconds(1500);
                while (DateTime.Now < end)
                {
                    if (!sock.Poll(50000, SelectMode.SelectRead)) continue;
                    int n = sock.Receive(buf, 0, buf.Length, SocketFlags.Peek);
                    if (n <= 0) return "";
                    string sni = ParseSni(buf, n);
                    if (sni != null) return sni;
                }
                return "";
            }
            catch (Exception) { return ""; }
        }

        static string ParseSni(byte[] b, int len)
        {
            if (len < 9) return null;
            if (b[0] != 0x16) return "";
            int recordLen = (b[3] << 8) | b[4];
            if (len < 5 + recordLen) return null;
            int p = 5;
            if (b[p] != 0x01) return "";
            int hsLen = (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3];
            int end = p + 4 + hsLen;
            if (len < end) return null;
            p += 4;
            p += 2; // version
            p += 32; // random
            if (p >= end) return "";
            int sidLen = b[p]; p += 1 + sidLen;
            if (p + 2 > end) return "";
            int csLen = (b[p] << 8) | b[p + 1]; p += 2 + csLen;
            if (p + 1 > end) return "";
            int cmLen = b[p]; p += 1 + cmLen;
            if (p + 2 > end) return "";
            int extLen = (b[p] << 8) | b[p + 1]; p += 2;
            int extEnd = Math.Min(end, p + extLen);
            while (p + 4 <= extEnd)
            {
                int type = (b[p] << 8) | b[p + 1];
                int elen = (b[p + 2] << 8) | b[p + 3];
                p += 4;
                if (p + elen > extEnd) return "";
                if (type == 0x0000 && elen >= 5)
                {
                    int q = p + 2;
                    int nameType = b[q]; q++;
                    int nameLen = (b[q] << 8) | b[q + 1]; q += 2;
                    if (nameType == 0 && q + nameLen <= p + elen)
                        return Encoding.ASCII.GetString(b, q, nameLen);
                }
                p += elen;
            }
            return "";
        }
    }

    /// <summary>按来源 IP 的认证失败锁定与连接频率限制。</summary>
    internal static class AuthGuard
    {
        const int MaxFails = 10;
        const int FailWindowSeconds = 300;
        const int BlockSeconds = 300;
        const int MaxConnections = 120;
        const int ConnWindowSeconds = 60;

        sealed class Entry
        {
            public DateTime ConnStart;
            public int Connections;
            public DateTime FailStart;
            public int Fails;
            public DateTime BlockedUntil;
        }

        static readonly object lk = new object();
        static readonly Dictionary<string, Entry> map = new Dictionary<string, Entry>();

        public static bool AllowConnection(string ip)
        {
            DateTime now = DateTime.Now;
            lock (lk)
            {
                Entry e = Get(ip, now);
                if (e.BlockedUntil > now) return false;
                if ((now - e.ConnStart).TotalSeconds > ConnWindowSeconds)
                {
                    e.ConnStart = now;
                    e.Connections = 0;
                }
                e.Connections++;
                if (e.Connections > MaxConnections)
                {
                    Log.Info("tls rate limit ip=" + ip);
                    return false;
                }
                return true;
            }
        }

        public static void Fail(string ip, string channel)
        {
            DateTime now = DateTime.Now;
            lock (lk)
            {
                Entry e = Get(ip, now);
                if ((now - e.FailStart).TotalSeconds > FailWindowSeconds)
                {
                    e.FailStart = now;
                    e.Fails = 0;
                }
                e.Fails++;
                Log.Info("auth fail ip=" + ip + " channel=" + channel + " count=" + e.Fails);
                Log.Audit("auth_fail", "ip", ip, "channel", channel, "count", e.Fails);
                if (e.Fails >= MaxFails)
                {
                    e.BlockedUntil = now.AddSeconds(BlockSeconds);
                    Log.Info("auth block ip=" + ip + " for " + BlockSeconds + "s");
                    Log.Audit("auth_block", "ip", ip, "seconds", BlockSeconds);
                    EventLogger.Warn("认证失败锁定：" + ip + "，时长 " + BlockSeconds + " 秒（channel=" + channel + "）");
                }
            }
        }

        public static void Success(string ip)
        {
            lock (lk)
            {
                Entry e;
                if (map.TryGetValue(ip, out e)) e.Fails = 0;
            }
        }

        static Entry Get(string ip, DateTime now)
        {
            Entry e;
            if (!map.TryGetValue(ip, out e))
            {
                e = new Entry();
                e.ConnStart = now;
                e.FailStart = now;
                map[ip] = e;
            }
            if (map.Count > 1024) Cleanup(now);
            return e;
        }

        static void Cleanup(DateTime now)
        {
            List<string> dead = null;
            foreach (KeyValuePair<string, Entry> kv in map)
            {
                Entry e = kv.Value;
                if (e.BlockedUntil < now &&
                    (now - e.ConnStart).TotalSeconds > 600 &&
                    (now - e.FailStart).TotalSeconds > 600)
                {
                    if (dead == null) dead = new List<string>();
                    dead.Add(kv.Key);
                }
            }
            if (dead != null) foreach (string k in dead) map.Remove(k);
        }
    }

    /// <summary>统计 TLS 明文流读写字节数，供审计日志使用。</summary>
    internal sealed class CountingStream : Stream
    {
        readonly Stream inner;
        long bytesRead;
        long bytesWritten;

        public CountingStream(Stream inner)
        {
            this.inner = inner;
        }

        public long BytesRead { get { return Interlocked.Read(ref bytesRead); } }
        public long BytesWritten { get { return Interlocked.Read(ref bytesWritten); } }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            if (n > 0) Interlocked.Add(ref bytesRead, n);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Interlocked.Add(ref bytesWritten, count);
        }

        public override void Flush() { inner.Flush(); }
        public override bool CanRead { get { return inner.CanRead; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return inner.CanWrite; } }
        public override int ReadTimeout
        {
            get { return inner.ReadTimeout; }
            set { inner.ReadTimeout = value; }
        }
        public override int WriteTimeout
        {
            get { return inner.WriteTimeout; }
            set { inner.WriteTimeout = value; }
        }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// 旁路解析引擎的 RFB 认证结果：按 3.8（或 3.3）服务端握手顺序读到 4 字节
    /// SecurityResult，非 0 时记一次认证失败，供 AuthGuard 按 IP 限速。
    /// </summary>
    internal sealed class RfbAuthTap
    {
        readonly string ip;
        readonly object lk = new object();
        readonly byte[] version = new byte[12];
        int versionLen;
        int state; // 0 version, 1 type count, 2 types, 3 challenge, 4 result, 5 done
        int typeCount;
        int typeRead;
        bool hasVncAuth;
        int challengeRead;
        readonly byte[] secType = new byte[4];   // RFB 3.3 的 security-type
        readonly byte[] result = new byte[4];
        int resultRead;

        public RfbAuthTap(string ip)
        {
            this.ip = ip;
        }

        public void OnServerBytes(byte[] buffer, int offset, int count)
        {
            lock (lk)
            {
                int p = offset;
                int end = offset + count;
                while (p < end && state != 5)
                {
                    if (state == 0)
                    {
                        int take = Math.Min(end - p, 12 - versionLen);
                        Buffer.BlockCopy(buffer, p, version, versionLen, take);
                        versionLen += take;
                        p += take;
                        if (versionLen == 12)
                        {
                            // RFB 003.003 没有 security types 列表，但版本后仍有一个 4 字节
                            // security-type（u32）。以前直接跳到挑战状态，会把这 4 字节当挑战开头，
                            // 结果把老客户端的成功认证记成失败（累计 AuthGuard 锁定）。
                            bool old = version[4] == '0' && version[5] == '0' && version[6] == '3'
                                && version[8] == '0' && version[9] == '0' && version[10] == '3';
                            state = old ? 6 : 1;
                            typeRead = 0;
                        }
                    }
                    else if (state == 1)
                    {
                        typeCount = buffer[p++];
                        typeRead = 0;
                        hasVncAuth = false;
                        state = 2;
                    }
                    else if (state == 2)
                    {
                        while (p < end && typeRead < typeCount)
                        {
                            if (buffer[p++] == 2) hasVncAuth = true;
                            typeRead++;
                        }
                        if (typeRead >= typeCount) state = hasVncAuth ? 3 : 5;
                    }
                    else if (state == 6)
                    {
                        int take = Math.Min(end - p, 4 - typeRead);
                        Buffer.BlockCopy(buffer, p, secType, typeRead, take);
                        typeRead += take;
                        p += take;
                        if (typeRead == 4)
                        {
                            int v = (secType[0] << 24) | (secType[1] << 16) | (secType[2] << 8) | secType[3];
                            state = v == 2 ? 3 : 5;   // 只有 VNC 认证(2)才有后续 16 字节挑战
                        }
                    }
                    else if (state == 3)
                    {
                        int take = Math.Min(end - p, 16 - challengeRead);
                        challengeRead += take;
                        p += take;
                        if (challengeRead == 16) state = 4;
                    }
                    else if (state == 4)
                    {
                        int take = Math.Min(end - p, 4 - resultRead);
                        Buffer.BlockCopy(buffer, p, result, resultRead, take);
                        resultRead += take;
                        p += take;
                        if (resultRead == 4)
                        {
                            state = 5;
                            int v = (result[0] << 24) | (result[1] << 16) | (result[2] << 8) | result[3];
                            if (v == 0) AuthGuard.Success(ip);
                            else AuthGuard.Fail(ip, "vnc");
                        }
                    }
                }
            }
        }
    }

    /// <summary>只读旁路：转发字节的同时把读到的内容交给回调，不改变时序。</summary>
    internal sealed class TapStream : Stream
    {
        readonly Stream inner;
        readonly Action<byte[], int, int> onRead;

        public TapStream(Stream inner, Action<byte[], int, int> onRead)
        {
            this.inner = inner;
            this.onRead = onRead;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            if (n > 0)
            {
                try { onRead(buffer, offset, n); }
                catch (Exception) { }
            }
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); }
        public override void Flush() { inner.Flush(); }
        public override bool CanRead { get { return inner.CanRead; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return inner.CanWrite; } }
        public override int ReadTimeout
        {
            get { return inner.ReadTimeout; }
            set { inner.ReadTimeout = value; }
        }
        public override int WriteTimeout
        {
            get { return inner.WriteTimeout; }
            set { inner.WriteTimeout = value; }
        }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    internal static class TunnelPump
    {
        public static void TwoWay(Stream a, Stream b)
        {
            Thread t = new Thread(delegate()
            {
                try { Copy(a, b); } catch (Exception) { }
                Close(a);
                Close(b);
            });
            t.IsBackground = true;
            t.Start();
            try { Copy(b, a); } catch (Exception) { }
            Close(a);
            Close(b);
        }

        static void Copy(Stream from, Stream to)
        {
            byte[] buf = new byte[65536];
            while (true)
            {
                int n = from.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                to.Write(buf, 0, n);
                to.Flush();
            }
        }

        static void Close(Stream s)
        {
            try { s.Close(); } catch (Exception) { }
        }
    }
}
