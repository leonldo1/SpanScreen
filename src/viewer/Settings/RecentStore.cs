using System;
using System.Collections.Generic;
using System.IO;

namespace NewLanVncViewer
{
    internal static class RecentStore
    {
        static readonly object Lk = new object();

        static string PathFile
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "recent.txt");
            }
        }

        public static List<string> Load()
        {
            lock (Lk) { return LoadCore(); }
        }

        static List<string> LoadCore()
        {
            List<string> list = new List<string>();
            try
            {
                if (!File.Exists(PathFile)) return list;
                foreach (string line in File.ReadAllLines(PathFile))
                {
                    string t = line.Trim();
                    if (t.Length > 0 && !list.Contains(t)) list.Add(t);
                }
            }
            catch (Exception) { }
            return list;
        }

        public static void Add(string address)
        {
            if (string.IsNullOrEmpty(address)) return;
            string clean = address.Replace("\r", "").Replace("\n", "").Trim();
            if (clean.Length == 0) return;
            lock (Lk)
            {
                string path = PathFile;
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    List<string> list = LoadCore();
                    list.RemoveAll(delegate(string x) { return string.Equals(x, clean, StringComparison.OrdinalIgnoreCase); });
                    list.Insert(0, clean);
                    if (list.Count > 10) list.RemoveRange(10, list.Count - 10);
                    File.WriteAllLines(tmp, list.ToArray());
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                }
                catch (Exception)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
                }
            }
        }
    }
}
