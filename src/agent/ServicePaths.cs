using System;
using System.IO;
using System.Reflection;

namespace NewLanVnc
{
    internal static class ServicePaths
    {
        public const string TunnelServiceName = "NewLanVncTunnel";
        public const string EngineServiceName = "NewLanVncEngine";
        // 16000 与旧版 LAN-VNC（套壳 RealVNC，默认 15900）物理错开，同一台机器可并存；
        // 引擎端口 = Port + 10（16010），助手端口从 AgentPortBase 起（16020）。
        public const int DefaultPort = 16000;
        public const int AgentPortBase = 16020;

        public static string DataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NewLanVNC"); }
        }

        public static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NewLanVNC"); }
        }

        public static string InstalledExe
        {
            get { return Path.Combine(InstallDir, "SpanScreen.exe"); }
        }

        /// <summary>5.x 的安装文件名；合并改名后，老机器升级时停掉它并清理。</summary>
        public static string LegacyInstalledExe
        {
            get { return Path.Combine(InstallDir, "新LAN-VNC被控端.exe"); }
        }

        /// <summary>5.8.x 的安装文件名；改名到 SpanScreen 后升级时清理。</summary>
        public static string PreviousInstalledExe
        {
            get { return Path.Combine(InstallDir, "新LAN-VNC.exe"); }
        }

        public static string EngineDir
        {
            get { return Path.Combine(DataDir, "engine"); }
        }

        public static string LogDir
        {
            get { return Path.Combine(DataDir, "logs"); }
        }

        public static string ServiceLog
        {
            get { return Path.Combine(LogDir, "service.log"); }
        }

        public static void EnsureLogDir()
        {
            try { Directory.CreateDirectory(LogDir); } catch (Exception) { }
        }

        public static string CurrentExe
        {
            get
            {
                try { return Assembly.GetExecutingAssembly().Location; }
                catch (Exception) { return Environment.GetCommandLineArgs()[0]; }
            }
        }
    }
}
