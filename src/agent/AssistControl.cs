using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 服务 ↔ 会话助手的本机控制通道（回环 TCP + Agent 令牌）。
    /// 助手用它查剩余时间、请求「停止协助」；服务在 SYSTEM 下监听，只接受带正确令牌的请求。
    /// 不用命名管道是为了避开 PipeSecurity 的额外引用与 ACL 细节，且可复用现有 Agent 令牌。
    /// </summary>
    internal static class AssistControl
    {
        public const int PortOffset = 100;   // 实际端口 = ServicePaths.AgentPortBase + 100

        public static int Port
        {
            get { return ServicePaths.AgentPortBase + PortOffset; }
        }

        static TcpListener listener;
        static volatile bool running;
        static int activeClients;
        const int MaxConcurrentClients = 8;
        const int MaxCmdBytes = 256;
        const int MaxRespBytes = 1024;

        /// <summary>
        /// handler(cmd) 返回响应文本。cmd 为 "STATUS"、"STOP" 或 "EXTEND"。
        /// AG-01: 同步绑定回环端口并启用 ExclusiveAddressUse，绑定失败返回 false 以便中止服务启动。
        /// </summary>
        public static bool Start(Func<string, string> handler)
        {
            if (running) return true;
            TcpListener l = null;
            try
            {
                l = new TcpListener(IPAddress.Loopback, Port);
                l.ExclusiveAddressUse = true;
                l.Start();
                listener = l;
                running = true;
                Log.Info("assist control listening on 127.0.0.1:" + Port);
            }
            catch (Exception e)
            {
                Log.Info("assist control listen failed: " + e.Message);
                try { if (l != null) l.Stop(); } catch (Exception) { }
                listener = null;
                running = false;
                return false;
            }
            Thread t = new Thread(delegate() { Loop(handler); });
            t.IsBackground = true;
            t.Start();
            return true;
        }

        public static void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            listener = null;
        }

        static void Loop(Func<string, string> handler)
        {
            while (running)
            {
                TcpClient c = null;
                try
                {
                    TcpListener l = listener;
                    if (l == null) return;
                    c = l.AcceptTcpClient();
                }
                catch (Exception)
                {
                    if (!running) return;
                    Thread.Sleep(200);
                    continue;
                }

                // AG-07: 异步有界并发处理，避免单慢速连接卡死控制通道导致 AgentHost 误退出。
                if (Interlocked.Increment(ref activeClients) > MaxConcurrentClients)
                {
                    Interlocked.Decrement(ref activeClients);
                    try { c.Close(); } catch (Exception) { }
                    continue;
                }
                TcpClient accepted = c;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { HandleClient(accepted, handler); }
                    finally { Interlocked.Decrement(ref activeClients); }
                });
            }
        }

        static void HandleClient(TcpClient c, Func<string, string> handler)
        {
            try
            {
                using (c)
                {
                    c.NoDelay = true;
                    c.ReceiveTimeout = 2000;
                    c.SendTimeout = 2000;
                    using (NetworkStream s = c.GetStream())
                    {
                        // AG-01: 复用 AgentAuth 双向 HMAC（服务端先向客户端证明身份，令牌永不明文传输）。
                        byte[] clientNonce = new byte[AgentAuth.NonceSize];
                        AgentAuth.ReadExact(s, clientNonce, clientNonce.Length);
                        string expected = RegStore.ReadAgentToken();
                        if (string.IsNullOrEmpty(expected)) return;

                        byte[] serverNonce = AgentAuth.NewNonce();
                        byte[] serverProof = AgentAuth.Proof(expected, "ctrl-server", serverNonce, clientNonce);
                        s.Write(serverNonce, 0, serverNonce.Length);
                        s.Write(serverProof, 0, serverProof.Length);
                        s.Flush();

                        byte[] clientProof = new byte[AgentAuth.ProofSize];
                        AgentAuth.ReadExact(s, clientProof, clientProof.Length);
                        if (!AgentAuth.Equal(clientProof, AgentAuth.Proof(expected, "ctrl-client", serverNonce, clientNonce)))
                        {
                            Log.Info("assist control rejected: bad hmac proof");
                            return;
                        }

                        // AG-07: 定长帧读命令（最大 256 字节），彻底杜绝无换行流 OOM。
                        byte[] lenBuf = new byte[2];
                        AgentAuth.ReadExact(s, lenBuf, 2);
                        int cmdLen = (lenBuf[0] << 8) | lenBuf[1];
                        if (cmdLen <= 0 || cmdLen > MaxCmdBytes) return;
                        byte[] cmdBytes = new byte[cmdLen];
                        AgentAuth.ReadExact(s, cmdBytes, cmdLen);
                        string cmd = Encoding.UTF8.GetString(cmdBytes).Trim().ToUpperInvariant();
                        if (string.IsNullOrEmpty(cmd)) return;

                        string resp = handler != null ? (handler(cmd) ?? "err") : "err";
                        byte[] respBytes = Encoding.UTF8.GetBytes(resp);
                        if (respBytes.Length > MaxRespBytes)
                        {
                            byte[] cut = new byte[MaxRespBytes];
                            Buffer.BlockCopy(respBytes, 0, cut, 0, MaxRespBytes);
                            respBytes = cut;
                        }
                        byte[] rlen = new byte[] { (byte)(respBytes.Length >> 8), (byte)respBytes.Length };
                        s.Write(rlen, 0, 2);
                        if (respBytes.Length > 0) s.Write(respBytes, 0, respBytes.Length);
                        s.Flush();
                    }
                }
            }
            catch (Exception) { }
        }
    }
}
