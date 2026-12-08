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

        /// <summary>
        /// handler(cmd) 返回响应行。cmd 为 "STATUS" 或 "STOP"。
        /// </summary>
        public static void Start(Func<string, string> handler)
        {
            if (running) return;
            running = true;
            Thread t = new Thread(delegate() { Loop(handler); });
            t.IsBackground = true;
            t.Start();
        }

        public static void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            listener = null;
        }

        static void Loop(Func<string, string> handler)
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
                Log.Info("assist control listening on 127.0.0.1:" + Port);
            }
            catch (Exception e)
            {
                Log.Info("assist control listen failed: " + e.Message);
                running = false;
                return;
            }

            while (running)
            {
                TcpClient c = null;
                try
                {
                    c = listener.AcceptTcpClient();
                    c.ReceiveTimeout = 5000;
                    using (c)
                    using (NetworkStream s = c.GetStream())
                    using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                    using (StreamWriter w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        string line = r.ReadLine();
                        if (string.IsNullOrEmpty(line)) continue;
                        int sp = line.IndexOf(' ');
                        if (sp <= 0) { w.WriteLine("err no-token"); continue; }

                        string token = line.Substring(0, sp).Trim();
                        string cmd = line.Substring(sp + 1).Trim().ToUpperInvariant();
                        string expected = RegStore.ReadAgentToken();
                        if (string.IsNullOrEmpty(expected) || !string.Equals(token, expected, StringComparison.Ordinal))
                        {
                            Log.Info("assist control rejected: bad token");
                            w.WriteLine("err auth");
                            continue;
                        }
                        w.WriteLine(handler(cmd) ?? "err");
                    }
                }
                catch (Exception)
                {
                    if (!running) return;
                    Thread.Sleep(200);
                }
            }
        }
    }
}
