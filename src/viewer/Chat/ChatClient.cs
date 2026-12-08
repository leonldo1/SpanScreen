using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// 控制端聊天通道：16000 TLS + SNI nlv2-chat.local，VNC 密码挑战认证。
    /// 与看屏连接独立，支持文本、文件/图片双向收发。
    /// </summary>
    internal sealed class ChatClient : IDisposable
    {
        readonly TlsConnection conn;
        readonly Thread reader;
        readonly object writeLk = new object();
        readonly object queueLk = new object();
        /// <summary>发送队列元素：id 在入队时分配，UI 用它区分同名文件的卡片。</summary>
        struct SendJob
        {
            public int Id;
            public string Path;
            // int.MinValue = 普通发送；否则是"拖到远程画面"的落点（i32，可负）
            public int DropX;
            public int DropY;
            // 递归传目录时的相对路径（如 "photos/a.jpg"）；空表示普通单文件
            public string RelPath;
        }

        readonly Queue<SendJob> sendQueue = new Queue<SendJob>();
        int currentSendId = -1;
        volatile int cancelSendId = -1;
        // 已发完的文件 id → 名字：用于接住 FileEnd 之后才到的 FileError
        readonly Dictionary<int, string> sentNames = new Dictionary<int, string>();
        readonly object sentLk = new object();
        readonly string receiveDir = ChatFiles.ReceiveDir;
        volatile bool running;
        int failFlag;
        int nextFileId = 1;
        bool pumping;
        volatile int abortFileId = -1;
        // 断点续传：v2 对端会就每个 FileBegin 回一个 Resume(id, offset)
        int peerVersion = 1;
        readonly object resumeLk = new object();
        readonly ManualResetEvent resumeEvent = new ManualResetEvent(false);
        int resumeId = -1;
        long resumeOffset;

        // 反向递归传目录：id → 相对路径（被控端发来）
        const int MaxPendingFileIds = 256;
        readonly Dictionary<int, string> relPaths = new Dictionary<int, string>();
        // 文件夹传输的顶层目录：同名目录不能复用旧的（否则新文件会引用旧附件，F10）。
        sealed class FolderRootInfo { public string Name; public DateTime UsedUtc; }
        readonly Dictionary<string, FolderRootInfo> folderRoots =
            new Dictionary<string, FolderRootInfo>(StringComparer.OrdinalIgnoreCase);
        int recvId = -1;
        FileStream recvStream;
        string recvPart;
        string recvFinal;
        string recvName;
        long recvSize;
        long recvWritten;
        long lastAck;

        public event Action Invited;
        public event Action Accepted;
        public event Action<string> TextReceived;
        public event Action<string> PeerClosed;
        public event Action<string> Disconnected;
        public event Action<string, long> ReceiveBegin;
        public event Action<string, int> ReceiveProgress;
        public event Action<string, string> FileReceived;
        public event Action<string> ReceiveFailed;
        // 发送事件一律带文件 id：同名文件各有一张卡片，用名字做键会互相覆盖。
        public event Action<int, string, int> SendProgress;   // id, name, percent
        public event Action<int, string, string> SendFailed;  // id, name, message
        public event Action<int, string, string> SendDone;    // id, name, path
        public event Action<int, string> SendCancelled;       // id, name
        /// <summary>文件已发完、对端随后回报保存/校验失败（迟到的 FileError）。</summary>
        public event Action<int, string, string> SendRejected; // id, name, message
        /// <summary>拖到远程画面的执行结果：id、result(0成功/1拒收/2超时/3失败)、说明。</summary>
        public event Action<int, byte, string> DropResult;
        /// <summary>远端拖拽拦截到的清单：显示名、大小、是否目录、远端完整路径。</summary>
        public event Action<string[], long[], bool[], string[]> DragOutFiles;
        /// <summary>按偏移读到的远端文件块：请求 id、偏移、数据。</summary>
        public event Action<int, long, byte[]> FileBlock;

        /// <summary>
        /// 接收文件前的确认回调（由 UI 层注入）：返回 false 直接回 FileError 拒收。
        /// 在读取线程上同步调用，实现方负责切到 UI 线程并带超时自动拒绝。
        /// </summary>
        public Func<string, long, bool> ConfirmReceive;

        public bool IsConnected { get { return running; } }

        /// <summary>当前接收文件已写入的字节数（反向拖出判断"是否还有进展"用）。</summary>
        public long ReceivedFileBytes { get { return recvWritten; } }

        public string ReceiveDir { get { return receiveDir; } }

        public static ChatClient Connect(string host, int port, string password)
        {
            TlsConnection c = TlsConnection.ConnectChat(host, port);
            try
            {
                c.Stream.ReadTimeout = 60000;
                c.Stream.WriteTimeout = 60000;
                byte[] challenge = new byte[16];
                ReadExact(c.Stream, challenge, 0, 16);
                byte[] response = VncAuth.Response(password, challenge);
                c.Stream.Write(response, 0, response.Length);
                c.Stream.Flush();
                int status = c.Stream.ReadByte();
                if (status != 0)
                    throw new Exception("聊天通道认证失败（密码错误或服务端未升级）");
                c.Stream.ReadTimeout = Timeout.Infinite;
                // 发送侧不能无限等：文本发送在 UI 线程上，对端不读会把界面卡死。
                c.Stream.WriteTimeout = 10000;
                ChatClient cc = new ChatClient(c);
                cc.running = true;
                cc.reader.Start();
                return cc;
            }
            catch (Exception)
            {
                c.Dispose();
                throw;
            }
        }

        ChatClient(TlsConnection c)
        {
            conn = c;
            // 发送侧兜底：SendText 在 UI 线程同步写，对端"活着但不读"时不能无限阻塞。
            // 根治是发送排队列后台发送（V5.1.1），这里先保证最坏 10 秒后断开而不是冻界面。
            try { c.Tcp.SendTimeout = 10000; } catch (Exception) { }
            reader = new Thread(ReaderLoop);
            reader.IsBackground = true;
        }

        public void OpenChat(string name)
        {
            Send(ChatProtocol.TypeOpen, ChatFrames.BuildOpen(name));
        }

        public void CloseChat()
        {
            if (!running) return;
            try { ChatFrames.Write(conn.Stream, ChatProtocol.TypeClose, ChatFrames.BuildClose(0), writeLk); }
            catch (Exception) { Fail("聊天通道已断开"); }
        }

        public bool SendText(string text)
        {
            return Send(ChatProtocol.TypeText, Encoding.UTF8.GetBytes(text ?? ""));
        }

        /// <summary>在远端打开浏览器（kind=0）或资源管理器（kind=1）。</summary>
        public void SendShellOpen(byte kind, string target)
        {
            Send(ChatProtocol.TypeShellOpen, ChatFrames.BuildShellOpen(kind, target));
        }

        /// <summary>请求探测远端正在拖拽的文件（被控端在用户会话里铺透明 IDropTarget）。</summary>
        public void SendDragOutProbe()
        {
            Send(ChatProtocol.TypeDragOutProbe, new byte[0]);
        }

        /// <summary>请被控端把这些路径的文件发过来（反向拖拽的拉取）。</summary>
        public void SendPullFiles(string[] paths)
        {
            if (paths == null || paths.Length == 0) return;
            Send(ChatProtocol.TypeFilePull, ChatFrames.BuildFilePull(paths));
        }

        /// <summary>
        /// 拖文件夹到远程画面前，先把目录树（含空目录）建出来。
        /// 只靠后续文件的相对路径，空目录会全部丢失（F7）。
        /// </summary>
        public bool SendDirectories(string[] relPaths)
        {
            if (!running || relPaths == null || relPaths.Length == 0) return false;
            foreach (string rel in relPaths)
            {
                if (string.IsNullOrEmpty(rel)) continue;
                if (!Send(ChatProtocol.TypeMakeDir, Encoding.UTF8.GetBytes(rel))) return false;
            }
            return true;
        }

        /// <summary>按偏移读取远端文件块（延迟渲染拖放的 IStream 用）。</summary>
        public void SendFileRead(int id, long offset, int len, string path)
        {
            Send(ChatProtocol.TypeFileRead, ChatFrames.BuildFileRead(id, offset, len, path));
        }

        /// <summary>加入发送队列并返回每个文件的 id（UI 用 id 建卡片，同名文件也不会互相覆盖）。</summary>
        /// <param name="onQueued">
        /// 入队完成、发送线程启动之前回调（参数为本次入队的 id）。
        /// 拖拽进度的 UI 必须在这里登记 id：否则小文件可能在 UI 注册之前就发完，
        /// SendDone 丢失，进度条会一直停在“发送中”。
        /// </param>
        public int[] SendFiles(string[] paths, int dropX = int.MinValue, int dropY = 0,
            string[] relPaths = null, Action<int[]> onQueued = null)
        {
            if (paths == null || paths.Length == 0) return new int[0];
            List<int> ids = new List<int>();
            bool start = false;
            lock (queueLk)
            {
                foreach (string p in paths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    int id = Interlocked.Increment(ref nextFileId);
                    string rel = relPaths != null && ids.Count < relPaths.Length ? relPaths[ids.Count] : "";
                    sendQueue.Enqueue(new SendJob { Id = id, Path = p, DropX = dropX, DropY = dropY, RelPath = rel });
                    ids.Add(id);
                }
                if (!pumping && ids.Count > 0) { pumping = true; start = true; }
            }
            int[] queued = ids.ToArray();
            if (onQueued != null && queued.Length > 0)
            {
                try { onQueued(queued); }
                catch (Exception) { }   // UI 登记失败不能让文件传输中断
            }
            if (start)
            {
                Thread t = new Thread(PumpFiles);
                t.IsBackground = true;
                t.Start();
            }
            return queued;
        }

        /// <summary>
        /// 取消某个文件：还在队列里的直接移除；正在发送的发 TypeFileCancel 让对端删掉 .part，
        /// 发送循环在下一个分块前停下。两种情况都不会再触发 SendFailed。
        /// </summary>
        public int CancelSend(int id)
        {
            if (id <= 0) return 0;
            bool removed = false;
            lock (queueLk)
            {
                if (sendQueue.Count > 0)
                {
                    List<SendJob> keep = new List<SendJob>(sendQueue.Count);
                    foreach (SendJob job in sendQueue)
                    {
                        if (job.Id == id) removed = true;
                        else keep.Add(job);
                    }
                    if (removed)
                    {
                        sendQueue.Clear();
                        foreach (SendJob job in keep) sendQueue.Enqueue(job);
                    }
                }
            }
            // 1 = 已从队列移除（不会再有事件）；2 = 正在发送（等 SendCancelled 事件）；0 = 已完成/找不到
            if (removed) return 1;
            if (currentSendId == id) { cancelSendId = id; return 2; }
            return 0;
        }

        /// <summary>发送一帧；false = 通道已断/写失败（调用方据此决定是否保留草稿）。</summary>
        bool Send(byte type, byte[] payload)
        {
            if (!running) return false;
            try { ChatFrames.Write(conn.Stream, type, payload, writeLk); return true; }
            catch (Exception) { Fail("聊天通道已断开"); return false; }
        }

        void PumpFiles()
        {
            while (true)
            {
                SendJob job;
                lock (queueLk)
                {
                    if (sendQueue.Count == 0) { pumping = false; return; }
                    job = sendQueue.Dequeue();
                }
                try { SendOneFile(job.Id, job.Path, job.DropX, job.DropY, job.RelPath); }
                catch (Exception e)
                {
                    string name = Path.GetFileName(job.Path);
                    Action<int, string, string> h = SendFailed;
                    if (h != null) h(job.Id, name, e.Message);
                }
            }
        }

        void SendOneFile(int id, string path, int dropX, int dropY, string relPath)
        {
            if (!running) throw new Exception("聊天通道已断开");
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) throw new Exception("文件不存在");
            if (fi.Length > ChatProtocol.MaxFileSize) throw new Exception("文件超过 4GB");
            currentSendId = id;
            cancelSendId = -1;
            byte kind = ChatFiles.IsImage(fi.Name) ? (byte)1 : (byte)0;
            // 落点必须在 FileBegin 之前发：接收端据此把文件放进临时目录并在收完后执行拖放
            if (dropX != int.MinValue)
                Send(ChatProtocol.TypeFileDrop, ChatFrames.BuildDrop(id, dropX, dropY));
            if (!string.IsNullOrEmpty(relPath))
                Send(ChatProtocol.TypeFileRelPath, ChatFrames.BuildRelPath(id, relPath));
            if (!Send(ChatProtocol.TypeFileBegin, ChatFrames.BuildFileBegin(id, kind, fi.Name, fi.Length)))
                throw new Exception("聊天通道已断开");

            // v2：等接收端回报"已收到多少"，从断点继续；老端不回，3 秒超时后从头传。
            // 正常情况接收端会立即回（哪怕 offset=0），所以不会真的有 3 秒延迟。
            long offset = 0;
            // 本版暂停续传：即使对端宣告 v2 也不等待 Resume，一律从 0 发送
            if (ChatProtocol.ResumeSupported && peerVersion >= 2)
            {
                lock (resumeLk) { resumeId = id; resumeOffset = 0; }
                resumeEvent.Reset();
                if (resumeEvent.WaitOne(3000)) { lock (resumeLk) offset = resumeOffset; }
                lock (resumeLk) resumeId = -1;
                if (offset < 0 || offset > fi.Length) offset = 0;
                if (offset > 0) Log.Write("file resume from " + offset + " / " + fi.Length);
            }

            byte[] buf = new byte[ChatProtocol.ChunkSize];
            long total = offset;
            int lastPct = -1;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (offset > 0) fs.Position = offset;
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    if (cancelSendId == id)
                    {
                        cancelSendId = -1;
                        // 通知对端删掉 .part，别让半截文件占着续传位
                        Send(ChatProtocol.TypeFileCancel, ChatFrames.BuildU32(id));
                        currentSendId = -1;
                        Action<int, string> hc = SendCancelled;
                        if (hc != null) hc(id, fi.Name);
                        return;
                    }
                    if (abortFileId == id) { abortFileId = -1; throw new Exception("对方拒绝接收文件"); }
                    if (!Send(ChatProtocol.TypeFileChunk, ChatFrames.BuildFileChunk(id, buf, n)))
                        throw new Exception("聊天通道已断开");
                    if (!running) throw new Exception("聊天通道已断开");
                    total += n;
                    int pct = fi.Length == 0 ? 100 : (int)(total * 100 / fi.Length);
                    if (pct >= lastPct + 5 || pct == 100)
                    {
                        lastPct = pct;
                        Action<int, string, int> h = SendProgress;
                        if (h != null) h(id, fi.Name, pct);
                    }
                }
            }
            // 结束帧写失败时不能还报告"已发出"：对端根本不知道文件结束（F4）。
            if (!Send(ChatProtocol.TypeFileEnd, ChatFrames.BuildU32(id)))
                throw new Exception("聊天通道已断开");
            currentSendId = -1;
            // 记下 id → 名字：FileEnd 之后对端仍可能回 FileError（改名/校验失败），
            // 那属于"迟到的失败"，要能更新已经标为"已发出"的卡片。
            lock (sentLk)
            {
                sentNames[id] = fi.Name;
                while (sentNames.Count > 64)
                {
                    foreach (int key in sentNames.Keys) { sentNames.Remove(key); break; }
                }
            }
            Action<int, string, string> done = SendDone;
            if (done != null) done(id, fi.Name, path);
        }

        void ReaderLoop()
        {
            try
            {
                while (running)
                {
                    byte type;
                    byte[] payload;
                    if (!ChatFrames.Read(conn.Stream, out type, out payload)) break;
                    HandleFrame(type, payload);
                }
            }
            catch (Exception) { }
            finally
            {
                running = false;
                // 重启续传前保留 .part 供续传；暂停续传期间不再复用，断线即清理本次残片
                AbortReceive(ChatProtocol.ResumeSupported);
                Fail("聊天通道已断开");
            }
        }

        void HandleFrame(byte type, byte[] p)
        {
            switch (type)
            {
                case ChatProtocol.TypeAccept:
                    {
                        // Accept 载荷带对端版本；老端不带载荷 → 按 v1 处理（不启用续传）
                        peerVersion = (p != null && p.Length >= 2) ? ChatFrames.GetU16(p, 0) : 1;
                        Action h = Accepted;
                        if (h != null) h();
                        break;
                    }
                case ChatProtocol.TypeFileResume:
                    {
                        if (p != null && p.Length >= 12)
                        {
                            int id = ChatFrames.GetU32(p, 0);
                            long off = ChatFrames.GetU64(p, 4);
                            lock (resumeLk)
                            {
                                if (id == resumeId) { resumeOffset = off; resumeEvent.Set(); }
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeInvite:
                    {
                        Action h = Invited;
                        if (h != null) h();
                        break;
                    }
                case ChatProtocol.TypeClose:
                    {
                        AbortReceive();
                        Action<string> h = PeerClosed;
                        if (h != null) h("对方已关闭聊天");
                        break;
                    }
                case ChatProtocol.TypeText:
                    {
                        string text = Encoding.UTF8.GetString(p);
                        Action<string> h = TextReceived;
                        if (h != null) h(text);
                        break;
                    }
                case ChatProtocol.TypeFileReadResult:
                    {
                        if (p.Length >= 12)
                        {
                            int rid = ChatFrames.GetU32(p, 0);
                            long off = ChatFrames.GetU64(p, 4);
                            byte[] data = new byte[p.Length - 12];
                            if (data.Length > 0) Buffer.BlockCopy(p, 12, data, 0, data.Length);
                            Action<int, long, byte[]> h = FileBlock;
                            if (h != null) h(rid, off, data);
                        }
                        break;
                    }
                case ChatProtocol.TypeDragOutFiles:
                    {
                        if (p.Length >= 2)
                        {
                            int count = (p[0] << 8) | p[1];
                            int pos = 2;
                            List<string> names = new List<string>();
                            List<long> sizes = new List<long>();
                            List<bool> dirs = new List<bool>();
                            List<string> full = new List<string>();
                            for (int i = 0; i < count && pos + 11 <= p.Length; i++)
                            {
                                int len = (p[pos] << 8) | p[pos + 1]; pos += 2;
                                if (len <= 0 || pos + len + 9 > p.Length) break;
                                names.Add(Encoding.UTF8.GetString(p, pos, len)); pos += len;
                                long sz = 0;
                                for (int k = 0; k < 8; k++) sz = (sz << 8) | p[pos + k];
                                pos += 8;
                                dirs.Add(p[pos++] != 0);
                                sizes.Add(sz);
                                if (pos + 2 > p.Length) break;
                                int flen = (p[pos] << 8) | p[pos + 1]; pos += 2;
                                if (flen < 0 || pos + flen > p.Length) break;
                                full.Add(Encoding.UTF8.GetString(p, pos, flen)); pos += flen;
                            }
                            Action<string[], long[], bool[], string[]> h = DragOutFiles;
                            if (h != null) h(names.ToArray(), sizes.ToArray(), dirs.ToArray(), full.ToArray());
                        }
                        break;
                    }
                case ChatProtocol.TypeFileRelPath:
                    {
                        if (p.Length >= 5)
                        {
                            int rid = ChatFrames.GetU32(p, 0);
                            string rel = Encoding.UTF8.GetString(p, 4, p.Length - 4);
                            lock (relPaths)
                            {
                                if (relPaths.ContainsKey(rid) || relPaths.Count < MaxPendingFileIds)
                                    relPaths[rid] = rel;
                                else
                                    Log.Write("chat relpath limit reached");
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeFileBegin:
                    BeginReceive(p);
                    break;
                case ChatProtocol.TypeFileChunk:
                    WriteChunk(p);
                    break;
                case ChatProtocol.TypeFileEnd:
                    EndReceive(p);
                    break;
                case ChatProtocol.TypeFileCancel:
                    {
                        // 对端取消的是它自己正在发的文件（= 本端正在接收的那个）。
                        // 只按 id 中止对应接收，不能误伤反方向同时进行的文件（F2）。
                        int cid = p != null && p.Length >= 4 ? ChatFrames.GetU32(p, 0) : -1;
                        if (cid < 0 || cid == recvId) AbortReceive();
                        break;
                    }
                case ChatProtocol.TypeFileDropResult:
                    {
                        if (p.Length >= 5)
                        {
                            int id = ChatFrames.GetU32(p, 0);
                            byte result = p[4];
                            string msg = p.Length > 5 ? Encoding.UTF8.GetString(p, 5, p.Length - 5) : "";
                            Action<int, byte, string> h = DropResult;
                            if (h != null) h(id, result, msg);
                        }
                        break;
                    }
                case ChatProtocol.TypeFileError:
                    {
                        if (p.Length >= 4)
                        {
                            int fid = ChatFrames.GetU32(p, 0);
                            string msg = p.Length > 4 ? Encoding.UTF8.GetString(p, 4, p.Length - 4) : "对方拒绝接收";
                            string name = null;
                            lock (sentLk) sentNames.TryGetValue(fid, out name);
                            if (name != null)
                            {
                                // 文件已发完，这是迟到的保存/校验失败：把"已发出"改回失败
                                Action<int, string, string> rej = SendRejected;
                                if (rej != null) rej(fid, name, msg);
                            }
                            else
                            {
                                // 对端保存"本端发出的文件"失败：只让发送循环停手。
                                // 绝不能 AbortReceive——id 空间两端独立，可能正好撞上正在接收的文件，
                                // 把反方向的 B 一起中断（F2）。
                                abortFileId = fid;
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypePing:
                    Send(ChatProtocol.TypePong, new byte[0]);
                    break;
            }
        }

        void BeginReceive(byte[] p)
        {
            // 续传启用时保留旧 .part；暂停续传期间不应复用，直接清掉
            AbortReceive(ChatProtocol.ResumeSupported);
            if (p.Length < 15) return;
            int id = ChatFrames.GetU32(p, 0);
            int nameLen = ChatFrames.GetU16(p, 5);
            if (p.Length < 7 + nameLen + 8) return;
            string name = Encoding.UTF8.GetString(p, 7, nameLen);
            long size = ChatFrames.GetU64(p, 7 + nameLen);
            if (size < 0 || size > ChatProtocol.MaxFileSize)
            {
                Send(ChatProtocol.TypeFileError, ChatFrames.BuildU32(id));
                return;
            }
            string safeName = ChatFiles.SafeName(name);
            try
            {
                Directory.CreateDirectory(receiveDir);
                recvName = safeName;

                // 续传判定：同名 .part 存在、长度在 (0,size) 之间、且 .meta 记录的原大小一致
                long offset = 0;
                string target = Path.Combine(receiveDir, safeName);
                string targetPart = target + ".part";
                if (ChatProtocol.ResumeSupported && peerVersion >= 2 && File.Exists(targetPart))
                {
                    long partLen = new FileInfo(targetPart).Length;
                    if (partLen > 0 && partLen < size && MetaMatches(targetPart, size)) offset = partLen;
                    else { TryDelete(targetPart); TryDelete(targetPart + ".meta"); }
                }

                // 只有从头接收才需要确认（续传说明上次已经确认过这个文件）
                if (offset == 0)
                {
                    Func<string, long, bool> confirm = ConfirmReceive;
                    // confirm == null 时放行：反向拖拽/剪贴板/未开聊天窗的场景没有确认回调，
                    // 原来的写法会静默拒收 .bat/.exe/>10MB 文件，界面上只能干等超时。
                    if (confirm != null && ChatFiles.NeedsConfirm(safeName, size) && !confirm(safeName, size))
                    {
                        Send(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "对方拒绝接收文件"));
                        Action<string> rej = ReceiveFailed;
                        if (rej != null) rej("已拒绝接收：" + safeName);
                        return;
                    }
                }

                if (offset > 0)
                {
                    recvFinal = target;
                    recvPart = targetPart;
                }
                else
                {
                    string dir = receiveDir;
                    string rel;
                    lock (relPaths) relPaths.TryGetValue(id, out rel);
                    if (!string.IsNullOrEmpty(rel))
                    {
                        // 反向递归目录：落到当前用户桌面下，保持目录树；绝对路径/UNC/ADS 一律拒绝
                        string relDir = Path.GetDirectoryName(rel.Replace('/', '\\')) ?? "";
                        // 顶层目录同名时整份换新根（保留内部相对路径），而不是逐个文件改名（F10）。
                        string[] rootParts = relDir.Split(
                            new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                        if (rootParts.Length > 0)
                        {
                            string actual = ResolveFolderRoot(rootParts[0]);
                            if (rootParts.Length > 1)
                                relDir = actual + "\\" + string.Join("\\",
                                    rootParts, 1, rootParts.Length - 1);
                            else
                                relDir = actual;
                        }
                        dir = ChatFiles.SafeJoinUnder(
                            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), relDir);
                        if (dir == null)
                        {
                            Send(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "目标路径不合法"));
                            Action<string> bad = ReceiveFailed;
                            if (bad != null) bad("目标路径不合法：" + safeName);
                            return;
                        }
                        Directory.CreateDirectory(dir);
                    }
                    recvFinal = ChatFiles.UniquePath(dir, recvName);
                    recvPart = recvFinal + ".part";
                }

                recvStream = new FileStream(recvPart,
                    offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                recvId = id;
                recvSize = size;
                recvWritten = offset;
                lastAck = 0;
                WriteMeta(recvPart, size);
                if (ChatProtocol.ResumeSupported && peerVersion >= 2)
                    Send(ChatProtocol.TypeFileResume, ChatFrames.BuildResume(id, offset));
                Action<string, long> h = ReceiveBegin;
                if (h != null) h(recvName, size);
            }
            catch (Exception e)
            {
                recvId = -1;
                Action<string> h = ReceiveFailed;
                if (h != null) h(e.Message);
                // 带上原因：否则对端只能显示"对方拒绝接收"，看不出是磁盘/权限问题
                Send(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, e.Message));
            }
        }

        /// <summary>
        /// 为一份传入文件夹选一个不冲突的桌面根目录。同一批（30 秒内连续到达）沿用同一个根；
        /// 新的一次传输若桌面已有同名目录，则整份落到 "名字 (n)"（F10）。
        /// </summary>
        string ResolveFolderRoot(string root)
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            lock (folderRoots)
            {
                FolderRootInfo info;
                if (folderRoots.TryGetValue(root, out info) &&
                    (DateTime.UtcNow - info.UsedUtc).TotalSeconds < 30)
                {
                    info.UsedUtc = DateTime.UtcNow;
                    return info.Name;
                }
                string actual = root;
                string candidate = Path.Combine(desktop, actual);
                int n = 1;
                while (Directory.Exists(candidate) || File.Exists(candidate))
                {
                    actual = root + " (" + (n++) + ")";
                    candidate = Path.Combine(desktop, actual);
                }
                info = new FolderRootInfo();
                info.Name = actual;
                info.UsedUtc = DateTime.UtcNow;
                folderRoots[root] = info;
                if (!string.Equals(actual, root, StringComparison.Ordinal))
                    Log.Write("chat folder root: " + root + " -> " + actual);
                return actual;
            }
        }

        /// <summary>.part 旁边的元数据只记原文件大小，用来避免"同名不同文件"被错误续传。</summary>
        static bool MetaMatches(string part, long size)
        {
            try
            {
                string meta = part + ".meta";
                if (!File.Exists(meta)) return false;
                return File.ReadAllText(meta).Trim() == size.ToString();
            }
            catch (Exception) { return false; }
        }

        static void WriteMeta(string part, long size)
        {
            try { File.WriteAllText(part + ".meta", size.ToString()); } catch (Exception) { }
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        void WriteChunk(byte[] p)
        {
            if (p.Length < 4 || recvStream == null) return;
            int id = ChatFrames.GetU32(p, 0);
            if (id != recvId) return;
            try
            {
                int count = p.Length - 4;
                if (recvWritten + count > recvSize)
                {
                    AbortReceive();
                    Send(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "文件超出声明大小，已中止"));
                    Action<string> over = ReceiveFailed;
                    if (over != null) over("文件超出声明大小，已中止");
                    return;
                }
                recvStream.Write(p, 4, count);
                recvWritten += count;
                if (recvWritten - lastAck >= 4L * 1024 * 1024)
                {
                    lastAck = recvWritten;
                    Send(ChatProtocol.TypeFileAck, ChatFrames.BuildAck(recvId, recvWritten));
                }
                int pctNow = (int)(recvWritten * 100 / Math.Max(1, recvSize));
                int pctPrev = (int)((recvWritten - count) * 100 / Math.Max(1, recvSize));
                if (pctNow != pctPrev)
                {
                    Action<string, int> h = ReceiveProgress;
                    if (h != null) h(recvName, pctNow);
                }
            }
            catch (Exception e)
            {
                // 写盘失败（磁盘满/权限/句柄失效）必须回报发送端：
                // 否则后续块与 End 会因 recvStream==null 被静默丢弃，对方仍显示"已发出"。
                try { Send(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, e.Message)); } catch (Exception) { }
                AbortReceive();
                Action<string> h = ReceiveFailed;
                if (h != null) h(e.Message);
            }
        }

        void EndReceive(byte[] p)
        {
            if (p.Length < 4 || recvStream == null) return;
            int id = ChatFrames.GetU32(p, 0);
            if (id != recvId) return;
            string name = recvName;
            string final = recvFinal;
            try
            {
                recvStream.Close();
                recvStream = null;
                if (recvWritten != recvSize)
                {
                    try { if (File.Exists(recvPart)) File.Delete(recvPart); } catch (Exception) { }
                    Send(ChatProtocol.TypeFileError, ChatFrames.BuildU32(recvId));
                    Action<string> hf = ReceiveFailed;
                    if (hf != null)
                        hf("文件不完整：" + recvWritten + "/" + recvSize + " 字节，已丢弃");
                    return;
                }
                if (File.Exists(final))
                    final = ChatFiles.UniquePath(Path.GetDirectoryName(final) ?? receiveDir, name);
                File.Move(recvPart, final);
                TryDelete(recvPart + ".meta");
                Send(ChatProtocol.TypeFileAck, ChatFrames.BuildAck(recvId, recvWritten));
                Action<string, string> h = FileReceived;
                if (h != null) h(name, final);
            }
            catch (Exception e)
            {
                // 字节都收齐了但改名/写盘失败，也必须回报发送端，否则对方会以为成功。
                try { Send(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, e.Message)); } catch (Exception) { }
                Action<string> h = ReceiveFailed;
                if (h != null) h(e.Message);
                try { if (recvPart != null && File.Exists(recvPart)) File.Delete(recvPart); } catch (Exception) { }
            }
            finally
            {
                lock (relPaths) relPaths.Remove(id);
                recvId = -1;
                recvPart = null;
                recvFinal = null;
                recvName = null;
                recvStream = null;
            }
        }

        void AbortReceive(bool keepPart = false)
        {
            try { if (recvStream != null) recvStream.Close(); } catch (Exception) { }
            recvStream = null;
            if (!keepPart)
            {
                try { if (recvPart != null && File.Exists(recvPart)) File.Delete(recvPart); } catch (Exception) { }
                try { if (recvPart != null && File.Exists(recvPart + ".meta")) File.Delete(recvPart + ".meta"); } catch (Exception) { }
            }
            recvId = -1;
            recvPart = null;
            recvFinal = null;
            recvName = null;
        }

        void Fail(string message)
        {
            if (Interlocked.Exchange(ref failFlag, 1) != 0) return;
            running = false;
            try { conn.Dispose(); } catch (Exception) { }
            Action<string> h = Disconnected;
            if (h != null) h(message);
        }

        static void ReadExact(Stream s, byte[] buf, int off, int len)
        {
            while (len > 0)
            {
                int n = s.Read(buf, off, len);
                if (n <= 0) throw new IOException("连接已关闭");
                off += n;
                len -= n;
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref failFlag, 1);
            running = false;
            AbortReceive();
            try { conn.Dispose(); } catch (Exception) { }
        }
    }
}
