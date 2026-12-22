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
                    lock (lk) lastImageHash = "";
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
                lock (lk)
                {
                    if (hash == lastImageHash) return;
                    lastImageHash = hash;
                }
                lastText = "";
                lastRich = "";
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
                // VN-05: 用减法比较避免 p + size 64位有符号整数溢出。
                if (size < 0 || size > data.Length - p) break;
                byte[] content = new byte[size];
                if (size > 0) Buffer.BlockCopy(data, p, content, 0, (int)size);
                p += (int)size;
                names.Add(name);
                contents.Add(content);
            }
            if (names.Count == 0) return;
            UiDispatcher.Post(delegate { ApplyRemoteFiles(names, contents); });
        }

        static bool IsWindowsReservedDeviceName(string seg)
        {
            if (string.IsNullOrEmpty(seg)) return false;
            string stem = seg;
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.Trim().ToUpperInvariant();
            switch (stem)
            {
                case "CON": case "PRN": case "AUX": case "NUL":
                case "COM1": case "COM2": case "COM3": case "COM4": case "COM5":
                case "COM6": case "COM7": case "COM8": case "COM9":
                case "LPT1": case "LPT2": case "LPT3": case "LPT4": case "LPT5":
                case "LPT6": case "LPT7": case "LPT8": case "LPT9":
                    return true;
                default:
                    return false;
            }
        }

        static string StripBidiControls(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool bidi = (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')
                    || c == '\u200E' || c == '\u200F' || c == '\u061C' || c < 0x20;
                if (bidi)
                {
                    if (sb == null) { sb = new StringBuilder(s.Length); sb.Append(s, 0, i); }
                }
                else if (sb != null) sb.Append(c);
            }
            return sb == null ? s : sb.ToString();
        }

        static bool HasReparsePointUnder(string rootFull, string fullPath)
        {
            try
            {
                string cur = Path.GetDirectoryName(fullPath);
                string rootNorm = rootFull.TrimEnd('\\');
                while (!string.IsNullOrEmpty(cur) && cur.Length >= rootNorm.Length)
                {
                    if (Directory.Exists(cur))
                    {
                        FileAttributes attr = File.GetAttributes(cur);
                        if ((attr & FileAttributes.ReparsePoint) != 0) return true;
                    }
                    if (string.Equals(cur.TrimEnd('\\'), rootNorm, StringComparison.OrdinalIgnoreCase)) break;
                    cur = Path.GetDirectoryName(cur);
                }
                return false;
            }
            catch (Exception) { return true; }
        }

        int clipConfirmActive;

        void ApplyRemoteFiles(List<string> names, List<byte[]> contents)
        {
            try
            {
                // 按相对路径重建目录树；目录项路径以 '/' 结尾，只有顶层项进剪贴板
                string root = Path.Combine(Path.GetTempPath(), "NewLanVncClip",
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
                Directory.CreateDirectory(root);
                string rootFull = Path.GetFullPath(root);
                string rootPrefix = rootFull.TrimEnd('\\') + "\\";
                System.Collections.Specialized.StringCollection list =
                    new System.Collections.Specialized.StringCollection();
                HashSet<string> usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // P0-01 / P2-19: 预清洗并做高危可执行文件拦截确认（普通文档/图片保持静默不打扰）
                List<string> highRiskNames = new List<string>();
                long highRiskBytes = 0;
                List<string[]> parsedParts = new List<string[]>(names.Count);
                List<bool> parsedIsDir = new List<bool>(names.Count);
                for (int i = 0; i < names.Count; i++)
                {
                    string rel = StripBidiControls(names[i] ?? "").Replace('\\', '/').TrimStart('/');
                    bool isDir = rel.EndsWith("/");
                    string[] parts = rel.TrimEnd('/').Split('/');
                    List<string> safeParts = new List<string>();
                    foreach (string part in parts)
                    {
                        string s = StripBidiControls(part ?? "");
                        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
                        // P0-01: Windows 文件 API 会自动剥离段尾空格与点号，必须先 TrimEnd 再拦截 "."/".."
                        s = s.Trim().TrimEnd('.', ' ');
                        if (s.Length == 0 || s == "." || s == "..") continue;
                        if (IsWindowsReservedDeviceName(s)) s = "_" + s;
                        safeParts.Add(s);
                    }
                    parsedParts.Add(safeParts.ToArray());
                    parsedIsDir.Add(isDir);
                    if (!isDir && safeParts.Count > 0)
                    {
                        string leaf = safeParts[safeParts.Count - 1];
                        long fileLen = (contents[i] != null ? contents[i].Length : 0);
                        // P2-19: 传入真实字节长度，使 >10MB 大文件与高危扩展名均触发确认
                        if (ChatFiles.NeedsConfirm(leaf, fileLen))
                        {
                            highRiskNames.Add(leaf);
                            highRiskBytes += fileLen;
                        }
                    }
                }

                if (highRiskNames.Count > 0)
                {
                    // N01-3: 单飞防重入，正在显示高危确认框期间直接拒绝并发高危帧，绝不嵌套叠窗困死 UI！
                    if (Interlocked.CompareExchange(ref clipConfirmActive, 1, 0) != 0)
                    {
                        Log.Audit("clipboard_highrisk_busy_dropped", "count", highRiskNames.Count, "first", highRiskNames[0]);
                        return;
                    }
                    bool allowHighRisk = false;
                    try
                    {
                        string summary = highRiskNames.Count == 1
                            ? highRiskNames[0]
                            : (highRiskNames[0] + " 等 " + highRiskNames.Count + " 个可执行/大文件");
                        using (ReceiveConfirmDialog dlg = new ReceiveConfirmDialog(
                            summary, ChatFiles.FormatSize(highRiskBytes), "本机剪贴板临时目录（高危或大文件）"))
                        {
                            allowHighRisk = (dlg.ShowDialog() == System.Windows.Forms.DialogResult.Yes);
                        }
                    }
                    catch (Exception) { allowHighRisk = false; }
                    finally { Interlocked.Exchange(ref clipConfirmActive, 0); }
                    if (!allowHighRisk)
                    {
                        Log.Audit("clipboard_highrisk_rejected", "count", highRiskNames.Count, "first", highRiskNames[0]);
                        return;
                    }
                }

                for (int i = 0; i < names.Count; i++)
                {
                    string[] safeParts = parsedParts[i];
                    bool isDir = parsedIsDir[i];
                    if (safeParts.Length == 0) continue;
                    string full = rootFull;
                    for (int k = 0; k < safeParts.Length; k++) full = Path.Combine(full, safeParts[k]);
                    string fullNorm;
                    try { fullNorm = Path.GetFullPath(full); }
                    catch (Exception) { continue; }
                    // P0-01: 强制规范化后前缀校验，彻底杜绝任何路径穿越写盘
                    if (!fullNorm.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Audit("clipboard_path_traversal_blocked", "raw", names[i] ?? "");
                        continue;
                    }
                    if (HasReparsePointUnder(rootFull, fullNorm)) continue;

                    if (isDir)
                    {
                        Directory.CreateDirectory(fullNorm);
                        if (safeParts.Length == 1) list.Add(fullNorm);
                    }
                    else
                    {
                        string parentDir = Path.GetDirectoryName(fullNorm);
                        Directory.CreateDirectory(parentDir);
                        if (HasReparsePointUnder(rootFull, fullNorm)) continue;
                        // 同批同名（旧版发送端）也不能互相覆盖：后到的自动改名（F1）。
                        string target = fullNorm;
                        int n = 1;
                        while (File.Exists(target) || usedFiles.Contains(target))
                        {
                            target = Path.Combine(parentDir,
                                Path.GetFileNameWithoutExtension(fullNorm) + " (" + (n++) + ")" +
                                Path.GetExtension(fullNorm));
                        }
                        File.WriteAllBytes(target, contents[i]);
                        ChatFiles.ApplyMarkOfTheWeb(target);
                        usedFiles.Add(target);
                        if (safeParts.Length == 1) list.Add(target);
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
                lock (lk) lastImageHash = "";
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
                lock (lk) lastImageHash = "";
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
                lock (lk) lastImageHash = "";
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
                lock (lk) lastImageHash = Hash(png);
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
                lastRich = "";
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        // AG-16: 顶层目录与文件同样检查 ReparsePoint；限制条目数 <= MaxClipEntries（防 ushort 截断）；
                        // 读盘按实际字节预算读取并校验，避免文件动态增长导致帧长失配。
                        const int MaxClipEntries = 4096;
                        List<string> paths = new List<string>();
                        List<string> rels = new List<string>();
                        List<string> usedRels = new List<string>();
                        long total = 0;
                        foreach (string r in roots)
                        {
                            if (total > MaxFileBytes || paths.Count >= MaxClipEntries) break;
                            if (Directory.Exists(r))
                            {
                                try
                                {
                                    if ((File.GetAttributes(r) & FileAttributes.ReparsePoint) != 0) continue;
                                }
                                catch (Exception) { continue; }
                                string name = Path.GetFileName(r.TrimEnd('\\', '/'));
                                if (string.IsNullOrEmpty(name)) name = "folder";
                                // 同批不同目录下的同名文件/文件夹各自保留（F1）
                                string relRoot = UniqueRel(usedRels, name + "/");
                                paths.Add(r); rels.Add(relRoot);
                                CollectClip(r, relRoot.TrimEnd('/'), paths, rels, ref total, MaxClipEntries);
                            }
                            else if (File.Exists(r))
                            {
                                FileInfo fi;
                                try
                                {
                                    fi = new FileInfo(r);
                                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                }
                                catch (Exception) { continue; }
                                // 0 字节文件也要传（与控制端一致）
                                if (total + fi.Length > MaxFileBytes) continue;
                                total += fi.Length;
                                paths.Add(r); rels.Add(UniqueRel(usedRels, fi.Name));
                            }
                        }
                        if (paths.Count == 0) return;

                        List<string> finalRels = new List<string>(paths.Count);
                        List<byte[]> finalContents = new List<byte[]>(paths.Count);
                        long payloadSize = 2;
                        long actualBytes = 0;
                        for (int i = 0; i < paths.Count && finalRels.Count < ushort.MaxValue; i++)
                        {
                            string rel = rels[i];
                            int nameByteLen = Encoding.UTF8.GetByteCount(rel);
                            if (nameByteLen <= 0 || nameByteLen > ushort.MaxValue) continue;
                            bool isDir = rel.EndsWith("/", StringComparison.Ordinal);
                            byte[] c;
                            if (isDir)
                            {
                                c = new byte[0];
                            }
                            else
                            {
                                long remain = MaxFileBytes - actualBytes;
                                if (remain < 0) break;
                                c = ReadFileBounded(paths[i], remain);
                                if (c == null) continue;
                                actualBytes += c.Length;
                            }
                            long entrySize = 2L + nameByteLen + 8L + c.Length;
                            if (payloadSize + entrySize > MaxFileBytes + 1024L * 1024) break;
                            payloadSize += entrySize;
                            finalRels.Add(rel);
                            finalContents.Add(c);
                        }
                        if (finalRels.Count == 0) return;

                        byte[] data = new byte[(int)payloadSize];
                        int pos = 0;
                        data[pos++] = (byte)(finalRels.Count >> 8);
                        data[pos++] = (byte)finalRels.Count;
                        for (int i = 0; i < finalRels.Count; i++)
                        {
                            byte[] n = Encoding.UTF8.GetBytes(finalRels[i]);
                            data[pos++] = (byte)(n.Length >> 8);
                            data[pos++] = (byte)n.Length;
                            n.CopyTo(data, pos); pos += n.Length;
                            long len = finalContents[i].Length;
                            for (int k = 0; k < 8; k++) data[pos++] = (byte)(len >> (56 - k * 8));
                            if (len > 0) Buffer.BlockCopy(finalContents[i], 0, data, pos, (int)len);
                            pos += (int)len;
                        }
                        lock (lk) lastImageHash = Hash(finalContents[0]);
                        Broadcast(5, data);
                        Log.Info("clipboard files published: " + finalRels.Count);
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

        static byte[] ReadFileBounded(string path, long maxBytes)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length > maxBytes) return null;
                    using (MemoryStream ms = new MemoryStream((int)Math.Min(fs.Length, 1024 * 1024)))
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        long read = 0;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            read += n;
                            if (read > maxBytes) return null;
                            ms.Write(buf, 0, n);
                        }
                        return ms.ToArray();
                    }
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>递归收集目录：目录项 rel 以 '/' 结尾，文件项正常路径；跳过 junction/符号链接。</summary>
        static void CollectClip(string dir, string rel, List<string> paths, List<string> rels, ref long total, int maxEntries)
        {
            if (paths.Count >= maxEntries) return;
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    if (paths.Count >= maxEntries) return;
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
                    if (paths.Count >= maxEntries) return;
                    try
                    {
                        DirectoryInfo di = new DirectoryInfo(d);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        paths.Add(d);
                        rels.Add(rel + "/" + di.Name + "/");
                        CollectClip(d, rel + "/" + di.Name, paths, rels, ref total, maxEntries);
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
            lock (lk) lastImageHash = "";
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
