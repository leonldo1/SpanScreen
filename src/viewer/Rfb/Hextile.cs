using System;

namespace NewLanVncViewer
{
    internal static class Hextile
    {
        [ThreadStatic] static byte[] tileBuffer;

        public static void Decode(RfbClient client, Framebuffer fb, int x, int y, int w, int h)
        {
            int tilesX = (w + 15) / 16;
            int tilesY = (h + 15) / 16;
            uint lastBg = 0;
            uint lastFg = 0;

            for (int ty = 0; ty < tilesY; ty++)
            {
                for (int tx = 0; tx < tilesX; tx++)
                {
                    int tw = Math.Min(16, w - tx * 16);
                    int th = Math.Min(16, h - ty * 16);
                    int tileX = x + tx * 16;
                    int tileY = y + ty * 16;
                    int sub = client.ReadByte();

                    if ((sub & 1) != 0)
                    {
                        if (tileBuffer == null) tileBuffer = new byte[16 * 16 * 4];
                        int need = tw * th * 4;
                        client.ReadExact(tileBuffer, 0, need);
                        fb.WriteRaw(tileX, tileY, tw, th, tileBuffer);
                        continue;
                    }

                    uint bg = lastBg;
                    uint fg = lastFg;
                    if ((sub & 2) != 0) { bg = client.ReadPixel(); lastBg = bg; }
                    if ((sub & 4) != 0) { fg = client.ReadPixel(); lastFg = fg; }

                    fb.Fill(tileX, tileY, tw, th, bg);

                    if ((sub & 8) != 0)
                    {
                        int count = client.ReadByte();
                        bool colored = (sub & 16) != 0;
                        for (int i = 0; i < count; i++)
                        {
                            uint color = colored ? client.ReadPixel() : fg;
                            int xy = client.ReadByte();
                            int wh = client.ReadByte();
                            int sx = (xy >> 4) & 0xF;
                            int sy = xy & 0xF;
                            int sw = ((wh >> 4) & 0xF) + 1;
                            int sh = (wh & 0xF) + 1;
                            // VR-09: 校验子矩形不越出当前 16x16 瓦片边界，防止污染相邻像素。
                            if (sx + sw > tw || sy + sh > th)
                                throw new System.IO.IOException("Hextile 子矩形越出瓦片边界");
                            fb.Fill(tileX + sx, tileY + sy, sw, sh, color);
                        }
                    }
                }
            }
        }
    }
}
