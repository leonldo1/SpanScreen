using System;
using System.IO;

namespace NewLanVnc
{
    internal static class Firewall
    {
        public static void EnsureRules(string appPath, int port)
        {
            if (!Program.IsAdmin()) return;
            if (port < 1 || port > 65535) return;
            string full;
            try { full = Path.GetFullPath(appPath); }
            catch (Exception) { return; }
            if (!File.Exists(full) || HasBadChars(full)) return;
            AddProgramRule("NewLanVncWrapper", full);
            AddPortRule("NewLanVncPorts", port);
        }

        static bool HasBadChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x20 || c == '"' || c == '\0') return true;
            }
            return false;
        }

        static void AddProgramRule(string name, string path)
        {
            RunNetsh("advfirewall firewall delete rule name=\"" + name + "\"");
            RunNetsh("advfirewall firewall add rule name=\"" + name + "\" dir=in action=allow program=\"" + path + "\" enable=yes profile=domain,private");
        }

        static void AddPortRule(string name, int port)
        {
            RunNetsh("advfirewall firewall delete rule name=\"" + name + "\"");
            RunNetsh("advfirewall firewall add rule name=\"" + name + "\" dir=in action=allow protocol=TCP localport=" + port + " enable=yes profile=domain,private");
        }

        static void RunNetsh(string args)
        {
            try
            {
                string netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
                int exit = SafeProcess.RunHidden(netsh, args, 15000);
                if (exit != 0) Log.Info("firewall: netsh exit=" + exit + " args=" + args);
            }
            catch (Exception e) { Log.Info("firewall error: " + e.Message); }
        }
    }
}
