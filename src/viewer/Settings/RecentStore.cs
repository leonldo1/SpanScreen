using System;
using System.Collections.Generic;
using System.IO;

namespace NewLanVncViewer
{
    internal static class RecentStore
    {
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
            try
            {
                List<string> list = Load();
                list.RemoveAll(delegate(string x) { return string.Equals(x, address, StringComparison.OrdinalIgnoreCase); });
                list.Insert(0, address);
                if (list.Count > 10) list.RemoveRange(10, list.Count - 10);
                File.WriteAllLines(PathFile, list.ToArray());
            }
            catch (Exception) { }
        }
    }
}
