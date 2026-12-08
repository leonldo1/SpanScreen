using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NewLanVncViewer
{
    /// <summary>
    /// 卡片缩略图缓存：查看窗关闭时把最后一帧缩成 480×270 存本地。
    /// 只来自真实会话，绝不做后台定时抓图（会占被控端的单 IP 连接配额）。
    /// </summary>
    internal static class ThumbCache
    {
        const int TargetW = 480;
        const int TargetH = 270;
        const string Key = "thumbs";

        public static bool Enabled
        {
            get
            {
                string v = ViewerSettings.ReadValue(Key);
                // 默认开；显式写 0/false 才关
                if (string.IsNullOrEmpty(v)) return true;
                return v != "0" && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
            }
        }

        public static void SetEnabled(bool on)
        {
            ViewerSettings.WriteValue(Key, on ? "1" : "0");
            if (!on) ClearAll();
        }

        static string Dir
        {
            get
            {
                string d = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "NewLanVNC", "thumbs");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string PathFor(string address)
        {
            string key = (address ?? "").Trim().ToLowerInvariant().Replace(':', '_');
            foreach (char c in Path.GetInvalidFileNameChars())
                key = key.Replace(c, '_');
            if (key.Length == 0) key = "unknown";
            return Path.Combine(Dir, key + ".png");
        }

        /// <summary>缩略图超过 24 小时：卡片上加"缓存画面"角标，避免误以为实时。</summary>
        public static bool IsStale(string address)
        {
            try
            {
                string p = PathFor(address);
                if (!File.Exists(p)) return false;
                return DateTime.Now - File.GetLastWriteTime(p) > TimeSpan.FromHours(24);
            }
            catch (Exception) { return false; }
        }

        public static ImageSource Load(string address)
        {
            try
            {
                string p = PathFor(address);
                if (!File.Exists(p)) return null;
                BitmapImage bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(p, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch (Exception) { return null; }
        }

        /// <summary>后台线程调用：从帧缓冲快照生成 PNG，原子写。</summary>
        public static void Save(string address, byte[] pixels, int width, int height)
        {
            if (!Enabled || pixels == null || width <= 0 || height <= 0) return;
            try
            {
                // 近全黑（锁屏/黑屏）不留缩略图：既没信息量，也容易误导
                if (IsNearlyBlack(pixels, width, height)) return;

                BitmapSource src = BitmapSource.Create(width, height, 96, 96,
                    PixelFormats.Bgr32, null, pixels, width * 4);
                src.Freeze();

                // 先按 16:9 居中裁剪，再缩放到 480×270（非 16:9 远端不会变形）
                int cw = width, ch = height;
                double want = (double)TargetW / TargetH;
                double have = (double)width / height;
                int x = 0, y = 0;
                if (have > want) { cw = (int)(height * want); x = (width - cw) / 2; }
                else if (have < want) { ch = (int)(width / want); y = (height - ch) / 2; }
                CroppedBitmap crop = new CroppedBitmap(src, new System.Windows.Int32Rect(x, y, cw, ch));
                crop.Freeze();

                double scale = Math.Min((double)TargetW / cw, (double)TargetH / ch);
                TransformedBitmap scaled = new TransformedBitmap(crop, new ScaleTransform(scale, scale));
                scaled.Freeze();

                PngBitmapEncoder enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(scaled));

                string target = PathFor(address);
                string tmp = target + ".tmp";
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    enc.Save(fs);
                if (File.Exists(target))
                {
                    try { File.Replace(tmp, target, null); }
                    catch (Exception)
                    {
                        File.Copy(tmp, target, true);
                        try { File.Delete(tmp); } catch (Exception) { }
                    }
                }
                else File.Move(tmp, target);
            }
            catch (Exception e) { Log.Write("thumb save: " + e.Message); }
        }

        public static void Delete(string address)
        {
            try
            {
                string p = PathFor(address);
                if (File.Exists(p)) File.Delete(p);
            }
            catch (Exception) { }
        }

        public static void ClearAll()
        {
            try
            {
                foreach (string f in Directory.GetFiles(Dir, "*.png")) File.Delete(f);
            }
            catch (Exception) { }
        }

        static bool IsNearlyBlack(byte[] px, int w, int h)
        {
            try
            {
                // 抽样 1/64 像素，亮度都很低就判黑
                long sum = 0;
                int n = 0;
                int step = Math.Max(1, (w * h) / 4096);
                for (int i = 0; i < w * h; i += step)
                {
                    int o = i * 4;
                    sum += px[o] + px[o + 1] + px[o + 2];
                    n++;
                }
                return n > 0 && sum / (n * 3) < 8;
            }
            catch (Exception) { return false; }
        }
    }
}
