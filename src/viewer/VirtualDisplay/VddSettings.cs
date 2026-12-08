using System;
using System.IO;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>VDD 的运行时设置文件（C:\VirtualDisplayDriver\vdd_settings.xml）。</summary>
    internal static class VddSettings
    {
        public const string RuntimeDir = @"C:\VirtualDisplayDriver";

        public static void WriteDefaultsIfMissing()
        {
            try
            {
                Directory.CreateDirectory(RuntimeDir);
                string path = Path.Combine(RuntimeDir, "vdd_settings.xml");
                // 必须用受控的小模式集：VDD 24.12.24 在 Win10 19045 上若模式过多
                // （例如 16 个分辨率 × 6 个全局刷新率 = 112 个）会导致 IddCx
                // MonitorArrival 返回 STATUS_NOT_SUPPORTED，虚拟屏完全不出现。
                // 5 个分辨率 × 6 个刷新率 = 35 个 target mode 已验证可成功到达。
                File.WriteAllText(path, BuildXml(), new UTF8Encoding(false));
                Log.Write("vdd settings written " + path);
            }
            catch (Exception e) { Log.Write("vdd settings: " + e.Message); }
        }

        static string BuildXml()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<?xml version='1.0' encoding='utf-8'?>");
            sb.AppendLine("<vdd_settings>");
            sb.AppendLine("  <monitors><count>1</count></monitors>");
            sb.AppendLine("  <gpu><friendlyname>default</friendlyname></gpu>");
            sb.AppendLine("  <global>");
            // 扩展屏只需要 60Hz；多档刷新率会把每个分辨率乘出大量 target mode。
            foreach (int hz in new int[] { 60 })
                sb.AppendLine("    <g_refresh_rate>" + hz + "</g_refresh_rate>");
            sb.AppendLine("  </global>");
            sb.AppendLine("  <resolutions>");
            AppendMode(sb, 800, 600);
            // 高 DPI 笔记本按逻辑分辨率建屏，接收端再整倍放大：
            // 1080x720 = 2160x1440@200%（3:2），1280x720 = 1920x1080@150%，
            // 1536x864 = 1920x1080@125%，1280x800/1440x900 覆盖 16:10。
            AppendMode(sb, 1080, 720);
            AppendMode(sb, 1280, 720);
            AppendMode(sb, 1280, 800);
            AppendMode(sb, 1366, 768);
            AppendMode(sb, 1440, 900);
            AppendMode(sb, 1536, 864);
            AppendMode(sb, 1920, 1080);
            AppendMode(sb, 1920, 1200);
            AppendMode(sb, 2160, 1440);
            AppendMode(sb, 2560, 1440);
            AppendMode(sb, 2560, 1600);
            AppendMode(sb, 3840, 2160);
            sb.AppendLine("  </resolutions>");
            sb.AppendLine("  <options>");
            sb.AppendLine("    <CustomEdid>false</CustomEdid>");
            sb.AppendLine("    <PreventSpoof>false</PreventSpoof>");
            sb.AppendLine("    <EdidCeaOverride>false</EdidCeaOverride>");
            sb.AppendLine("    <HardwareCursor>true</HardwareCursor>");
            sb.AppendLine("    <SDR10bit>false</SDR10bit>");
            sb.AppendLine("    <HDRPlus>false</HDRPlus>");
            sb.AppendLine("    <logging>false</logging>");
            sb.AppendLine("    <debuglogging>false</debuglogging>");
            sb.AppendLine("  </options>");
            sb.AppendLine("</vdd_settings>");
            return sb.ToString();
        }

        static void AppendMode(StringBuilder sb, int w, int h)
        {
            // 与 global 一致用 60Hz：留 30 会为每个分辨率多生成一个模式。
            sb.AppendLine("    <resolution><width>" + w + "</width><height>" + h +
                "</height><refresh_rate>60</refresh_rate></resolution>");
        }
    }
}
