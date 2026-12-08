using System;
using System.IO;
using System.Text;

namespace NewLanVncViewer
{
    internal static class Log
    {
        static readonly object Lk = new object();
        static string path;

        public static void Init()
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, "viewer.log");
            }
            catch (Exception) { }
        }

        public static void Write(string msg)
        {
            try
            {
                lock (Lk)
                {
                    if (path == null) Init();
                    if (path == null) return;
                    Rotate();
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss,fff") + " " + msg + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }

        /// <summary>超过 2MB 时滚动为 viewer.log.1，避免 perf 日志无限增长。</summary>
        static void Rotate()
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 2 * 1024 * 1024) return;
                string old = path + ".1";
                try { if (File.Exists(old)) File.Delete(old); } catch (Exception) { }
                try { File.Move(path, old); } catch (Exception) { }
            }
            catch (Exception) { }
        }
    }
}
