using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NewLanVncViewer
{
    internal sealed class HostEntry
    {
        public string Name = "";
        public string Address = "";
        public string Password = "";
        /// <summary>最近一次成功连接的时间（UTC ticks）；0 = 从未连接。用于卡片排序。</summary>
        public long LastConnected;
        /// <summary>是否用标准明文 VNC 连接（RealVNC Server 配成 VNC Password 时用）。</summary>
        public bool Plain;

        public override string ToString()
        {
            return (Name.Length > 0 ? Name + "  —  " : "") + Address;
        }
    }

    internal static class HostStore
    {
        // 多会话时多个窗口可能同时更新最近连接时间/密码，进程内必须串行。
        static readonly object Lk = new object();

        static string FilePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "hosts.txt");
            }
        }

        public static List<HostEntry> Load()
        {
            lock (Lk)
            {
                return LoadCore();
            }
        }

        static List<HostEntry> LoadCore()
        {
            List<HostEntry> list = new List<HostEntry>();
            try
            {
                if (!File.Exists(FilePath)) return list;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] p = line.Split('|');
                    if (p.Length < 2) continue;
                    HostEntry e = new HostEntry();
                    e.Name = Decode(p[0]);
                    e.Address = p[1];
                    e.Password = p.Length > 2 ? Decode(p[2]) : "";
                    // 第 4 字段是明文时间戳；旧三字段文件读不到就是 0（从未连接）
                    if (p.Length > 3) long.TryParse(p[3], out e.LastConnected);
                    if (p.Length > 4) e.Plain = p[4] == "1";
                    if (e.Address.Length > 0) list.Add(e);
                }
            }
            catch (Exception) { }
            return list;
        }

        public static void Save(List<HostEntry> list)
        {
            lock (Lk) { SaveCore(list); }
        }

        static void SaveCore(List<HostEntry> list)
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (HostEntry e in list)
                    lines.Add(Encode(e.Name) + "|" + e.Address + "|" + Encode(e.Password) +
                        "|" + e.LastConnected + "|" + (e.Plain ? "1" : "0"));
                File.WriteAllLines(FilePath, lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 整段加锁的读改写：两个窗口并发 Load→改→Save 时不会互相覆盖最近连接时间/密码。
        /// 回调里不要弹窗或做耗时操作。
        /// </summary>
        public static void Update(Action<List<HostEntry>> change)
        {
            if (change == null) return;
            lock (Lk)
            {
                List<HostEntry> list = LoadCore();
                change(list);
                SaveCore(list);
            }
        }

        static string Encode(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            try
            {
                byte[] raw = Encoding.UTF8.GetBytes(text);
                byte[] enc = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(enc);
            }
            catch (Exception) { return ""; }
        }

        static string Decode(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            try
            {
                byte[] enc = Convert.FromBase64String(text);
                byte[] raw = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(raw);
            }
            catch (Exception) { return ""; }
        }
    }
}
