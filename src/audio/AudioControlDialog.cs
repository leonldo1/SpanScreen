using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace NewLanVnc.Audio
{
    /// <summary>
    /// 远程控制窗口附属「远程语音与麦克风」控制面板（非模态，关闭面板不中断语音）：
    /// - 听远端声音（受控端主机 → 笔记本扬声器/耳机）+ 实时音量电平条
    /// - 传本机麦克风（笔记本麦克风 → 受控端主机虚拟麦）+ 一键闭麦 + 实时电平条
    /// - 受控端虚拟麦克风驱动状态卡片（已就绪直示会议内需选的麦克风名；未安装提供 VB-Cable 官网下载指引 + 一键热重检）
    /// - 外放防回声辅助抑制开关与远端/本机音频设备选择
    /// </summary>
    internal sealed class AudioControlDialog : Window
    {
        sealed class ComboEntry
        {
            public string Id;
            public string Label;
            public override string ToString() { return Label ?? ""; }
        }

        readonly AudioClient audio;
        readonly DispatcherTimer meterTimer;
        bool syncingUi;
        bool forceClose;

        CheckBox chkDown;
        CheckBox chkUp;
        CheckBox chkEchoGuard;
        Button btnMute;
        ProgressBar downMeter;
        ProgressBar upMeter;
        ComboBox cmbRemoteCapture;
        ComboBox cmbRemoteInject;
        ComboBox cmbLocalMic;
        Border vmicCard;
        TextBlock vmicTitle;
        TextBlock vmicSub;
        Button btnDownloadVb;
        Button btnRefresh;
        TextBlock statusBanner;

        public AudioControlDialog(Window owner, AudioClient client)
        {
            audio = client;
            Title = "远程音频 · 会议听音与麦克风";
            Owner = owner;
            Width = 520;
            Height = 560;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = Theme.FsBody;
            Background = Theme.Brush("bg");
            Foreground = Theme.Brush("text");
            Theme.ApplyWindowChrome(this);

            BuildUi();
            PopulateLocalMics();
            SyncFromClient();

            if (audio != null)
                audio.StateChanged += OnClientStateChanged;

            meterTimer = new DispatcherTimer();
            meterTimer.Interval = TimeSpan.FromMilliseconds(90);
            meterTimer.Tick += delegate
            {
                if (audio == null || !audio.IsConnected) return;
                downMeter.Value = audio.DownLevel;
                upMeter.Value = audio.UpLevel;
            };
            meterTimer.Start();

            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!forceClose)
                {
                    // 关闭控制面板不挂断正在进行中的语音，隐藏即可随时重新打开
                    e.Cancel = true;
                    Hide();
                }
            };
            Closed += delegate
            {
                meterTimer.Stop();
                if (audio != null) audio.StateChanged -= OnClientStateChanged;
            };
        }

        public void ForceClose()
        {
            forceClose = true;
            try { Close(); } catch (Exception) { }
        }

        void BuildUi()
        {
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            StackPanel root = new StackPanel();
            root.Margin = new Thickness(18, 14, 18, 16);

            // ---- 卡片 1：下行听音 ----
            Border downCard = MakeCard();
            StackPanel dc = new StackPanel();
            Grid dHead = TwoColGrid();
            chkDown = new CheckBox();
            chkDown.Content = "听远端声音（主机会议/系统声音 → 本机扬声器/耳机）";
            chkDown.Foreground = Theme.Brush("text");
            chkDown.FontWeight = FontWeights.SemiBold;
            chkDown.FontSize = Theme.FsBody;
            chkDown.Click += delegate { PushUserChanges(); };
            Grid.SetColumn(chkDown, 0);
            dHead.Children.Add(chkDown);
            dc.Children.Add(dHead);

            downMeter = MakeMeter("accent");
            dc.Children.Add(downMeter);

            dc.Children.Add(UiKit.Text("主机抓音设备（默认抓取主机当前播放设备）：", Theme.FsHint, "muted"));
            cmbRemoteCapture = MakeCombo();
            cmbRemoteCapture.SelectionChanged += delegate { if (!syncingUi) PushUserChanges(); };
            dc.Children.Add(cmbRemoteCapture);
            downCard.Child = dc;
            root.Children.Add(downCard);

            // ---- 卡片 2：上行麦克风 ----
            Border upCard = MakeCard();
            upCard.Margin = new Thickness(0, 10, 0, 0);
            StackPanel uc = new StackPanel();
            Grid uHead = TwoColGrid();
            chkUp = new CheckBox();
            chkUp.Content = "传送本机麦克风（本机说话 → 主机虚拟麦克风）";
            chkUp.Foreground = Theme.Brush("text");
            chkUp.FontWeight = FontWeights.SemiBold;
            chkUp.FontSize = Theme.FsBody;
            chkUp.VerticalAlignment = VerticalAlignment.Center;
            chkUp.Click += delegate { PushUserChanges(); };
            Grid.SetColumn(chkUp, 0);
            uHead.Children.Add(chkUp);

            btnMute = UiKit.Button("闭麦", BtnKind.Normal, BtnSize.Sm);
            btnMute.MinWidth = 68;
            btnMute.Click += delegate
            {
                if (audio != null) audio.SetMicMuted(!audio.MicMuted);
            };
            Grid.SetColumn(btnMute, 1);
            uHead.Children.Add(btnMute);
            uc.Children.Add(uHead);

            upMeter = MakeMeter("green");
            uc.Children.Add(upMeter);

            uc.Children.Add(UiKit.Text("本机麦克风（笔记本）：", Theme.FsHint, "muted"));
            cmbLocalMic = MakeCombo();
            cmbLocalMic.SelectionChanged += delegate { if (!syncingUi) PushUserChanges(); };
            uc.Children.Add(cmbLocalMic);

            TextBlock injLbl = UiKit.Text("主机虚拟麦注入端（通常选 CABLE Input 等虚拟音频线）：", Theme.FsHint, "muted");
            injLbl.Margin = new Thickness(0, 6, 0, 0);
            uc.Children.Add(injLbl);
            cmbRemoteInject = MakeCombo();
            cmbRemoteInject.SelectionChanged += delegate { if (!syncingUi) PushUserChanges(); };
            uc.Children.Add(cmbRemoteInject);

            chkEchoGuard = new CheckBox();
            chkEchoGuard.Content = "外放防回声辅助抑制（未戴耳机外放时建议开启；戴耳机可关闭）";
            chkEchoGuard.IsChecked = audio == null || audio.EchoGuardEnabled;
            chkEchoGuard.Foreground = Theme.Brush("text2");
            chkEchoGuard.FontSize = Theme.FsHint;
            chkEchoGuard.Margin = new Thickness(0, 8, 0, 0);
            chkEchoGuard.Click += delegate
            {
                if (audio != null) audio.EchoGuardEnabled = (chkEchoGuard.IsChecked == true);
            };
            uc.Children.Add(chkEchoGuard);
            upCard.Child = uc;
            root.Children.Add(upCard);

            // ---- 卡片 3：虚拟麦克风状态与安装指引 ----
            vmicCard = MakeCard();
            vmicCard.Margin = new Thickness(0, 10, 0, 0);
            StackPanel vc = new StackPanel();
            vmicTitle = UiKit.Text("正在检测受控端虚拟麦克风驱动…", Theme.FsSub, "text", true);
            vc.Children.Add(vmicTitle);
            vmicSub = UiKit.Text("", Theme.FsHint, "muted", false, true);
            vmicSub.Margin = new Thickness(0, 4, 0, 0);
            vc.Children.Add(vmicSub);

            StackPanel vBtns = new StackPanel();
            vBtns.Orientation = Orientation.Horizontal;
            vBtns.Margin = new Thickness(0, 8, 0, 0);
            btnDownloadVb = UiKit.Button("打开 VB-Cable 下载页…", BtnKind.Normal, BtnSize.Sm);
            btnDownloadVb.Click += delegate
            {
                try { NewLanVnc.ShellLauncher.OpenUrl("https://vb-audio.com/Cable/"); }
                catch (Exception) { }
            };
            btnRefresh = UiKit.Button("重新检测主机设备", BtnKind.Ghost, BtnSize.Sm);
            btnRefresh.Margin = new Thickness(8, 0, 0, 0);
            btnRefresh.Click += delegate
            {
                PopulateLocalMics();
                if (audio != null) audio.RefreshRemoteDevices();
            };
            vBtns.Children.Add(btnDownloadVb);
            vBtns.Children.Add(btnRefresh);
            vc.Children.Add(vBtns);
            vmicCard.Child = vc;
            root.Children.Add(vmicCard);

            // ---- 底部状态提示 + 关闭按钮 ----
            statusBanner = UiKit.Text("", Theme.FsHint, "amberInk", false, true);
            statusBanner.Margin = new Thickness(2, 10, 2, 0);
            statusBanner.Visibility = Visibility.Collapsed;
            root.Children.Add(statusBanner);

            Grid foot = TwoColGrid();
            foot.Margin = new Thickness(0, 12, 0, 0);
            TextBlock tip = UiKit.Text("关闭本面板不会挂断语音，可随时从顶部「语音」按钮重新打开。", Theme.FsHint, "muted");
            tip.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(tip, 0);
            foot.Children.Add(tip);
            Button btnClose = UiKit.Button("收起面板", BtnKind.Primary, BtnSize.Md);
            btnClose.Width = 96;
            btnClose.Click += delegate { Hide(); };
            Grid.SetColumn(btnClose, 1);
            foot.Children.Add(btnClose);
            root.Children.Add(foot);

            sv.Content = root;
            Content = sv;
        }

        void OnClientStateChanged()
        {
            try
            {
                Dispatcher.BeginInvoke((Action)delegate { SyncFromClient(); });
            }
            catch (Exception) { }
        }

        void PopulateLocalMics()
        {
            syncingUi = true;
            try
            {
                string cur = audio != null ? audio.LocalMicId : "";
                cmbLocalMic.Items.Clear();
                cmbLocalMic.Items.Add(new ComboEntry { Id = "", Label = "系统默认通信麦克风（推荐 · 自动启用硬件降噪/AEC）" });
                List<AudioEndpointInfo> mics = WasapiNative.ListActiveEndpoints(WasapiNative.EDataFlow.eCapture);
                int selIdx = 0;
                for (int i = 0; i < mics.Count; i++)
                {
                    ComboEntry ce = new ComboEntry
                    {
                        Id = mics[i].Id,
                        Label = mics[i].Name + (mics[i].IsDefault ? "（默认）" : "")
                    };
                    cmbLocalMic.Items.Add(ce);
                    if (!string.IsNullOrEmpty(cur) && string.Equals(cur, mics[i].Id, StringComparison.OrdinalIgnoreCase))
                        selIdx = i + 1;
                }
                cmbLocalMic.SelectedIndex = selIdx;
            }
            catch (Exception) { }
            finally { syncingUi = false; }
        }

        public void SyncFromClient()
        {
            if (audio == null) return;
            AudioRemoteSnapshot s = audio.GetSnapshot();
            syncingUi = true;
            try
            {
                chkDown.IsChecked = audio.DownlinkEnabled || s.DownlinkActive;
                chkUp.IsChecked = audio.UplinkEnabled || s.UplinkActive;
                chkEchoGuard.IsChecked = audio.EchoGuardEnabled;

                bool upOn = audio.UplinkEnabled || s.UplinkActive;
                btnMute.IsEnabled = upOn;
                btnMute.Content = audio.MicMuted ? "已闭麦（点此开麦）" : "闭麦";

                FillRemoteCombo(cmbRemoteCapture, s.RenderDevices,
                    string.IsNullOrEmpty(s.CaptureRenderId) ? s.RecommendedCaptureRenderId : s.CaptureRenderId,
                    "自动（主机默认播放设备）");
                FillRemoteCombo(cmbRemoteInject, s.RenderDevices,
                    string.IsNullOrEmpty(s.InjectRenderId) ? s.RecommendedInjectRenderId : s.InjectRenderId,
                    s.HasVirtualMic ? "自动（虚拟麦克风线）" : "未检测到虚拟音频线");

                if (s.HasVirtualMic)
                {
                    string micName = !string.IsNullOrEmpty(s.HintMicName) ? s.HintMicName : s.SuggestedMeetingMicName;
                    vmicCard.BorderBrush = Theme.Brush("greenBorder");
                    vmicCard.Background = Theme.Brush("greenSoft");
                    vmicTitle.Text = "主机虚拟麦克风已就绪";
                    vmicTitle.Foreground = Theme.Brush("greenInk");
                    vmicSub.Text = "请在主机腾讯会议 / 飞书会议的「音频设置 → 麦克风」中选择：\r\n  " +
                        (string.IsNullOrEmpty(micName) ? "CABLE Output (VB-Audio Virtual Cable)" : micName);
                    btnDownloadVb.Visibility = Visibility.Collapsed;
                }
                else
                {
                    vmicCard.BorderBrush = Theme.Brush("amberBorder");
                    vmicCard.Background = Theme.Brush("amberSoft");
                    vmicTitle.Text = "主机尚未安装虚拟麦克风驱动（听声音可直接用，说话需先安装驱动）";
                    vmicTitle.Foreground = Theme.Brush("amberInk");
                    vmicSub.Text = "Windows 需要带微软 WHQL 签名的虚拟音频线驱动，才能让腾讯会议/飞书会议选中虚拟麦克风。\r\n" +
                        "建议在受控端主机安装免费且具 WHQL 签名的 VB-Cable（VBCABLE_Setup_x64.exe，右键管理员安装），装完点下方「重新检测主机设备」即可生效。";
                    btnDownloadVb.Visibility = Visibility.Visible;
                }

                string msg = "";
                if (!string.IsNullOrEmpty(audio.LocalError)) msg = audio.LocalError;
                else if (!string.IsNullOrEmpty(s.Error)) msg = s.Error;
                else if (!string.IsNullOrEmpty(s.Warning)) msg = s.Warning;

                if (!string.IsNullOrEmpty(msg))
                {
                    statusBanner.Text = msg;
                    statusBanner.Foreground = Theme.Brush(!string.IsNullOrEmpty(s.Error) || !string.IsNullOrEmpty(audio.LocalError) ? "redInk" : "amberInk");
                    statusBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    statusBanner.Visibility = Visibility.Collapsed;
                }
            }
            finally { syncingUi = false; }
        }

        void PushUserChanges()
        {
            if (audio == null || !audio.IsConnected) return;
            bool down = chkDown.IsChecked == true;
            bool up = chkUp.IsChecked == true;
            string capId = SelectedId(cmbRemoteCapture);
            string injId = SelectedId(cmbRemoteInject);
            string micId = SelectedId(cmbLocalMic);
            audio.ApplySettings(down, up, capId, injId, "", micId);
        }

        static void FillRemoteCombo(ComboBox box, List<AudioEndpointInfo> list, string selectedId, string autoLabel)
        {
            box.Items.Clear();
            box.Items.Add(new ComboEntry { Id = "", Label = autoLabel });
            int sel = 0;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    string tag = list[i].IsVirtualCable ? " [虚拟线]" : (list[i].IsDefault ? " [默认]" : "");
                    box.Items.Add(new ComboEntry { Id = list[i].Id, Label = list[i].Name + tag });
                    if (!string.IsNullOrEmpty(selectedId) &&
                        string.Equals(list[i].Id, selectedId, StringComparison.OrdinalIgnoreCase))
                        sel = i + 1;
                }
            }
            box.SelectedIndex = sel;
        }

        static string SelectedId(ComboBox box)
        {
            ComboEntry ce = box != null ? box.SelectedItem as ComboEntry : null;
            return ce != null ? (ce.Id ?? "") : "";
        }

        static Border MakeCard()
        {
            Border b = new Border();
            b.Background = Theme.Brush("surface");
            b.BorderBrush = Theme.Brush("border");
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(Theme.RCard);
            b.Padding = new Thickness(12, 10, 12, 10);
            return b;
        }

        static Grid TwoColGrid()
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            return g;
        }

        static ProgressBar MakeMeter(string brushToken)
        {
            ProgressBar pb = new ProgressBar();
            pb.Minimum = 0;
            pb.Maximum = 100;
            pb.Height = 6;
            pb.Margin = new Thickness(0, 7, 0, 7);
            pb.Foreground = Theme.Brush(brushToken);
            pb.Background = Theme.Brush("surface3");
            pb.BorderThickness = new Thickness(0);
            return pb;
        }

        static ComboBox MakeCombo()
        {
            ComboBox c = new ComboBox();
            c.Height = 30;
            c.Margin = new Thickness(0, 4, 0, 0);
            c.FontSize = Theme.FsSub;
            return c;
        }
    }
}
