using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NewLanVnc
{
    internal static class NativeClipboard
    {
        [DllImport("user32.dll")]
        public static extern uint GetClipboardSequenceNumber();
    }

    /// <summary>
    /// 剪贴板中枢：文本（UTF-8）+ 图片（PNG）。
    /// 被控端轮询本机剪贴板并广播；控制端通过 15900 TLS 的 nlv2-clip2 通道同步。
    /// </summary>
    internal sealed class ClipboardHub
    {
        public const int MaxImageBytes = 20 * 1024 * 1024;
        /// <summary>剪贴板文件：单文件上限（format 5）。</summary>
        public const int MaxFileBytes = 100 * 1024 * 1024;
        const int MaxImagePixels = 16000000;

        // 单接收端上限：按字节而不是按帧——20MB 的图片帧按 8 帧算能堆到 160MB。
        const int MaxQueuedFrames = 64;                 // 小文本帧的条数兜底
        const long MaxQueuedBytes = 32L * 1024 * 1024;  // 字节预算

        struct ClipFrame
        {
            public int Format;      // 1=文本 2=图片
            public byte[] Packet;   // 帧头 + 载荷
        }

        readonly object lk = new object();
        readonly List<ClipClient> clients = new List<ClipClient>();
        string lastText = "";
        string lastRich = "";        // 富文本（HTML/RTF）的哈希，用于防回环
        string lastImageHash = "";
        uint lastSeq;
        int encodingImage;

        /// <summary>
        /// 单个接收端的发送通道。广播只入队、不写网络：
        /// 已认证对端如果"活着但不读"，TCP 发送缓冲写满后同步 Write 会无限阻塞，
        /// 而被控端是在 UI 线程（500ms 剪贴板轮询）里触发广播的，会直接冻住界面。
        /// 队列有界，满了丢最旧的快照（剪贴板内容本身是覆盖语义），不影响正确性。
        /// </summary>
        sealed class ClipClient
        {
            public readonly Stream Stream;
            readonly object lk = new object();
            readonly Queue<ClipFrame> queue = new Queue<ClipFrame>();
            long queuedBytes;
            bool closed;
            long dropped;

            public ClipClient(Stream s)
            {
                Stream = s;
            }

            public void Enqueue(int format, byte[] packet)
            {
                lock (lk)
                {
                    if (closed) return;
                    // 图片是覆盖语义：没发出去的旧图片留着没意义，直接换掉。
                    if (format == 2) DropPendingImages();
                    // 文本帧不在上面主动丢（用户可能正要粘贴），只有整体超预算/条数上限时才淘汰。
                    if (format == 5)
                    {
                        // 文件帧单帧可达 100MB：清空旧帧，不参与 32MB 预算淘汰
                        while (queue.Count > 0) DropOldest();
                    }
                    else
                    {
                        while (queue.Count > 0 &&
                               (queuedBytes + packet.Length > MaxQueuedBytes || queue.Count >= MaxQueuedFrames))
                            DropOldest();
                    }
                    queue.Enqueue(new ClipFrame { Format = format, Packet = packet });
                    queuedBytes += packet.Length;
                    Monitor.Pulse(lk);
                }
            }

            /// <summary>丢掉未发送的图片帧，文本帧全部保留。</summary>
            void DropPendingImages()
            {
                if (queue.Count == 0) return;
                Queue<ClipFrame> kept = new Queue<ClipFrame>(queue.Count);
                while (queue.Count > 0)
                {
                    ClipFrame f = queue.Dequeue();
                    if (f.Format == 2) { queuedBytes -= f.Packet.Length; dropped++; }
                    else kept.Enqueue(f);
                }
                while (kept.Count > 0) queue.Enqueue(kept.Dequeue());
            }

            /// <summary>优先丢最旧的图片帧；没有图片时才丢最旧的文本帧。</summary>
            void DropOldest()
            {
                Queue<ClipFrame> kept = new Queue<ClipFrame>(queue.Count);
                bool droppedImage = false;
                while (queue.Count > 0)
                {
                    ClipFrame f = queue.Dequeue();
                    if (!droppedImage && f.Format == 2)
                    {
                        droppedImage = true;
                        queuedBytes -= f.Packet.Length;
                        dropped++;
                        continue;
                    }
                    kept.Enqueue(f);
                }
                if (!droppedImage && kept.Count > 0)
                {
                    ClipFrame f = kept.Dequeue();
                    queuedBytes -= f.Packet.Length;
                    dropped++;
                }
                while (kept.Count > 0) queue.Enqueue(kept.Dequeue());
            }

            public long TakeDropped()
            {
                lock (lk) { long d = dropped; dropped = 0; return d; }
            }

            public void Close()
            {
                lock (lk)
                {
                    if (closed) return;
                    closed = true;
                    Monitor.Pulse(lk);
                }
                try { Stream.Close(); } catch (Exception) { }
            }

            public void Run(ClipboardHub hub)
            {
                while (true)
                {
                    ClipFrame frame;
                    lock (lk)
                    {
                        while (queue.Count == 0)
                        {
                            if (closed) return;
                            Monitor.Wait(lk, 1000);
                            if (closed) return;
                        }
                        frame = queue.Dequeue();
                        queuedBytes -= frame.Packet.Length;
                    }
                    long d = TakeDropped();
                    if (d > 0) Log.Info("clipboard: 对端过慢，丢弃 " + d + " 个旧快照");
                    try
                    {
                        Stream.Write(frame.Packet, 0, frame.Packet.Length);
                        Stream.Flush();
                    }
                    catch (Exception)
                    {
                        hub.Detach(this);
                        return;
                    }
                }
            }
        }

        public ClipboardHub()
        {
        }

        public void Attach(Stream s)
        {
            ClipClient c = new ClipClient(s);
            lock (lk)
            {
                // 连接时不推送当前剪贴板；先对齐序列号，等用户下次复制再同步。
                lastText = "";
                lastImageHash = "";
                lastSeq = NativeClipboard.GetClipboardSequenceNumber();
                clients.Add(c);
            }
            Thread t = new Thread(delegate() { c.Run(this); });
            t.IsBackground = true;
            t.Name = "clip-send";
            t.Start();
        }

        public void Detach(Stream s)
        {
            ClipClient found = null;
            lock (lk)
            {
                for (int i = 0; i < clients.Count; i++)
                {
                    if (clients[i].Stream == s) { found = clients[i]; clients.RemoveAt(i); break; }
                }
            }
            if (found != null) found.Close();
        }

        void Detach(ClipClient c)
        {
            lock (lk) clients.Remove(c);
            c.Close();
        }

        /// <summary>改密码/停止协助时断开所有剪贴板接收端。</summary>
        public void KickAll()
        {
            ClipClient[] copy;
            lock (lk) { copy = clients.ToArray(); clients.Clear(); }
            foreach (ClipClient c in copy) c.Close();
        }

        public void Poll()
        {
            lock (lk) { if (clients.Count == 0) return; }
            uint seq = NativeClipboard.GetClipboardSequenceNumber();
            if (seq == lastSeq) return;
            try
            {
                // 富文本优先：RTF 保真最好，其次 HTML；帧里同时带纯文本，老版本/记事本仍能粘。
                // 文件优先：复制文件时剪贴板通常也带文件名文本，先发文件才不会退化成纯文本
                if (TryPublishFiles(seq)) return;
                if (TryPublishRich(seq)) return;
                if (Clipboard.ContainsText())
                {
                    string t = Clipboard.GetText();
                    lastSeq = seq;
                    if (t == null || t.Length == 0 || t.Length > 1024 * 1024) return;
                    if (t == lastText) return;
                    lastText = t;
                    lastRich = "";
                    lastImageHash = "";
                    BroadcastText(t);
                    return;
                }
                if (Clipboard.ContainsImage())
                {
                    if (Interlocked.CompareExchange(ref encodingImage, 1, 0) != 0) return;
                    bool started = false;
                    try
                    {
                        lastSeq = seq;
                        using (Image img = Clipboard.GetImage())
                        {
                            if (img == null) return;
                            if (img.Width <= 0 || img.Height <= 0 ||
                                (long)img.Width * img.Height > MaxImagePixels)
                            {
                                Log.Info("剪贴板图片尺寸过大，未同步");
                                return;
                            }
                            Bitmap clone = new Bitmap(img);
                            started = true;
                            Task.Run((Action)delegate
                            {
                                byte[] png = null;
                                try { png = EncodePng(clone); }
                                catch (Exception) { }
                                finally
                                {
                                    clone.Dispose();
                                    Interlocked.Exchange(ref encodingImage, 0);
                                }
                                if (png == null) return;
                                try
                                {
                                    UiDispatcher.Post(delegate { PublishImage(png); });
                                }
                                catch (InvalidOperationException) { }
                            });
                        }
                    }
                    catch (Exception) { }
                    finally
                    {
                        if (!started) Interlocked.Exchange(ref encodingImage, 0);
                    }
                }
            }
            catch (Exception) { }
        }

        void PublishImage(byte[] png)
        {
            try
            {
                if (png == null || png.Length == 0 || png.Length > MaxImageBytes) return;
                string hash = Hash(png);
                if (hash == lastImageHash) return;
                lastImageHash = hash;
                lastText = "";
                BroadcastImage(png);
            }
            catch (Exception) { }
        }

        public void OnRemoteText(string text)
        {
            if (text == null) return;
            UiDispatcher.Post(delegate { ApplyRemoteText(text); });
        }

        /// <summary>控制端 Ctrl+C 的文件（format 5）：文件数 + 每个"名称 + 大小 + 内容"。</summary>
        public void OnRemoteFiles(byte[] data)
        {
            if (data == null || data.Length < 2) return;
            int count = (data[0] << 8) | data[1];
            int p = 2;
            List<string> names = new List<string>();
            List<byte[]> contents = new List<byte[]>();
            for (int i = 0; i < count && p + 10 <= data.Length; i++)
            {
                int nlen = (data[p] << 8) | data[p + 1]; p += 2;
                if (nlen <= 0 || p + nlen + 8 > data.Length) break;
                string name = Encoding.UTF8.GetString(data, p, nlen); p += nlen;
                long size = 0;
                for (int k = 0; k < 8; k++) size = (size << 8) | data[p + k];
                p += 8;
                if (size < 0 || p + size > data.Length) break;
                byte[] content = new byte[size];
                if (size > 0) Buffer.BlockCopy(data, p, content, 0, (int)size);
                p += (int)size;
                names.Add(name);
                contents.Add(content);
            }
            if (names.Count == 0) return;
            UiDispatcher.Post(delegate { ApplyRemoteFiles(names, contents); });
        }

        void ApplyRemoteFiles(List<string> names, List<byte[]> contents)
        {
            try
            {
                // 按相对路径重建目录树；目录项路径以 '/' 结尾，只有顶层项进剪贴板
                string root = Path.Combine(Path.GetTempPath(), "NewLanVncClip",
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
                Directory.CreateDirectory(root);
                System.Collections.Specialized.StringCollection list =
                    new System.Collections.Specialized.StringCollection();
                HashSet<string> usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < names.Count; i++)
                {
                    string rel = (names[i] ?? "").Replace('\\', '/').TrimStart('/');
                    bool isDir = rel.EndsWith("/");
                    string[] parts = rel.TrimEnd('/').Split('/');
                    List<string> safeParts = new List<string>();
                    foreach (string part in parts)
                    {
                        string s = part ?? "";
                        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
                        if (s.Length == 0 || s == "." || s == "..") continue;   // 防路径穿越
                        safeParts.Add(s);
                    }
                    if (safeParts.Count == 0) continue;
                    string full = root;
                    for (int k = 0; k < safeParts.Count; k++) full = Path.Combine(full, safeParts[k]);
                    if (isDir)
                    {
                        Directory.CreateDirectory(full);
                        if (safeParts.Count == 1) list.Add(full);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(full));
                        // 同批同名（旧版发送端）也不能互相覆盖：后到的自动改名（F1）。
                        string target = full;
                        int n = 1;
                        while (File.Exists(target) || usedFiles.Contains(target))
                        {
                            target = Path.Combine(Path.GetDirectoryName(full),
                                Path.GetFileNameWithoutExtension(full) + " (" + (n++) + ")" +
                                Path.GetExtension(full));
                        }
                        File.WriteAllBytes(target, contents[i]);
                        usedFiles.Add(target);
                        if (safeParts.Count == 1) list.Add(target);
                    }
                }
                if (list.Count == 0) return;
                Clipboard.SetFileDropList(list);
                // 必须回写序列号：否则下一轮 Poll 会把自己刚写的剪贴板当成"本机新复制"，
                // 再发回控制端，形成 1.5 秒一次的无限乒乓。
                lastSeq = NativeClipboard.GetClipboardSequenceNumber();
                MarkAssistWrite(lastSeq);
                lastText = "";
                lastRich = "";
                lastImageHash = "";
                Log.Info("clipboard files applied: " + list.Count);
            }
            catch (Exception e) { Log.Info("clipboard files apply: " + e.Message); }
        }

        public void OnRemoteImage(byte[] png)
        {
            if (png == null || png.Length == 0) return;
            Log.Info("clipboard image received: " + png.Length + " bytes");
            UiDispatcher.Post(delegate { ApplyRemoteImage(png); });
        }

        /// <summary>
        /// 标记"这次剪贴板变化来自被控端通道"。
        /// 合二为一后同机的控制端也在读剪贴板（邀请识别、剪贴板同步），靠这个标记让它跳过：
        /// 1) 不把协助通道收到的内容再推回远端（回环）；
        /// 2) 不因为内容里含 newlanvnc:// 邀请链接就误弹"收到连接信息"。
        /// </summary>
        static void MarkAssistWrite(uint seq)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "clip-assist.seq"), seq.ToString());
            }
            catch (Exception) { }
        }

        void ApplyRemoteText(string text)
        {
            try
            {
                if (text.Length == 0) return;
                if (Clipboard.ContainsText() && Clipboard.GetText() == text)
                {
                    lastText = text;
                    return;
                }
                Clipboard.SetText(text);
                lastText = text;
                lastRich = "";
                lastImageHash = "";
                lastSeq = NativeClipboard.GetClipboardSequenceNumber();
                MarkAssistWrite(lastSeq);
                BroadcastText(text);
            }
            catch (Exception e) { Log.Info("clipboard set: " + e.Message); }
        }

        public void OnRemoteRich(int format, byte[] data)
        {
            if (data == null || data.Length < 4) return;
            int plainLen = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
            if (plainLen < 0 || plainLen > data.Length - 4) return;
            string plain = Encoding.UTF8.GetString(data, 4, plainLen);
            string rich = Encoding.UTF8.GetString(data, 4 + plainLen, data.Length - 4 - plainLen);
            UiDispatcher.Post(delegate { ApplyRemoteRich(format, plain, rich); });
        }

        /// <summary>写富文本剪贴板：同时放富格式与纯文本，粘到记事本也不会丢内容。</summary>
        void ApplyRemoteRich(int format, string plain, string rich)
        {
            try
            {
                if (string.IsNullOrEmpty(rich)) return;
                DataObject dobj = new DataObject();
                if (format == 4) dobj.SetData(DataFormats.Rtf, rich);
                else dobj.SetData(DataFormats.Html, ClipHtml.Build(rich));
                if (!string.IsNullOrEmpty(plain)) dobj.SetData(DataFormats.UnicodeText, plain);
                Clipboard.SetDataObject(dobj, true);
                lastText = plain ?? "";
                lastRich = Hash(Encoding.UTF8.GetBytes(rich));
                lastImageHash = "";
                lastSeq = NativeClipboard.GetClipboardSequenceNumber();
                MarkAssistWrite(lastSeq);
                // 与文本/图片一致：同步给其它已连接的旁观端（来源端会靠 hash 去重跳过）。
                BroadcastRich(format, plain, rich);
            }
            catch (Exception e) { Log.Info("clipboard set rich: " + e.Message); }
        }

        void ApplyRemoteImage(byte[] png)
        {
            try
            {
                if (PngTooLarge(png)) { Log.Info("远端剪贴板图片尺寸过大，已忽略"); return; }
                using (MemoryStream ms = new MemoryStream(png))
                using (Image img = Image.FromStream(ms))
                {
                    Clipboard.SetImage(img);
                }
                lastImageHash = Hash(png);
                lastText = "";
                lastRich = "";
                lastSeq = NativeClipboard.GetClipboardSequenceNumber();
                MarkAssistWrite(lastSeq);
                BroadcastImage(png);
            }
            catch (Exception e) { Log.Info("clipboard set image: " + e.Message); }
        }

        static bool PngTooLarge(byte[] png)
        {
            if (png == null || png.Length < 24) return true;
            if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return true;
            uint w = (uint)((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19]);
            uint h = (uint)((png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);
            return w == 0 || h == 0 || (long)w * h > MaxImagePixels;
        }

        /// <summary>
        /// 若剪贴板带富文本（RTF 优先、其次 HTML）就发 format 3/4，并附带纯文本；
        /// 返回 true 表示本次 Poll 已处理。
        /// </summary>
        /// <summary>
        /// 剪贴板里有文件（Ctrl+C 复制文件）时发 format 5：
        /// [文件数 u16] + 每个 [名称长度 u16][名称][大小 u64][内容]。
        /// 最多 10 个，总量上限 MaxFileBytes（100MB）。
        /// </summary>
        int publishingFiles;   // 0=空闲 1=后台读盘中，防止 500ms 轮询重复触发

        bool TryPublishFiles(uint seq)
        {
            try
            {
                if (!Clipboard.ContainsFileDropList()) return false;
                // 只做"取路径 + 校验"，读盘和编码放后台：100MB 文件在 UI 线程读会卡住轮询
                if (Interlocked.CompareExchange(ref publishingFiles, 1, 0) != 0) return true;
                System.Collections.Specialized.StringCollection list = Clipboard.GetFileDropList();
                if (list == null || list.Count == 0) { publishingFiles = 0; return false; }

                List<string> roots = new List<string>();
                foreach (string p in list) if (!string.IsNullOrEmpty(p)) roots.Add(p);
                if (roots.Count == 0) { publishingFiles = 0; return false; }

                lastSeq = seq;
                lastText = "";
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        // rels 里的目录项以 '/' 结尾（内容为空），控制端据此建目录
                        List<string> paths = new List<string>();
                        List<string> rels = new List<string>();
                        List<string> usedRels = new List<string>();
                        long total = 0;
                        foreach (string r in roots)
                        {
                            if (total > MaxFileBytes) break;
                            if (Directory.Exists(r))
                            {
                                string name = Path.GetFileName(r.TrimEnd('\\', '/'));
                                if (string.IsNullOrEmpty(name)) name = "folder";
                                // 同批不同目录下的同名文件/文件夹各自保留（F1）
                                string relRoot = UniqueRel(usedRels, name + "/");
                                paths.Add(r); rels.Add(relRoot);
                                CollectClip(r, relRoot.TrimEnd('/'), paths, rels, ref total);
                            }
                            else if (File.Exists(r))
                            {
                                FileInfo fi = new FileInfo(r);
                                // 0 字节文件也要传（与控制端一致）
                                if (total + fi.Length > MaxFileBytes) continue;
                                total += fi.Length;
                                paths.Add(r); rels.Add(UniqueRel(usedRels, fi.Name));
                            }
                        }
                        if (paths.Count == 0) { publishingFiles = 0; return; }

                        List<byte[]> contents = new List<byte[]>(paths.Count);
                        int size = 2;
                        for (int i = 0; i < paths.Count; i++)
                        {
                            bool isDir = rels[i].EndsWith("/", StringComparison.Ordinal);
                            byte[] c = isDir ? new byte[0] : File.ReadAllBytes(paths[i]);
                            contents.Add(c);
                            size += 2 + Encoding.UTF8.GetByteCount(rels[i]) + 8 + c.Length;
                        }
                        byte[] data = new byte[size];
                        int pos = 0;
                        data[pos++] = (byte)(paths.Count >> 8);
                        data[pos++] = (byte)paths.Count;
                        for (int i = 0; i < paths.Count; i++)
                        {
                            byte[] n = Encoding.UTF8.GetBytes(rels[i]);
                            data[pos++] = (byte)(n.Length >> 8);
                            data[pos++] = (byte)n.Length;
                            n.CopyTo(data, pos); pos += n.Length;
                            long len = contents[i].Length;
                            for (int k = 0; k < 8; k++) data[pos++] = (byte)(len >> (56 - k * 8));
                            Buffer.BlockCopy(contents[i], 0, data, pos, (int)len); pos += (int)len;
                        }
                        lastImageHash = Hash(contents[0]);
                        Broadcast(5, data);
                        Log.Info("clipboard files published: " + paths.Count);
                    }
                    catch (Exception e) { Log.Info("clipboard files: " + e.Message); }
                    finally { publishingFiles = 0; }
                });
                return true;
            }
            catch (Exception e) { publishingFiles = 0; Log.Info("clipboard files: " + e.Message); return false; }
        }

        /// <summary>同批相对路径去重：不同目录的同名项要各自保留（F1）。目录以 '/' 结尾。</summary>
        static string UniqueRel(List<string> used, string rel)
        {
            rel = (rel ?? "").Replace('\\', '/');
            bool dir = rel.EndsWith("/");
            string body = dir ? rel.Substring(0, rel.Length - 1) : rel;
            int slash = body.LastIndexOf('/');
            string dirPart = slash >= 0 ? body.Substring(0, slash + 1) : "";
            string name = slash >= 0 ? body.Substring(slash + 1) : body;
            string ext = dir ? "" : Path.GetExtension(name);
            string stem = dir ? name : name.Substring(0, name.Length - ext.Length);
            string candidate = rel;
            int n = 1;
            while (used.Exists(delegate(string x)
            {
                // 目录项带结尾 '/'，与同名文件在 Windows 上仍会冲突：去掉斜杠比较。
                return string.Equals(x.TrimEnd('/'), candidate.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);
            }))
            {
                candidate = dirPart + stem + " (" + (n++) + ")" + ext + (dir ? "/" : "");
            }
            used.Add(candidate);
            return candidate;
        }

        /// <summary>递归收集目录：目录项 rel 以 '/' 结尾，文件项正常路径；跳过 junction/符号链接。</summary>
        static void CollectClip(string dir, string rel, List<string> paths, List<string> rels, ref long total)
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        FileInfo fi = new FileInfo(f);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (total + fi.Length > MaxFileBytes)
                        {
                            Log.Info("clipboard tree truncated at 100MB: " + f);
                            return;
                        }
                        total += fi.Length;
                        paths.Add(f);
                        rels.Add(rel + "/" + fi.Name);
                    }
                    catch (Exception) { }
                }
                foreach (string d in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        DirectoryInfo di = new DirectoryInfo(d);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        paths.Add(d);
                        rels.Add(rel + "/" + di.Name + "/");
                        CollectClip(d, rel + "/" + di.Name, paths, rels, ref total);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        bool TryPublishRich(uint seq)
        {
            string rich = null;
            int format = 0;
            try
            {
                rich = Clipboard.GetData(DataFormats.Rtf) as string;
                if (!string.IsNullOrEmpty(rich)) format = 4;
            }
            catch (Exception) { }
            if (format == 0)
            {
                try
                {
                    string cf = Clipboard.GetData(DataFormats.Html) as string;
                    if (!string.IsNullOrEmpty(cf))
                    {
                        rich = ClipHtml.ExtractFragment(cf);
                        if (!string.IsNullOrEmpty(rich)) format = 3;
                    }
                }
                catch (Exception) { }
            }
            if (format == 0) return false;

            lastSeq = seq;
            if (rich.Length > 1024 * 1024) return true;   // 太大不同步
            string hash = Hash(Encoding.UTF8.GetBytes(rich));
            if (hash == lastRich) return true;

            string plain = "";
            try { if (Clipboard.ContainsText()) plain = Clipboard.GetText() ?? ""; } catch (Exception) { }
            if (plain.Length > 1024 * 1024) plain = "";

            lastRich = hash;
            lastText = plain;
            lastImageHash = "";
            BroadcastRich(format, plain, rich);
            return true;
        }

        /// <summary>富文本帧载荷：u32 纯文本长度 + 纯文本(UTF-8) + 富文本(UTF-8)。</summary>
        void BroadcastRich(int format, string plain, string rich)
        {
            // 先单独发一帧纯文本：旧版对端不认识 format 3/4，整帧会被静默丢弃，
            // 不这样做的话"新控制端 + 旧被控端"复制富文本会导致对方剪贴板完全不动。
            if (!string.IsNullOrEmpty(plain)) BroadcastText(plain);

            byte[] p = Encoding.UTF8.GetBytes(plain ?? "");
            byte[] r = Encoding.UTF8.GetBytes(rich ?? "");
            byte[] packet = new byte[4 + p.Length + r.Length];
            packet[0] = (byte)(p.Length >> 24);
            packet[1] = (byte)(p.Length >> 16);
            packet[2] = (byte)(p.Length >> 8);
            packet[3] = (byte)p.Length;
            Buffer.BlockCopy(p, 0, packet, 4, p.Length);
            Buffer.BlockCopy(r, 0, packet, 4 + p.Length, r.Length);
            Broadcast(format, packet);
        }

        void BroadcastText(string text)
        {
            Broadcast(1, Encoding.UTF8.GetBytes(text ?? ""));
        }

        void BroadcastImage(byte[] png)
        {
            Broadcast(2, png);
        }

        void Broadcast(int format, byte[] data)
        {
            // 帧头 + 载荷合成一个包，多个接收端共用（包内容是不可变的）。
            byte[] packet = new byte[5 + data.Length];
            packet[0] = (byte)format;
            packet[1] = (byte)(data.Length >> 24);
            packet[2] = (byte)(data.Length >> 16);
            packet[3] = (byte)(data.Length >> 8);
            packet[4] = (byte)data.Length;
            Buffer.BlockCopy(data, 0, packet, 5, data.Length);

            ClipClient[] copy;
            lock (lk) copy = clients.ToArray();
            foreach (ClipClient c in copy) c.Enqueue(format, packet);
        }

        static byte[] EncodePng(Image img)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    img.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch (Exception) { return null; }
        }

        static string Hash(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(data));
        }
    }

    internal static class ClipboardChannel
    {
        /// <summary>调用方（TLS 网关或已校验令牌的会话助手）必须先完成认证。</summary>
        public static void Handle(Stream s, ClipboardHub hub)
        {
            bool attached = false;
            try
            {
                hub.Attach(s);
                attached = true;
                while (true)
                {
                    byte[] h = new byte[5];
                    if (ChatFrames.ReadExact(s, h, 0, 5) < 5) break;
                    int format = h[0];
                    int len = (h[1] << 24) | (h[2] << 16) | (h[3] << 8) | h[4];
                    if (len < 0 || len > ClipboardHub.MaxFileBytes + 1024 * 1024) break;
                    byte[] data = new byte[len];
                    if (len > 0 && ChatFrames.ReadExact(s, data, 0, len) < len) break;
                    if (format == 1) hub.OnRemoteText(Encoding.UTF8.GetString(data));
                    else if (format == 2) hub.OnRemoteImage(data);
                    else if (format == 3 || format == 4) hub.OnRemoteRich(format, data);
                    else if (format == 5) hub.OnRemoteFiles(data);
                }
            }
            catch (Exception) { }
            finally
            {
                if (attached) hub.Detach(s);
            }
        }
    }
}
