using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace NewLanVnc
{
    /// <summary>主题偏好：跟随系统 / 固定浅色 / 固定深色。</summary>
    internal enum ThemeKind { System = 0, Light = 1, Dark = 2 }

    /// <summary>
    /// 全软件统一主题（工作台、远程控制窗、设置窗、弹窗、聊天窗共用一套令牌）。
    ///
    /// 设计原则：
    /// 1) 不依赖 Application.Resources——被控端的会话助手进程里没有 System.Windows.Application，
    ///    聊天窗也要能取到颜色，所以用"当前主题下的静态画刷 + Changed 事件"。
    /// 2) 窗口监听 <see cref="Changed"/> 后重建内容即可换肤（界面都是代码搭的，重建成本低）。
    /// 3) 颜色/字号/间距/圆角的数值与设计稿 tokens.css 一一对应。
    /// </summary>
    internal static class Theme
    {
        // ------------------------------------------------------------------
        // 旧成员（保留：被控端旧面板/旧聊天窗还在用；它们只认浅色）
        // ------------------------------------------------------------------
        public static readonly Brush Background = Frozen(245, 246, 248);
        public static readonly Brush Card = Brushes.White;
        public static readonly Brush Border = Frozen(228, 230, 235);
        public static readonly Brush BorderStrong = Frozen(210, 214, 220);
        public static readonly Brush Text = Frozen(32, 34, 38);
        public static readonly Brush Muted = Brushes.Gray;
        public static readonly Brush Accent = Frozen(64, 120, 220);
        public static readonly Brush AccentSoft = Frozen(246, 249, 255);
        public static readonly Brush Green = Frozen(46, 160, 67);
        public static readonly Brush GreenSoft = Frozen(234, 245, 236);
        public static readonly Brush Amber = Frozen(230, 170, 40);
        public static readonly Brush AmberSoft = Frozen(255, 244, 229);
        public static readonly Brush Red = Frozen(200, 60, 60);
        public static readonly Brush RedSoft = Frozen(253, 236, 236);
        public static readonly Brush GrayDot = Frozen(190, 194, 200);
        public static readonly Brush SoftGray = Frozen(242, 243, 245);
        public static readonly FontFamily Font = new FontFamily("Microsoft YaHei UI");
        public static readonly FontFamily Mono = new FontFamily("Consolas, Cascadia Mono, Courier New");

        // ------------------------------------------------------------------
        // 字号 / 圆角 / 间距（不随主题变）
        // ------------------------------------------------------------------
        public const double FsHint = 12;
        public const double FsSub = 12;
        public const double FsBody = 13;
        public const double FsStrong = 14;
        public const double FsTitle = 18;
        public const double FsState = 22;
        public const double RCtl = 6;
        public const double RBtn = 8;
        public const double RCard = 10;
        // WPF 的 CornerRadius 不会像 CSS 那样自动钳位：999 会把长方形拉成尖头椭圆，
        // 所以药丸圆角用实际半高（胶囊高度 26–28px）。
        public const double RPill = 13;
        public const double HS = 26;   // 小按钮
        public const double HMd = 32;  // 常规按钮 / 输入框
        public const double HLg = 38;
        public const double HXl = 48;

        // ------------------------------------------------------------------
        // 主题状态
        // ------------------------------------------------------------------
        static readonly Dictionary<string, uint> LightTokens = new Dictionary<string, uint>
        {
            { "bg", 0xFFF4F5F7 }, { "surface", 0xFFFFFFFF }, { "surface2", 0xFFF8F9FB }, { "surface3", 0xFFF1F3F6 },
            { "border", 0xFFE4E6EB }, { "borderStrong", 0xFFD2D6DC }, { "divider", 0xFFEEF0F3 },
            { "text", 0xFF1D2025 }, { "text2", 0xFF3F4652 }, { "muted", 0xFF6B7280 }, { "faint", 0xFF9CA3AF },
            { "textDim", 0xFF6B7280 },
            { "onAccent", 0xFFFFFFFF },
            { "accent", 0xFF3B76E0 }, { "accentHover", 0xFF2F65CC }, { "accentSoft", 0xFFF1F5FF }, { "accentBorder", 0xFFC9DAFA },
            { "accentBtn", 0xFF2F65CC }, { "accentBtnHover", 0xFF2857B5 }, { "accentInk", 0xFF2F65CC },
            { "green", 0xFF2EA043 }, { "greenInk", 0xFF1F7A35 }, { "greenSoft", 0xFFEAF5EC }, { "greenBorder", 0xFFCBE7D2 },
            { "amber", 0xFFE6AA28 }, { "amberInk", 0xFF8A5A00 }, { "amberSoft", 0xFFFFF4E5 }, { "amberBorder", 0xFFF0C36D },
            { "red", 0xFFC83C3C }, { "redInk", 0xFF9F2323 }, { "redSoft", 0xFFFDECEC }, { "redBorder", 0xFFF3C7C7 },
            // 远程控制窗的悬浮件（浅色下是白玻璃）
            { "glass", 0xE0FFFFFF }, { "glass2", 0xFFFFFFFF }, { "glassBorder", 0x1F101828 },
            { "hover", 0x0F101828 }, { "sep", 0x1F101828 }, { "seg", 0x0D101828 }, { "segOn", 0xFFFFFFFF },
            { "track", 0x1A101828 }, { "glassAccentSoft", 0x1F3B76E0 }, { "glassAccentText", 0xFF2F65CC },
            { "btn", 0xFFF4F5F7 }, { "btnBorder", 0xFFD2D6DC },
            { "card", 0xFFFFFFFF }, { "cardText", 0xFF1D2025 }, { "cardSub", 0xFF6B7280 }, { "cardLine", 0xFFEEF0F3 },
            { "amberBg", 0xFFFFF4E5 }, { "amberBannerBorder", 0xFFF0C36D }, { "amberBannerText", 0xFF8A5A00 },
            { "accentBg", 0xFFF1F5FF }, { "accentBannerBorder", 0xFFC9DAFA }, { "accentBannerText", 0xFF2F65CC },
            { "pickMask", 0x4D101828 },
            { "ownBubble", 0xFFDAECFF }, { "ownBubbleBorder", 0xFFC7DFF7 },
            { "ownCard", 0xFFF7FBFF }, { "dropOverlay", 0xDCF2F6FF },
            { "chipOff", 0xFFF3F4F6 }, { "chipOffBorder", 0xFFE5E7EB },
            { "ovBg", 0xD91A1D22 }, { "ovBorder", 0x33FFFFFF },
            { "ovBgIdle", 0x8C1A1D22 },
            { "ovText", 0xFFE7E9ED }, { "ovDim", 0xFF9AA1AB },
            { "ovAccent", 0xFFA9C8FB }, { "ovGreen", 0xFF56D364 }, { "ovAmber", 0xFFE9B949 }
        };

        static readonly Dictionary<string, uint> DarkTokens = new Dictionary<string, uint>
        {
            { "bg", 0xFF15171B }, { "surface", 0xFF1D2026 }, { "surface2", 0xFF23272E }, { "surface3", 0xFF2A2F37 },
            { "border", 0xFF2F343C }, { "borderStrong", 0xFF3C424C }, { "divider", 0xFF262A31 },
            { "text", 0xFFE7E9ED }, { "text2", 0xFFC3C8D0 }, { "muted", 0xFF8D949E }, { "faint", 0xFF6A717B },
            { "textDim", 0xFF8D949E },
            { "onAccent", 0xFF0B1220 },
            { "accent", 0xFF5B93F0 }, { "accentHover", 0xFF6FA1F5 }, { "accentSoft", 0x245B93F0 }, { "accentBorder", 0x5C5B93F0 },
            { "accentBtn", 0xFF5B93F0 }, { "accentBtnHover", 0xFF6FA1F5 }, { "accentInk", 0xFFA9C8FB },
            { "green", 0xFF3FB950 }, { "greenInk", 0xFF56D364 }, { "greenSoft", 0x243FB950 }, { "greenBorder", 0x573FB950 },
            { "amber", 0xFFE6AA28 }, { "amberInk", 0xFFE9B949 }, { "amberSoft", 0x24E6AA28 }, { "amberBorder", 0x57E6AA28 },
            { "red", 0xFFE5534B }, { "redInk", 0xFFFF7B72 }, { "redSoft", 0x24E5534B }, { "redBorder", 0x57E5534B },
            { "glass", 0xED16191E }, { "glass2", 0xFA1A1D23 }, { "glassBorder", 0x1AFFFFFF },
            { "hover", 0x17FFFFFF }, { "sep", 0x21FFFFFF }, { "seg", 0x0FFFFFFF }, { "segOn", 0x2BFFFFFF },
            { "track", 0x1FFFFFFF }, { "glassAccentSoft", 0x335B93F0 }, { "glassAccentText", 0xFFA9C8FB },
            { "btn", 0x0FFFFFFF }, { "btnBorder", 0x29FFFFFF },
            { "card", 0xFF1B1E24 }, { "cardText", 0xFFE7E9ED }, { "cardSub", 0xFF9AA1AB }, { "cardLine", 0x14FFFFFF },
            { "amberBg", 0xF03C2C0A }, { "amberBannerBorder", 0x80E6AA28 }, { "amberBannerText", 0xFFF1C766 },
            { "accentBg", 0xF210203E }, { "accentBannerBorder", 0x8C5B93F0 }, { "accentBannerText", 0xFFA9C8FB },
            { "pickMask", 0x61000000 },
            { "ownBubble", 0x2E5B93F0 }, { "ownBubbleBorder", 0x5C5B93F0 },
            { "ownCard", 0x1F5B93F0 }, { "dropOverlay", 0xDD0E1A2C },
            { "chipOff", 0xFF2A2F37 }, { "chipOffBorder", 0xFF3C424C },
            { "ovBg", 0xD91A1D22 }, { "ovBorder", 0x33FFFFFF },
            { "ovBgIdle", 0x8C1A1D22 },
            { "ovText", 0xFFE7E9ED }, { "ovDim", 0xFF9AA1AB },
            { "ovAccent", 0xFFA9C8FB }, { "ovGreen", 0xFF56D364 }, { "ovAmber", 0xFFE9B949 }
        };

        static readonly Dictionary<string, SolidColorBrush> cache = new Dictionary<string, SolidColorBrush>();

        /// <summary>
        /// 浅色/深色令牌的 ARGB → 令牌名。用于"运行中切主题"时把已有控件按颜色反查重上色
        ///（聊天窗、旧对话框都是代码里一次性上色的，没有绑定）。
        /// UI-09: 同时建立深色反查表，支持深色 → 浅色双向切换。
        /// </summary>
        static readonly Dictionary<uint, string> lightLookup = BuildLookup(LightTokens);
        static readonly Dictionary<uint, string> darkLookup = BuildLookup(DarkTokens);

        static Dictionary<uint, string> BuildLookup(Dictionary<string, uint> source)
        {
            Dictionary<uint, string> map = new Dictionary<uint, string>();
            foreach (KeyValuePair<string, uint> kv in source)
            {
                // 同一 ARGB 可能对应多个令牌（如 surface2/surface3），保留第一个即可。
                if (!map.ContainsKey(kv.Value)) map[kv.Value] = kv.Key;
            }
            return map;
        }

        /// <summary>把当前界面上的画刷 ARGB 反查成令牌名（支持浅/深双向切换）；找不到返回 null。</summary>
        internal static string TokenForArgb(uint argb)
        {
            string token;
            // 切到深色后界面上旧控件仍是浅色 ARGB（优先查 lightLookup）；
            // 切到浅色后界面上旧控件仍是深色 ARGB（优先查 darkLookup）。
            Dictionary<uint, string> primary = IsDark ? lightLookup : darkLookup;
            Dictionary<uint, string> secondary = IsDark ? darkLookup : lightLookup;
            if (primary.TryGetValue(argb, out token)) return token;
            return secondary.TryGetValue(argb, out token) ? token : null;
        }

        /// <summary>兼容旧签名：转发至双向反查。</summary>
        internal static string TokenForLightArgb(uint argb)
        {
            return TokenForArgb(argb);
        }

        static bool installed;

        /// <summary>当前是否深色。</summary>
        public static bool IsDark { get; private set; }

        /// <summary>主题变化（跟随系统或用户在设置里切换）后触发；窗口应重建内容。</summary>
        public static event Action Changed;

        /// <summary>取当前主题下的画刷（冻结、缓存）。</summary>
        public static Brush Brush(string token)
        {
            SolidColorBrush b;
            lock (cache)
            {
                if (cache.TryGetValue(token, out b)) return b;
            }
            uint argb;
            Dictionary<string, uint> table = IsDark ? DarkTokens : LightTokens;
            if (!table.TryGetValue(token, out argb))
            {
                // 未知令牌：退回次要文字色，避免界面出现"看不见"的元素。
                argb = table["text2"];
            }
            SolidColorBrush nb = new SolidColorBrush(ArgbToColor(argb));
            nb.Freeze();
            lock (cache) cache[token] = nb;
            return nb;
        }

        public static Color ColorOf(string token)
        {
            uint argb;
            Dictionary<string, uint> table = IsDark ? DarkTokens : LightTokens;
            if (!table.TryGetValue(token, out argb)) argb = table["text2"];
            return ArgbToColor(argb);
        }

        static Color ArgbToColor(uint argb)
        {
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        // ------------------------------------------------------------------
        // 偏好与跟随系统
        // ------------------------------------------------------------------
        const string PrefKey = @"Software\NewLanVNC\UiTheme";

        public static ThemeKind Preference
        {
            get
            {
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PrefKey))
                    {
                        object v = k == null ? null : k.GetValue("Kind");
                        if (v is int)
                        {
                            int i = (int)v;
                            if (i == 1) return ThemeKind.Light;
                            if (i == 2) return ThemeKind.Dark;
                        }
                    }
                }
                catch (Exception) { }
                return ThemeKind.System;
            }
            set
            {
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PrefKey))
                        k.SetValue("Kind", (int)value, Microsoft.Win32.RegistryValueKind.DWord);
                }
                catch (Exception) { }
            }
        }

        static bool SystemPrefersDark()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    if (v is int) return (int)v == 0;
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>进程启动时调用一次：读偏好 + 订阅系统主题变化。</summary>
        public static void Install()
        {
            if (installed) return;
            installed = true;
            try
            {
                Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            }
            catch (Exception) { }
            Apply(false);
        }

        static void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (e.Category == Microsoft.Win32.UserPreferenceCategory.General) Apply(true);
        }

        /// <summary>设置里切换主题。</summary>
        public static void Set(ThemeKind kind)
        {
            Preference = kind;
            Apply(true);
        }

        /// <summary>
        /// UI-15: 仅在当前进程内存里切换主题（不写 HKCU 注册表），供 --uicheck/--wbcheck/--docshot 等自检使用，
        /// 避免测试进程修改或污染宿主机用户的真实主题偏好。
        /// </summary>
        internal static void SetInMemory(ThemeKind kind)
        {
            bool dark = kind == ThemeKind.Dark || (kind == ThemeKind.System && SystemPrefersDark());
            IsDark = dark;
            lock (cache) cache.Clear();
            Action h = Changed;
            if (h != null) h();
        }

        /// <summary>按注册表偏好重新应用内存主题（不写注册表）。</summary>
        internal static void RestoreFromPreference()
        {
            Apply(true);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>让原生标题栏跟随深色主题（Win10 1809 用 19，20H1+ 用 20）。</summary>
        public static void ApplyWindowChrome(Window w)
        {
            if (w == null) return;
            try
            {
                ApplyAppIcon(w);
                ApplyNativeStyles(w);
                IntPtr h = new WindowInteropHelper(w).Handle;
                if (h == IntPtr.Zero)
                {
                    w.SourceInitialized += delegate { ApplyWindowChrome(w); };
                    return;
                }
                int value = IsDark ? 1 : 0;
                if (DwmSetWindowAttribute(h, 20, ref value, sizeof(int)) != 0)
                    DwmSetWindowAttribute(h, 19, ref value, sizeof(int));
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------
        // 原生控件（ToolTip / ContextMenu / MenuItem / ScrollBar）跟随主题
        // ------------------------------------------------------------------
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> nativeStyled =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Window, object>();

        /// <summary>
        /// 给窗口挂一套原生控件样式。测试进程没有 Application，不能写全局资源，
        /// 所以按窗口 Resources 生效（ToolTip/ContextMenu 会沿 PlacementTarget 查到）。
        /// </summary>
        public static void ApplyNativeStyles(Window w)
        {
            if (w == null) return;
            try
            {
                w.Resources[typeof(ToolTip)] = BuildToolTipStyle();
                w.Resources[typeof(ContextMenu)] = BuildContextMenuStyle();
                w.Resources[typeof(MenuItem)] = BuildMenuItemStyle();
                w.Resources[typeof(ScrollBar)] = BuildScrollBarStyle();
                w.Resources[typeof(CheckBox)] = BuildCheckBoxStyle();
                w.Resources[typeof(ComboBox)] = BuildComboBoxStyle();
                w.Resources[typeof(ComboBoxItem)] = BuildComboBoxItemStyle();
                // 原生菜单模板里仍会读这几组系统色，一并改掉，避免深色下白底黑字。
                w.Resources[SystemColors.HighlightBrushKey] = Brush("accentSoft");
                w.Resources[SystemColors.HighlightTextBrushKey] = Brush("text");
                w.Resources[SystemColors.MenuBrushKey] = Brush("surface2");
                w.Resources[SystemColors.MenuTextBrushKey] = Brush("text");
                w.Resources[SystemColors.MenuHighlightBrushKey] = Brush("accentSoft");
                w.Resources[SystemColors.ControlBrushKey] = Brush("surface");
                w.Resources[SystemColors.ControlTextBrushKey] = Brush("text");
                w.Resources[SystemColors.WindowBrushKey] = Brush("surface");
                w.Resources[SystemColors.WindowTextBrushKey] = Brush("text");
            }
            catch (Exception) { }
            object mark;
            if (nativeStyled.TryGetValue(w, out mark)) return;
            nativeStyled.Add(w, new object());
            Action refresh = delegate { ApplyNativeStyles(w); };
            Changed += refresh;
            w.Closed += delegate { Changed -= refresh; };
        }

        static Style BuildToolTipStyle()
        {
            Style s = new Style(typeof(ToolTip));
            s.Setters.Add(new Setter(Control.BackgroundProperty, Brush("surface2")));
            s.Setters.Add(new Setter(Control.ForegroundProperty, Brush("text")));
            s.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("borderStrong")));
            s.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            s.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
            s.Setters.Add(new Setter(Control.FontFamilyProperty, Font));
            s.Setters.Add(new Setter(Control.FontSizeProperty, FsHint));
            s.Setters.Add(new Setter(ToolTip.HasDropShadowProperty, true));
            return s;
        }

        static Style BuildContextMenuStyle()
        {
            Style s = new Style(typeof(ContextMenu));
            s.Setters.Add(new Setter(Control.BackgroundProperty, Brush("surface2")));
            s.Setters.Add(new Setter(Control.ForegroundProperty, Brush("text")));
            s.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("borderStrong")));
            s.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            s.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
            s.Setters.Add(new Setter(Control.FontFamilyProperty, Font));
            s.Setters.Add(new Setter(Control.FontSizeProperty, FsBody));
            s.Setters.Add(new Setter(ContextMenu.HasDropShadowProperty, true));
            return s;
        }

        static Style BuildMenuItemStyle()
        {
            Style s = new Style(typeof(MenuItem));
            s.Setters.Add(new Setter(Control.ForegroundProperty, Brush("text")));
            s.Setters.Add(new Setter(Control.BackgroundProperty, Brush("surface2")));
            s.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 5, 9, 5)));
            s.Setters.Add(new Setter(Control.FontFamilyProperty, Font));
            s.Setters.Add(new Setter(Control.FontSizeProperty, FsBody));
            return s;
        }

        static Style BuildScrollBarStyle()
        {
            string thumbIdle = IsDark ? "#52FFFFFF" : "#4D101828";
            string thumbHover = TokenHex("textDim");
            string thumbDrag = IsDark ? "#B8FFFFFF" : "#8C101828";
            return BuildScrollBarStyleCore(10.0, "Transparent", null, thumbIdle, thumbHover, thumbDrag, 3);
        }

        /// <summary>
        /// 远程画面黑底画布专用的高对比滚动条样式（独立于系统浅/深色主题）：
        /// 轨道和滑块在纯黑背景下默认即清晰可见，悬停/拖动时进一步提亮。
        /// </summary>
        public static Style BuildDarkCanvasScrollBarStyle()
        {
            return BuildScrollBarStyleCore(12.0, "#FF1A1E26", "#30FFFFFF",
                "#FF747E91", "#FFA3AEC2", "#FFD1D9E6", 4);
        }

        static Style BuildScrollBarStyleCore(double size, string railBg, string railBorder,
            string thumbIdle, string thumbHover, string thumbDrag, int radius)
        {
            Style s = new Style(typeof(ScrollBar));
            s.Setters.Add(new Setter(FrameworkElement.WidthProperty, size));
            s.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            s.Setters.Add(new Setter(Control.TemplateProperty,
                BuildScrollTemplate(true, railBg, railBorder, thumbIdle, thumbHover, thumbDrag, radius)));
            Trigger horizontal = new Trigger();
            horizontal.Property = ScrollBar.OrientationProperty;
            horizontal.Value = Orientation.Horizontal;
            horizontal.Setters.Add(new Setter(FrameworkElement.WidthProperty, double.NaN));
            horizontal.Setters.Add(new Setter(FrameworkElement.HeightProperty, size));
            horizontal.Setters.Add(new Setter(Control.TemplateProperty,
                BuildScrollTemplate(false, railBg, railBorder, thumbIdle, thumbHover, thumbDrag, radius)));
            s.Triggers.Add(horizontal);
            return s;
        }

        static ControlTemplate BuildScrollTemplate(bool vertical, string railBg, string railBorder,
            string thumbIdle, string thumbHover, string thumbDrag, int radius)
        {
            // Track 的三个子件是 CLR 属性，FrameworkElementFactory 只能设依赖属性，
            // 所以这里直接用 XAML 解析（Track/Thumb/RepeatButton 的组合最稳）。
            string borderAttrs = string.IsNullOrEmpty(railBorder)
                ? ""
                : (" BorderBrush='" + railBorder + "' BorderThickness='" + (vertical ? "1,0,0,0" : "0,1,0,0") + "'");
            string xaml = @"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                 TargetType='{x:Type ScrollBar}'>
  <Border Background='__RAILBG__'__RAILBORDER__>
    <Track x:Name='PART_Track' IsDirectionReversed='__REV__'>
      <Track.DecreaseRepeatButton>
        <RepeatButton Command='__DEC__' Opacity='0' Focusable='False' IsTabStop='False'/>
      </Track.DecreaseRepeatButton>
      <Track.Thumb>
        <Thumb>
          <Thumb.Template>
            <ControlTemplate TargetType='{x:Type Thumb}'>
              <Border x:Name='thumb' Background='__IDLE__' CornerRadius='__RAD__' Margin='__MARGIN__'/>
              <ControlTemplate.Triggers>
                <Trigger Property='IsMouseOver' Value='True'>
                  <Setter TargetName='thumb' Property='Background' Value='__HOVER__'/>
                </Trigger>
                <Trigger Property='IsDragging' Value='True'>
                  <Setter TargetName='thumb' Property='Background' Value='__DRAG__'/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Thumb.Template>
        </Thumb>
      </Track.Thumb>
      <Track.IncreaseRepeatButton>
        <RepeatButton Command='__INC__' Opacity='0' Focusable='False' IsTabStop='False'/>
      </Track.IncreaseRepeatButton>
    </Track>
  </Border>
</ControlTemplate>";
            xaml = xaml.Replace("__REV__", vertical ? "True" : "False")
                .Replace("__DEC__", vertical ? "{x:Static ScrollBar.PageUpCommand}" : "{x:Static ScrollBar.PageLeftCommand}")
                .Replace("__INC__", vertical ? "{x:Static ScrollBar.PageDownCommand}" : "{x:Static ScrollBar.PageRightCommand}")
                .Replace("__MARGIN__", vertical ? "2,1" : "1,2")
                .Replace("__RAILBG__", railBg)
                .Replace("__RAILBORDER__", borderAttrs)
                .Replace("__IDLE__", thumbIdle)
                .Replace("__HOVER__", thumbHover)
                .Replace("__DRAG__", thumbDrag)
                .Replace("__RAD__", radius.ToString());
            return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
        }

        static Style BuildCheckBoxStyle()
        {
            string xaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='{x:Type CheckBox}'>
  <Setter Property='Foreground' Value='__TEXT2__'/>
  <Setter Property='FontFamily' Value='Microsoft YaHei UI'/>
  <Setter Property='FontSize' Value='12'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='{x:Type CheckBox}'>
        <StackPanel Orientation='Horizontal' Background='Transparent'>
          <Border x:Name='box' Width='16' Height='16' CornerRadius='4' BorderThickness='1'
                  BorderBrush='__BORDERSTRONG__' Background='__SURFACE__' VerticalAlignment='Center'>
            <Path x:Name='check' Data='M3.5,8.5 L6.5,11.5 L12.5,4.5'
                  Stroke='__ONACCENT__' StrokeThickness='1.8'
                  StrokeStartLineCap='Round' StrokeEndLineCap='Round' Visibility='Collapsed'/>
          </Border>
          <ContentPresenter Margin='8,0,0,0' VerticalAlignment='Center' RecognizesAccessKey='True'/>
        </StackPanel>
        <ControlTemplate.Triggers>
          <Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='box' Property='Background' Value='__ACCENTBTN__'/>
            <Setter TargetName='box' Property='BorderBrush' Value='__ACCENTBTN__'/>
            <Setter TargetName='check' Property='Visibility' Value='Visible'/>
          </Trigger>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='box' Property='BorderBrush' Value='__ACCENT__'/>
          </Trigger>
          <Trigger Property='IsEnabled' Value='False'>
            <Setter Property='Opacity' Value='0.5'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
            return (Style)System.Windows.Markup.XamlReader.Parse(PaintTokens(xaml));
        }

        static Style BuildComboBoxStyle()
        {
            string xaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='{x:Type ComboBox}'>
  <Setter Property='Background' Value='__SURFACE__'/>
  <Setter Property='Foreground' Value='__TEXT__'/>
  <Setter Property='BorderBrush' Value='__BORDERSTRONG__'/>
  <Setter Property='BorderThickness' Value='1'/>
  <Setter Property='FontFamily' Value='Microsoft YaHei UI'/>
  <Setter Property='FontSize' Value='12'/>
  <Setter Property='Height' Value='32'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='{x:Type ComboBox}'>
        <Grid>
          <Border x:Name='bd' Background='{TemplateBinding Background}'
                  BorderBrush='{TemplateBinding BorderBrush}'
                  BorderThickness='{TemplateBinding BorderThickness}'
                  CornerRadius='6'/>
          <ContentPresenter Margin='10,0,30,0' VerticalAlignment='Center'
                            IsHitTestVisible='False'
                            Content='{TemplateBinding SelectionBoxItem}'
                            ContentTemplate='{TemplateBinding SelectionBoxItemTemplate}'
                            ContentStringFormat='{TemplateBinding SelectionBoxItemStringFormat}'/>
          <ToggleButton x:Name='toggle' Focusable='False' ClickMode='Press'
                        HorizontalAlignment='Stretch' VerticalAlignment='Stretch'
                        IsChecked='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}'>
            <ToggleButton.Template>
              <ControlTemplate TargetType='{x:Type ToggleButton}'>
                <Border Background='Transparent'>
                  <Path Data='M0,0 L5,5 L10,0' Stroke='__TEXTDIM__' StrokeThickness='1.4'
                        HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,10,0'/>
                </Border>
              </ControlTemplate>
            </ToggleButton.Template>
          </ToggleButton>
          <Popup x:Name='PART_Popup' Placement='Bottom' AllowsTransparency='True'
                 Focusable='False' PopupAnimation='Fade'
                 IsOpen='{TemplateBinding IsDropDownOpen}'>
            <Border Background='__SURFACE2__' BorderBrush='__BORDERSTRONG__'
                    BorderThickness='1' CornerRadius='8' Padding='4'
                    MinWidth='{TemplateBinding ActualWidth}' Margin='0,2,0,0'>
              <ScrollViewer MaxHeight='240' VerticalScrollBarVisibility='Auto'>
                <ItemsPresenter KeyboardNavigation.DirectionalNavigation='Contained'/>
              </ScrollViewer>
            </Border>
          </Popup>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='bd' Property='BorderBrush' Value='__ACCENT__'/>
          </Trigger>
          <Trigger Property='IsDropDownOpen' Value='True'>
            <Setter TargetName='bd' Property='BorderBrush' Value='__ACCENT__'/>
          </Trigger>
          <Trigger Property='IsEnabled' Value='False'>
            <Setter Property='Opacity' Value='0.55'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
            return (Style)System.Windows.Markup.XamlReader.Parse(PaintTokens(xaml));
        }

        static Style BuildComboBoxItemStyle()
        {
            string xaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='{x:Type ComboBoxItem}'>
  <Setter Property='Foreground' Value='__TEXT__'/>
  <Setter Property='FontFamily' Value='Microsoft YaHei UI'/>
  <Setter Property='FontSize' Value='12'/>
  <Setter Property='Padding' Value='9,6'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='{x:Type ComboBoxItem}'>
        <Border x:Name='bd' Background='Transparent' CornerRadius='5'
                Padding='{TemplateBinding Padding}'>
          <ContentPresenter/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'>
            <Setter TargetName='bd' Property='Background' Value='__HOVER__'/>
          </Trigger>
          <Trigger Property='IsSelected' Value='True'>
            <Setter TargetName='bd' Property='Background' Value='__ACCENTSOFT__'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
            return (Style)System.Windows.Markup.XamlReader.Parse(PaintTokens(xaml));
        }

        static string PaintTokens(string xaml)
        {
            return xaml.Replace("__TEXT2__", TokenHex("text2"))
                .Replace("__TEXTDIM__", TokenHex("textDim"))
                .Replace("__TEXT__", TokenHex("text"))
                .Replace("__BORDERSTRONG__", TokenHex("borderStrong"))
                .Replace("__SURFACE2__", TokenHex("surface2"))
                .Replace("__SURFACE__", TokenHex("surface"))
                .Replace("__ACCENTBTN__", TokenHex("accentBtn"))
                .Replace("__ACCENTSOFT__", TokenHex("accentSoft"))
                .Replace("__ACCENT__", TokenHex("accent"))
                .Replace("__ONACCENT__", TokenHex("onAccent"))
                .Replace("__HOVER__", TokenHex("hover"));
        }

        static string TokenHex(string token)
        {
            Dictionary<string, uint> table = IsDark ? DarkTokens : LightTokens;
            uint v;
            if (!table.TryGetValue(token, out v)) v = table["text2"];
            return "#" + v.ToString("X8");
        }

        /// <summary>窗口/任务栏/托盘统一使用 exe 内嵌图标。</summary>
        public static void ApplyAppIcon(Window w)
        {
            if (w == null) return;
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                using (System.Drawing.Icon ico = System.Drawing.Icon.ExtractAssociatedIcon(exe))
                {
                    if (ico == null) return;
                    w.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                        ico.Handle, Int32Rect.Empty,
                        System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                }
            }
            catch (Exception) { }
        }

        static void Apply(bool notify)
        {
            ThemeKind pref = Preference;
            bool dark = pref == ThemeKind.Dark || (pref == ThemeKind.System && SystemPrefersDark());
            bool hasCache;
            lock (cache) hasCache = cache.Count > 0;
            if (dark == IsDark && hasCache)
            {
                if (!notify) return;
                // 同一主题也要让窗口刷新一次（首次 Install 后的首次绘制）
            }
            IsDark = dark;
            lock (cache) cache.Clear();
            if (!notify) return;
            Action h = Changed;
            if (h != null) h();
        }

        // ------------------------------------------------------------------
        // 旧工厂（保留，旧界面还在用）
        // ------------------------------------------------------------------
        static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            SolidColorBrush b2 = new SolidColorBrush(Color.FromRgb(r, g, b));
            b2.Freeze();
            return b2;
        }

        public static Border CardBox()
        {
            Border b = new Border();
            b.Background = Card;
            b.BorderBrush = Border;
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(8);
            b.Padding = new Thickness(16);
            b.Margin = new Thickness(0, 0, 0, 14);
            return b;
        }

        public static TextBlock SectionTitle(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = 14;
            t.FontWeight = FontWeights.SemiBold;
            t.Foreground = Text;
            t.Margin = new Thickness(0, 0, 0, 10);
            return t;
        }

        public static TextBlock Label(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = 12;
            t.Foreground = Muted;
            t.Margin = new Thickness(0, 8, 0, 4);
            return t;
        }

        public static TextBlock Body(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = 12.5;
            t.Foreground = Text;
            t.TextWrapping = TextWrapping.Wrap;
            t.LineHeight = 20;
            return t;
        }

        public static TextBox ReadOnlyValue()
        {
            TextBox t = new TextBox();
            t.IsReadOnly = true;
            t.BorderThickness = new Thickness(0);
            t.Background = Brushes.Transparent;
            t.Padding = new Thickness(0);
            t.FontSize = 13;
            t.Foreground = Text;
            t.TextWrapping = TextWrapping.Wrap;
            t.VerticalContentAlignment = VerticalAlignment.Center;
            t.IsTabStop = true;
            return t;
        }

        public static Button Button(string text, bool primary)
        {
            Button b = new Button();
            b.Content = text;
            b.Padding = new Thickness(12, 5, 12, 5);
            b.MinHeight = 32;
            b.FontSize = 13;
            b.BorderBrush = primary ? Accent : BorderStrong;
            b.Background = primary ? Accent : Brushes.White;
            b.Foreground = primary ? Brushes.White : Text;
            if (primary) b.FontWeight = FontWeights.SemiBold;
            return b;
        }

        public static Button SmallButton(string text)
        {
            Button b = new Button();
            b.Content = text;
            b.FontSize = 11;
            b.Padding = new Thickness(8, 2, 8, 2);
            b.MinHeight = 24;
            b.BorderBrush = BorderStrong;
            b.Background = Brushes.White;
            b.Foreground = Text;
            return b;
        }

        public static void Id(DependencyObject d, string id)
        {
            AutomationProperties.SetAutomationId(d, id);
        }
    }
}
