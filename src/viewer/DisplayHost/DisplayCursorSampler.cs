using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NewLanVncViewer
{
    /// <summary>
    /// 5.7.0：把 Windows 光标编码成小包（位置 + 形状），由 B 端叠加。
    /// 采集帧关闭烘焙光标后，光标可独立于 30fps H.264 更新。
    /// </summary>
    internal sealed class DisplayCursorSampler
    {
        const int PacketHeader = 32;
        const int CURSOR_SHOWING = 0x00000001;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [DllImport("user32.dll")]
        static extern bool GetCursorInfo(ref CURSORINFO pci);

        [DllImport("user32.dll")]
        static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);

        IntPtr lastCursor;
        int lastX = int.MinValue;
        int lastY = int.MinValue;
        int lastVisible = -1;
        byte[] shape;
        int shapeW, shapeH, shapeHx, shapeHy;

        /// <summary>位置/可见性/形状变化时返回 true；packet 为 NLXV 负载（flags bit3）。</summary>
        public bool Sample(Rectangle region, double scale, bool force,
            out byte[] packet, out int len)
        {
            packet = null;
            len = 0;
            CURSORINFO ci = new CURSORINFO();
            ci.cbSize = Marshal.SizeOf(typeof(CURSORINFO));
            bool visible = GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0;
            int x = 0, y = 0;
            bool dirty = false;
            bool newShape = false;

            if (visible)
            {
                x = ci.ptScreenPos.X - region.Left;
                y = ci.ptScreenPos.Y - region.Top;
                if (x < -64 || y < -64 || x >= region.Width + 64 || y >= region.Height + 64)
                    visible = false;
            }
            if (visible)
            {
                if (ci.hCursor != lastCursor && CaptureShape(ci.hCursor, scale))
                {
                    lastCursor = ci.hCursor;
                    newShape = true;
                    dirty = true;
                }
            }
            if (x != lastX || y != lastY || (visible ? 1 : 0) != lastVisible) dirty = true;
            if (!dirty && !force) return false;
            if ((visible ? 1 : 0) != lastVisible)
                Log.Write("cursor visible=" + (visible ? 1 : 0) + " at " + x + "," + y);
            lastX = x;
            lastY = y;
            lastVisible = visible ? 1 : 0;

            // 心跳也带上形状：B 接收窗可能晚于第一包启动，只发位置会让它一直没图。
            // 即使当前光标在 VDD 外也补形状，B 先缓存；进入时只发位置即可。
            bool sendShape = (newShape || force) && shape != null && shape.Length > 0;
            int size = PacketHeader + (sendShape ? shape.Length : 0);
            packet = new byte[size];
            WriteInt(packet, 0, sendShape ? 1 : 0);
            WriteInt(packet, 4, x);
            WriteInt(packet, 8, y);
            WriteInt(packet, 12, visible ? 1 : 0);
            WriteInt(packet, 16, sendShape ? shapeW : 0);
            WriteInt(packet, 20, sendShape ? shapeH : 0);
            WriteInt(packet, 24, shapeHx);
            WriteInt(packet, 28, shapeHy);
            if (sendShape) Buffer.BlockCopy(shape, 0, packet, PacketHeader, shape.Length);
            len = size;
            return true;
        }

        bool CaptureShape(IntPtr hCursor, double scale)
        {
            ICONINFO ii;
            bool hasInfo = GetIconInfo(hCursor, out ii);
            try
            {
                using (Icon icon = Icon.FromHandle(hCursor))
                {
                    int cw = icon.Width, ch = icon.Height;
                    if (cw <= 0 || ch <= 0) return false;
                    // DN-11: 高分屏宿主机 GetCursorInfo 返回的光标本身已按宿主 DPI 放大（如 64x64），
                    // 若再直接乘以 peer scale 会二次放大超过 256px 阈值导致光标隐身；
                    // 先归一化到 32px 基准（保真非标准尺寸比例）再安全夹紧到 256px 以内。
                    double effScale = scale;
                    if (cw > 40 && effScale > 1.0)
                        effScale = Math.Max(1.0, (32.0 * scale) / cw);
                    int dw = Math.Max(1, Math.Min(256, (int)Math.Round(cw * effScale)));
                    int dh = Math.Max(1, Math.Min(256, (int)Math.Round(ch * effScale)));
                    double actualScaleX = (double)dw / cw;
                    double actualScaleY = (double)dh / ch;
                    using (Bitmap bmp = new Bitmap(dw, dh, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.Transparent);
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
                            g.DrawIcon(icon, new Rectangle(0, 0, dw, dh));
                        }
                        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, dw, dh),
                            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            byte[] px = new byte[dw * dh * 4];
                            if (bd.Stride == dw * 4)
                                Marshal.Copy(bd.Scan0, px, 0, px.Length);
                            else
                            {
                                for (int row = 0; row < dh; row++)
                                    Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() +
                                        (long)row * bd.Stride),
                                        px, row * dw * 4, dw * 4);
                            }
                            int alpha = 0, rgb = 0, dark = 0;
                            for (int i = 0; i < px.Length; i += 4)
                            {
                                if (px[i + 3] != 0) alpha++;
                                if ((px[i] | px[i + 1] | px[i + 2]) != 0) rgb++;
                                if (px[i + 3] != 0 && px[i] < 100 &&
                                    px[i + 1] < 100 && px[i + 2] < 100) dark++;
                            }
                            if (alpha == 0)
                            {
                                // 个别 DrawIcon 路径只给 RGB 不给 alpha；给非黑像素补不透明，
                                // 否则 WPF 叠加层会整张透明、看起来光标消失。
                                for (int i = 0; i < px.Length; i += 4)
                                    if ((px[i] | px[i + 1] | px[i + 2]) != 0) px[i + 3] = 255;
                            }
                            // 标准 I 字等单色 XOR 光标画到透明黑底上会变成纯白，
                            // 在白底上彻底隐身。改画黑色主体 + 1px 白描边。
                            bool mono = alpha > 0 && dark == 0;
                            if (mono) MakeMonochromeReadable(px, dw, dh);
                            Log.Write("cursor shape " + dw + "x" + dh + " alpha=" + alpha +
                                " rgb=" + rgb + " dark=" + dark + " mono=" + (mono ? 1 : 0));
                            shape = px;
                            shapeW = dw;
                            shapeH = dh;
                            shapeHx = hasInfo ? Math.Max(0, Math.Min(dw - 1, (int)Math.Round(ii.xHotspot * actualScaleX))) : 0;
                            shapeHy = hasInfo ? Math.Max(0, Math.Min(dh - 1, (int)Math.Round(ii.yHotspot * actualScaleY))) : 0;
                            return true;
                        }
                        finally { bmp.UnlockBits(bd); }
                    }
                }
            }
            catch (Exception) { return false; }
            finally
            {
                if (hasInfo)
                {
                    if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                    if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                }
            }
        }

        static void MakeMonochromeReadable(byte[] px, int w, int h)
        {
            bool[] core = new bool[w * h];
            for (int i = 0; i < core.Length; i++)
                core[i] = px[i * 4 + 3] != 0;
            // 黑色主体
            for (int i = 0; i < core.Length; i++)
            {
                if (!core[i]) continue;
                int o = i * 4;
                px[o] = px[o + 1] = px[o + 2] = 0;
                px[o + 3] = 255;
            }
            // 1px 白色外描边：白底靠黑主体，黑底靠白边
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (core[i]) continue;
                    bool near = false;
                    for (int dy = -1; dy <= 1 && !near; dy++)
                    {
                        int yy = y + dy;
                        if (yy < 0 || yy >= h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx;
                            if (xx < 0 || xx >= w) continue;
                            if (core[yy * w + xx]) { near = true; break; }
                        }
                    }
                    if (!near) continue;
                    int o = i * 4;
                    px[o] = px[o + 1] = px[o + 2] = 255;
                    px[o + 3] = 255;
                }
            }
        }

        static void WriteInt(byte[] b, int off, int v)
        {
            b[off] = (byte)v; b[off + 1] = (byte)(v >> 8);
            b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
        }
    }
}
