using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NewLanVnc;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 使用说明文档的截图模式（--docshot [输出目录]）：
    /// 只注入假地址/演示密码/假设备，浅色主题离屏渲染工作台；不读真实 hosts/assist 状态，
    /// 不写 viewer.ini，不安装服务。截图完成后恢复主题偏好。
    /// 演示密码每次随机生成，源码里不写任何可用于连接的凭据。
    /// </summary>
    internal static class DocShot
    {
        internal static int Run(string[] args)
        {
            string outDir = args != null && args.Length > 1
                ? args[1]
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", "docshot");
            Directory.CreateDirectory(outDir);
            Theme.Install();
            ThemeKind oldPref = Theme.Preference;
            bool oldSuppress = NewLanVncViewer.ViewerSettings.SuppressWrites;
            NewLanVncViewer.ViewerSettings.SuppressWrites = true;
            bool oldNoThumb = NewLanVncViewer.HostCard.DebugNoThumb;
            NewLanVncViewer.HostCard.DebugNoThumb = true;
            try
            {
                // 默认出浅色图；设 NLV_DOC_DARK=1 可复核深色主题（只影响截图进程）。
                bool darkShot = Environment.GetEnvironmentVariable("NLV_DOC_DARK") == "1";
                Theme.Set(darkShot ? ThemeKind.Dark : ThemeKind.Light);
                CaptureWorkbench(outDir);
                CaptureChat(outDir);
                CaptureSettings(outDir);
                int viewerCode = UiCheck.CaptureViewerDocs(outDir);
                NewLanVnc.Log.Info("docshot done dir=" + outDir + " viewer=" + viewerCode);
                return viewerCode;
            }
            catch (Exception e)
            {
                NewLanVnc.Log.Info("docshot failed: " + e);
                return 1;
            }
            finally
            {
                WorkbenchWindow.DebugConstructionStatus = null;
                WorkbenchWindow.DebugConstructionHosts = null;
                NewLanVncViewer.HostCard.DebugNoThumb = oldNoThumb;
                NewLanVncViewer.ViewerSettings.SuppressWrites = oldSuppress;
                try { Theme.Set(oldPref); } catch (Exception) { }
            }
        }

        /// <summary>8 位演示密码：与产品一致的字符集，运行时随机生成。</summary>
        static string DemoPassword()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
            byte[] raw = new byte[8];
            using (System.Security.Cryptography.RNGCryptoServiceProvider rng =
                new System.Security.Cryptography.RNGCryptoServiceProvider())
                rng.GetBytes(raw);
            StringBuilder sb = new StringBuilder(8);
            foreach (byte b in raw) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
        }

        static AssistService.Status FakeRunningStatus()
        {
            AssistService.Status s = new AssistService.Status();
            s.Installed = true;
            s.Running = true;
            s.EngineRunning = true;
            s.Port = 16000;
            s.Password = DemoPassword();
            s.PrimaryIp = "10.1.2.34";
            s.InfoReadable = true;
            s.Viewers = 0;
            s.ExpireUtc = DateTime.UtcNow.AddDays(6).AddHours(23);
            return s;
        }

        static AssistService.Status FakeStoppedStatus()
        {
            AssistService.Status s = new AssistService.Status();
            s.Installed = true;
            s.Running = false;
            s.Port = 16000;
            s.Password = null;
            s.PrimaryIp = "10.1.2.34";
            s.InfoReadable = true;
            return s;
        }

        static List<NewLanVncViewer.HostEntry> FakeHosts()
        {
            List<NewLanVncViewer.HostEntry> list = new List<NewLanVncViewer.HostEntry>();
            NewLanVncViewer.HostEntry a = new NewLanVncViewer.HostEntry();
            a.Name = "办公室电脑";
            a.Address = "10.1.2.34:16000";
            a.LastConnected = DateTime.UtcNow.Ticks;
            list.Add(a);
            NewLanVncViewer.HostEntry b = new NewLanVncViewer.HostEntry();
            b.Name = "会议室主机";
            b.Address = "10.2.2.7:16000";
            b.LastConnected = DateTime.UtcNow.AddHours(-3).Ticks;
            list.Add(b);
            return list;
        }

        static void CaptureWorkbench(string outDir)
        {
            AssistService.Status running = FakeRunningStatus();
            WorkbenchWindow.DebugConstructionStatus = running;
            WorkbenchWindow.DebugConstructionHosts = FakeHosts();
            WorkbenchWindow w = new WorkbenchWindow();
            try
            {
                w.DebugUseHosts(FakeHosts());
                w.DebugUseStatus(running);
                w.DebugSetConnect("10.2.2.7", DemoPassword());
                LayoutWorkbench(w);
                SaveElement(w.Content as FrameworkElement,
                    Path.Combine(outDir, "workbench-running.png"), 1.5);
                WriteRects(Path.Combine(outDir, "workbench-running-rects.json"), w.DebugRects());
                WriteMeta(Path.Combine(outDir, "workbench-running-meta.json"), 1.5);

                // 窄宽回归：900 / 640 宽各一张（640 用于检查两卡是否换行、按钮是否被裁）。
                LayoutWorkbench(w, 900, 720);
                SaveElement(w.Content as FrameworkElement,
                    Path.Combine(outDir, "workbench-900.png"), 1.5);
                LayoutWorkbench(w, 640, 720);
                SaveElement(w.Content as FrameworkElement,
                    Path.Combine(outDir, "workbench-640.png"), 1.5);
                WriteRects(Path.Combine(outDir, "workbench-640-rects.json"), w.DebugRects());
                LayoutWorkbench(w);

                // 停止状态：密码显示“—”，用于“启动前”的说明。
                w.DebugUseStatus(FakeStoppedStatus());
                w.UpdateLayout();
                SaveElement(w.Content as FrameworkElement,
                    Path.Combine(outDir, "workbench-stopped.png"), 1.5);
                WriteRects(Path.Combine(outDir, "workbench-stopped-rects.json"), w.DebugRects());
                WriteMeta(Path.Combine(outDir, "workbench-stopped-meta.json"), 1.5);

                // 空状态：首次使用还没有任何设备。
                w.DebugUseStatus(running);
                w.DebugUseHosts(new List<NewLanVncViewer.HostEntry>());
                LayoutWorkbench(w);
                SaveElement(w.Content as FrameworkElement,
                    Path.Combine(outDir, "workbench-empty.png"), 1.5);
            }
            finally
            {
                try { w.Close(); } catch (Exception) { }
            }
        }

        /// <summary>设置窗（含三处下拉框）：用于复核深色主题下的 ComboBox。</summary>
        static void CaptureSettings(string outDir)
        {
            SettingsWindow w = new SettingsWindow(null);
            try
            {
                FrameworkElement root = w.Content as FrameworkElement;
                if (root == null) return;
                root.Measure(new Size(760, 560));
                root.Arrange(new Rect(0, 0, 760, 560));
                root.UpdateLayout();
                SaveElement(root, Path.Combine(outDir, "settings.png"), 1.5);
            }
            finally
            {
                try { w.Close(); } catch (Exception) { }
            }
        }

        static void LayoutWorkbench(Window w)
        {
            LayoutWorkbench(w, 1040, 720);
        }

        static void LayoutWorkbench(Window w, double width, double height)
        {
            w.Width = width;
            w.Height = height;
            // Window 本身没有窗口句柄时不会套用模板，直接测 Window 得到的是 0；
            // 对 Content 这棵树单独 Measure/Arrange 才能拿到真实布局。
            FrameworkElement root = w.Content as FrameworkElement;
            if (root == null) return;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
        }

        /// <summary>受控端聊天窗：离线构造 + 注入假消息/假文件卡片，不连网。</summary>
        static void CaptureChat(string outDir)
        {
            string dir = Path.Combine(Path.GetTempPath(), "nlv_docshot_chat");
            Directory.CreateDirectory(dir);
            NewLanVnc.ChatHub hub = new NewLanVnc.ChatHub(dir);
            NewLanVnc.ChatSession sess = new NewLanVnc.ChatSession(hub, new MemoryStream());
            NewLanVnc.ChatWindow w = new NewLanVnc.ChatWindow(hub, sess, "同事的电脑", dir);
            try
            {
                w.Width = 780;
                w.Height = 620;
                FrameworkElement root = w.Content as FrameworkElement;
                if (root == null) return;
                LayoutChat(root);
                Invoke(w, "OnPeerText", "你好，我这边网络连不上了，麻烦帮我看一下。");
                Invoke(w, "AddBubble", true, "我", "好的，我看到你的桌面了，稍等。");
                Invoke(w, "OnReceiveBegin", 1, "季度报表.xlsx", 24576L);
                Invoke(w, "OnReceiveProgress", 1, "季度报表.xlsx", 100);
                Invoke(w, "OnReceiveDone", 1, "季度报表.xlsx", "D:\\演示\\季度报表.xlsx");
                LayoutChat(root);
                SaveElement(root, Path.Combine(outDir, "chat.png"), 1.5);
            }
            finally
            {
                try { w.Close(); } catch (Exception) { }
            }
        }

        static void LayoutChat(FrameworkElement root)
        {
            root.Measure(new Size(780, 620));
            root.Arrange(new Rect(0, 0, 780, 620));
            root.UpdateLayout();
        }

        static void Invoke(object target, string method, params object[] args)
        {
            try
            {
                MethodInfo mi = target.GetType().GetMethod(method,
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi != null) mi.Invoke(target, args);
            }
            catch (Exception) { }
        }

        static void SaveElement(FrameworkElement root, string path, double scale)
        {
            if (root == null) return;
            int w = (int)Math.Ceiling(root.ActualWidth * scale);
            int h = (int)Math.Ceiling(root.ActualHeight * scale);
            if (w <= 0 || h <= 0) return;
            RenderTargetBitmap rtb = new RenderTargetBitmap(
                w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            rtb.Render(root);
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (FileStream fs = File.Create(path))
                enc.Save(fs);
        }

        static void WriteRects(string path, Dictionary<string, double[]> rects)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\n");
            bool first = true;
            foreach (KeyValuePair<string, double[]> kv in rects)
            {
                if (!first) sb.Append(",\n");
                first = false;
                sb.Append("  \"").Append(kv.Key).Append("\": [");
                for (int i = 0; i < 4; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(kv.Value[i].ToString("0.##",
                        System.Globalization.CultureInfo.InvariantCulture));
                }
                sb.Append("]");
            }
            sb.Append("\n}\n");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        static void WriteMeta(string path, double scale)
        {
            File.WriteAllText(path,
                "{\"scale\": " + scale.ToString("0.##",
                    System.Globalization.CultureInfo.InvariantCulture) + "}\n",
                new UTF8Encoding(false));
        }
    }
}
