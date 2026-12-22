using System;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace NewLanVncViewer
{
    /// <summary>
    /// 本机按键 → RFB keysym。
    ///
    /// 两条路径，不能混用：
    /// 1) 命名键（修饰键/方向键/功能键/编辑键/小键盘）直接发虚拟键 keysym，
    ///    引擎按 VK 注入，才能保留 NumLock、方向键等原生语义。
    /// 2) 可打印字符键按"本机真实键盘状态（Shift/CapsLock/本地布局）"换算出目标字符，
    ///    再发字符 keysym。原因是 TightVNC 服务端的 keySymToVirtualCode 只认辅助键
    ///    （vendor/util/Keymap.cpp 的 SERVER_AUXILIARY_TRANSLATE_TABLE），字母数字会落到
    ///    injectCharEvent → VkKeyScanExW(ch) → 由"字符"反推按键与 Shift 状态
    ///    （vendor/win-system/InputInjector.cpp 的 shiftPressNeeded/shiftUpNeeded）。
    ///    即服务端是"字符决定 Shift"，而不是"Shift 决定字符"：
    ///    发小写 keysym 会让 Shift+A 出 a、Shift+1 出 1、Ctrl+Shift+A 退化成 Ctrl+A。
    /// </summary>
    internal static class InputMapper
    {
        const int MAPVK_VK_TO_VSC = 0;
        // Win10 1607+ 才支持"不改键盘状态"，老系统上死键状态可能被吃掉，只是本机副作用。
        const uint TounicodeNoStateChange = 0x04;

        const byte VkShift = 0x10;
        const byte VkControl = 0x11;
        const byte VkMenu = 0x12;
        const byte VkLShift = 0xA0;
        const byte VkRShift = 0xA1;
        const byte VkLControl = 0xA2;
        const byte VkRControl = 0xA3;
        const byte VLMenu = 0xA4;
        const byte VRMenu = 0xA5;

        [DllImport("user32.dll")]
        static extern bool GetKeyboardState(byte[] lpKeyState);

        [DllImport("user32.dll")]
        static extern int MapVirtualKeyEx(int uCode, int uMapType, IntPtr dwhkl);

        [DllImport("user32.dll")]
        static extern IntPtr GetKeyboardLayout(int idThread);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int ToUnicodeEx(int wVirtKey, int wScanCode, byte[] lpKeyState,
            [Out] char[] pwszBuff, int cchBuff, uint wFlags, IntPtr dwhkl);

        /// <summary>按键 → 要发送的 keysym；无法映射（如死键）返回 false。</summary>
        public static bool TryMap(Key key, out uint sym)
        {
            sym = 0;
            if (IsCharacterKey(key))
            {
                int cp = CharOf(key);
                if (cp < 0) return false;            // 死键：本机在等组合，别把基字符发过去
                if (cp == 0)
                {
                    sym = ToKeySym(key);             // 取不到字符时退回基字符（保持旧行为）
                    return sym != 0;
                }
                sym = CharKeySym(cp);
                return true;
            }
            sym = ToKeySym(key);
            return sym != 0;
        }

        /// <summary>会产生可打印字符的键。小键盘/方向键不算，避免抢走 VK 语义。</summary>
        static bool IsCharacterKey(Key key)
        {
            if (key >= Key.A && key <= Key.Z) return true;
            if (key >= Key.D0 && key <= Key.D9) return true;
            switch (key)
            {
                case Key.Space:
                case Key.OemMinus:
                case Key.OemPlus:
                case Key.OemOpenBrackets:
                case Key.OemCloseBrackets:
                case Key.OemSemicolon:
                case Key.OemQuotes:
                case Key.OemComma:
                case Key.OemPeriod:
                case Key.OemQuestion:
                case Key.OemPipe:
                case Key.OemTilde:
                case Key.OemBackslash:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// VR-12: 该键在本机当前状态下实际会打出的 Unicode 码点：>0 码点，0 没有字符，-1 死键。
        /// 1) 真正按下 Ctrl（非欧洲 AltGr = LCtrl+RAlt）时，对 A-Z 优先按虚拟键直接映射 ASCII 字母，
        ///    保证非拉丁键盘布局（俄/阿/希/中等）下 Ctrl+C/V/A/Z 快捷键始终有效；
        /// 2) 欧洲布局按下 AltGr（Ctrl+RAlt）时保留修饰态交给 ToUnicodeEx 产出 @/€/{/} 等字符；
        /// 3) 正确合并 UTF-16 代理对，不再截断非 BMP 字符。
        /// </summary>
        static int CharOf(Key key)
        {
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk <= 0) return 0;
            byte[] state = new byte[256];
            try
            {
                if (!GetKeyboardState(state)) return 0;
                bool shiftDown = ((state[VkShift] | state[VkLShift] | state[VkRShift]) & 0x80) != 0;
                bool ctrlDown = ((state[VkControl] | state[VkLControl] | state[VkRControl]) & 0x80) != 0;
                bool rAltDown = (state[VRMenu] & 0x80) != 0;
                bool lAltDown = (state[VLMenu] & 0x80) != 0;
                bool isAltGr = ctrlDown && rAltDown && !lAltDown;

                // 非 AltGr 的 Ctrl 组合键：优先按物理虚拟键映射 ASCII 字母/数字，避免非拉丁布局导致快捷键失效。
                if (ctrlDown && !isAltGr)
                {
                    if (key >= Key.A && key <= Key.Z)
                        return (shiftDown ? 'A' : 'a') + ((int)key - (int)Key.A);
                    if (key >= Key.D0 && key <= Key.D9 && !shiftDown)
                        return '0' + ((int)key - (int)Key.D0);
                }

                if (!isAltGr)
                {
                    state[VkControl] = 0;
                    state[VkLControl] = 0;
                    state[VkRControl] = 0;
                    state[VkMenu] = 0;
                    state[VLMenu] = 0;
                    state[VRMenu] = 0;
                }
                // 键盘状态里高两位是修饰标记；只保留 Shift 与 CapsLock 的按下/锁定位。
                state[VkShift] &= 0x80;
                state[VkLShift] &= 0x80;
                state[VkRShift] &= 0x80;

                IntPtr hkl = GetKeyboardLayout(0);
                char[] buf = new char[8];
                int n = ToUnicodeEx(vk, MapVirtualKeyEx(vk, MAPVK_VK_TO_VSC, hkl), state,
                    buf, buf.Length, TounicodeNoStateChange, hkl);
                if (n < 0) return -1;
                if (n == 0) return 0;
                int cp;
                if (n >= 2 && char.IsHighSurrogate(buf[0]) && char.IsLowSurrogate(buf[1]))
                    cp = char.ConvertToUtf32(buf[0], buf[1]);
                else
                    cp = buf[0];
                if (cp < 0x20 || cp == 0x7F) return 0;
                if (cp >= 0x80 && cp < 0xA0) return 0;   // C1 控制字符区
                return cp;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>Unicode 码点 → RFB keysym：Latin-1 就是自己；其余用 0x01000000 + codepoint。</summary>
        internal static uint CharKeySym(int cp)
        {
            if (cp >= 0x20 && cp <= 0x7E) return (uint)cp;
            if (cp >= 0xA0 && cp <= 0xFF) return (uint)cp;
            return 0x01000000u + (uint)cp;
        }

        /// <summary>命名键的静态映射（与旧实现一致）。</summary>
        static uint ToKeySym(Key key)
        {
            if (key >= Key.A && key <= Key.Z) return (uint)('a' + ((int)key - (int)Key.A));
            if (key >= Key.D0 && key <= Key.D9) return (uint)('0' + ((int)key - (int)Key.D0));
            if (key >= Key.NumPad0 && key <= Key.NumPad9) return (uint)(0xFFB0 + ((int)key - (int)Key.NumPad0));
            if (key >= Key.F1 && key <= Key.F12) return (uint)(0xFFBE + ((int)key - (int)Key.F1));

            switch (key)
            {
                case Key.Space: return 0x20;
                case Key.Return: return 0xFF0D;
                case Key.Tab: return 0xFF09;
                case Key.Back: return 0xFF08;
                case Key.Escape: return 0xFF1B;
                case Key.Delete: return 0xFFFF;
                case Key.Insert: return 0xFF63;
                case Key.Home: return 0xFF50;
                case Key.End: return 0xFF57;
                case Key.PageUp: return 0xFF55;
                case Key.PageDown: return 0xFF56;
                case Key.Left: return 0xFF51;
                case Key.Up: return 0xFF52;
                case Key.Right: return 0xFF53;
                case Key.Down: return 0xFF54;
                case Key.PrintScreen: return 0xFF61;
                case Key.Pause: return 0xFF13;
                case Key.Scroll: return 0xFF14;
                case Key.NumLock: return 0xFF7F;
                case Key.CapsLock: return 0xFFE5;
                case Key.Apps: return 0xFF67;
                case Key.LeftShift: return 0xFFE1;
                case Key.RightShift: return 0xFFE2;
                case Key.LeftCtrl: return 0xFFE3;
                case Key.RightCtrl: return 0xFFE4;
                case Key.LeftAlt: return 0xFFE9;
                case Key.RightAlt: return 0xFFEA;
                case Key.LWin: return 0xFFEB;
                case Key.RWin: return 0xFFEC;
                case Key.Multiply: return 0xFFAA;
                case Key.Add: return 0xFFAB;
                case Key.Separator: return 0xFFAC;
                case Key.Subtract: return 0xFFAD;
                case Key.Decimal: return 0xFFAE;
                case Key.Divide: return 0xFFAF;
                case Key.OemMinus: return 0x2D;
                case Key.OemPlus: return 0x3D;
                case Key.OemOpenBrackets: return 0x5B;
                case Key.OemCloseBrackets: return 0x5D;
                case Key.OemSemicolon: return 0x3B;
                case Key.OemQuotes: return 0x27;
                case Key.OemComma: return 0x2C;
                case Key.OemPeriod: return 0x2E;
                case Key.OemQuestion: return 0x2F;
                case Key.OemPipe: return 0x5C;
                case Key.OemTilde: return 0x60;
                case Key.OemBackslash: return 0x5C;
                default: return 0;
            }
        }
    }
}
