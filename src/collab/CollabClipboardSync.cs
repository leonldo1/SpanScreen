using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 多屏协同双向剪贴板同步（文本 + PNG 图片，使用 GetClipboardSequenceNumber 防回环）。
    /// 运行在专用 STA 线程上，避免阻塞控制通道或与 WPF/WinForms 线程冲突。
    /// </summary>
    internal sealed class CollabClipboardSync : IDisposable
    {
        [DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();

        const int MaxTextBytes = 2 * 1024 * 1024;
        const int MaxPngBytes = 10 * 1024 * 1024;

        readonly Action<byte, byte[]> sendFrame;
        readonly object lk = new object();
        Thread pollThread;
        volatile bool running;
        uint lastSeq;
        uint suppressSeq;
        string lastSentText;
        string lastImageHash;

        public CollabClipboardSync(Action<byte, byte[]> sendCallback)
        {
            sendFrame = sendCallback;
        }

        public void Start()
        {
            if (running) return;
            running = true;
            lock (lk) lastSeq = GetClipboardSequenceNumber();
            pollThread = new Thread(PollLoop);
            pollThread.SetApartmentState(ApartmentState.STA);
            pollThread.IsBackground = true;
            pollThread.Name = "CollabClipboard";
            pollThread.Start();
        }

        void PollLoop()
        {
            while (running)
            {
                try
                {
                    uint seq = GetClipboardSequenceNumber();
                    bool shouldPush = false;
                    lock (lk)
                    {
                        if (seq != lastSeq)
                        {
                            lastSeq = seq;
                            if (seq != suppressSeq) shouldPush = true;
                        }
                    }
                    if (shouldPush) PushLocalClipboard();
                }
                catch (Exception) { }
                Thread.Sleep(350);
            }
        }

        void PushLocalClipboard()
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string txt = Clipboard.GetText();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        bool same;
                        lock (lk) same = string.Equals(txt, lastSentText, StringComparison.Ordinal);
                        if (!same)
                        {
                            byte[] b = Encoding.UTF8.GetBytes(txt);
                            if (b.Length <= MaxTextBytes)
                            {
                                lock (lk) { lastSentText = txt; lastImageHash = null; }
                                sendFrame(CollabProtocol.MsgClipText, b);
                            }
                        }
                    }
                    return;
                }
                if (Clipboard.ContainsImage())
                {
                    using (Image img = Clipboard.GetImage())
                    {
                        if (img == null) return;
                        // CA-13: 按像素数据计算 SHA-256 去重，彻底阻断 PNG→DIB→PNG 双向 10MB 回环风暴
                        string hash = ComputeImageHash(img);
                        if (!string.IsNullOrEmpty(hash))
                        {
                            lock (lk)
                            {
                                if (string.Equals(hash, lastImageHash, StringComparison.Ordinal)) return;
                            }
                        }
                        using (MemoryStream ms = new MemoryStream())
                        {
                            img.Save(ms, ImageFormat.Png);
                            if (ms.Length > 0 && ms.Length <= MaxPngBytes)
                            {
                                lock (lk) { lastSentText = null; lastImageHash = hash; }
                                sendFrame(CollabProtocol.MsgClipPng, ms.ToArray());
                            }
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        public void ApplyRemoteText(byte[] utf8)
        {
            if (utf8 == null || utf8.Length == 0 || utf8.Length > MaxTextBytes) return;
            string txt = Encoding.UTF8.GetString(utf8);
            RunSta(delegate
            {
                try
                {
                    lock (lk)
                    {
                        Clipboard.SetText(txt);
                        lastSentText = txt;
                        lastImageHash = null;
                        suppressSeq = GetClipboardSequenceNumber();
                        lastSeq = suppressSeq;
                    }
                }
                catch (Exception) { }
            });
        }

        public void ApplyRemotePng(byte[] png)
        {
            if (png == null || png.Length == 0 || png.Length > MaxPngBytes) return;
            RunSta(delegate
            {
                try
                {
                    using (MemoryStream ms = new MemoryStream(png))
                    using (Image img = Image.FromStream(ms))
                    {
                        string hash = ComputeImageHash(img);
                        lock (lk)
                        {
                            Clipboard.SetImage(img);
                            lastSentText = null;
                            lastImageHash = hash;
                            suppressSeq = GetClipboardSequenceNumber();
                            lastSeq = suppressSeq;
                        }
                    }
                }
                catch (Exception) { }
            });
        }

        static string ComputeImageHash(Image img)
        {
            try
            {
                if (img == null || img.Width <= 0 || img.Height <= 0 || img.Width > 8192 || img.Height > 8192)
                    return null;
                using (Bitmap bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                        g.DrawImage(img, 0, 0, img.Width, img.Height);
                    Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                    BitmapData bd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int bytes = Math.Abs(bd.Stride) * bd.Height;
                        byte[] raw = new byte[bytes + 8];
                        Buffer.BlockCopy(BitConverter.GetBytes(bmp.Width), 0, raw, 0, 4);
                        Buffer.BlockCopy(BitConverter.GetBytes(bmp.Height), 0, raw, 4, 4);
                        Marshal.Copy(bd.Scan0, raw, 8, bytes);
                        using (SHA256 sha = SHA256.Create())
                            return Convert.ToBase64String(sha.ComputeHash(raw));
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }
                }
            }
            catch (Exception) { return null; }
        }

        static void RunSta(Action action)
        {
            Thread t = new Thread(delegate() { action(); });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join(1500);
        }

        public void Stop()
        {
            running = false;
            Thread t = pollThread;
            if (t != null && t.IsAlive) { try { t.Join(800); } catch (Exception) { } }
            pollThread = null;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
