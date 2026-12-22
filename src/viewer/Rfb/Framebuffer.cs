using System;
using System.Collections.Generic;
using System.Windows;

namespace NewLanVncViewer
{
    internal sealed class Framebuffer
    {
        const int CellSize = 64;

        public readonly object Sync = new object();
        public int Width;
        public int Height;
        public byte[] Pixels;          // 解码写入
        public byte[] DisplayPixels;   // 最近一次整帧提交，UI 只读

        byte[] dirtyCells;
        byte[] pendingCells;           // 当前帧尚未提交的脏格
        bool inFrame;
        int cellsX;
        int cellsY;
        byte[] copyScratch = new byte[0];

        public Framebuffer(int w, int h)
        {
            Resize(w, h);
        }

        public void Resize(int w, int h)
        {
            lock (Sync)
            {
                Width = w;
                Height = h;
                Pixels = new byte[w * h * 4];
                DisplayPixels = new byte[w * h * 4];
                cellsX = (w + CellSize - 1) / CellSize;
                cellsY = (h + CellSize - 1) / CellSize;
                dirtyCells = new byte[cellsX * cellsY];
                pendingCells = new byte[cellsX * cellsY];
                // VR-01: 若在 BeginFrame..EndFrame 帧内收到 -223，保持 inFrame 不变并标记 pendingCells，
                // 确保同帧后续像素能在 EndFrame 时正确提交到 DisplayPixels，不再留黑屏。
                if (inFrame)
                {
                    for (int i = 0; i < pendingCells.Length; i++) pendingCells[i] = 1;
                }
                else
                {
                    for (int i = 0; i < dirtyCells.Length; i++) dirtyCells[i] = 1;
                }
            }
        }

        /// <summary>一帧开始：此后的脏格只记到 pendingCells，UI 不会看到半帧。</summary>
        public void BeginFrame()
        {
            lock (Sync)
            {
                inFrame = true;
                if (pendingCells != null)
                    Array.Clear(pendingCells, 0, pendingCells.Length);
            }
        }

        /// <summary>
        /// 一帧结束：把本帧脏格从 Pixels 拷到 DisplayPixels，再一次性发布给 UI。
        /// 这样 UI 无论定时器何时触发，都只会读到完整的上一帧。
        /// </summary>
        public void EndFrame()
        {
            lock (Sync)
            {
                if (!inFrame) return;
                inFrame = false;
                if (pendingCells == null || DisplayPixels == null || Pixels == null) return;
                int stride = Width * 4;
                for (int cy = 0; cy < cellsY; cy++)
                {
                    int y0 = cy * CellSize;
                    int ch = Math.Min(CellSize, Height - y0);
                    if (ch <= 0) continue;
                    int row = cy * cellsX;
                    for (int cx = 0; cx < cellsX; cx++)
                    {
                        if (pendingCells[row + cx] == 0) continue;
                        int x0 = cx * CellSize;
                        int cw = Math.Min(CellSize, Width - x0);
                        if (cw <= 0) continue;
                        for (int r = 0; r < ch; r++)
                        {
                            int off = (y0 + r) * stride + x0 * 4;
                            Buffer.BlockCopy(Pixels, off, DisplayPixels, off, cw * 4);
                        }
                        dirtyCells[row + cx] = 1;
                    }
                }
                Array.Clear(pendingCells, 0, pendingCells.Length);
            }
        }

        /// <summary>帧解码失败/连接断开：丢弃本帧脏格，避免留下半帧。</summary>
        public void AbortFrame()
        {
            lock (Sync)
            {
                inFrame = false;
                if (pendingCells != null)
                    Array.Clear(pendingCells, 0, pendingCells.Length);
            }
        }

        /// <summary>按 64×64 网格记脏，RenderTick 时再合并成大块，避免每瓦片一次 WPF 写。</summary>
        public void MarkDirty(int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0) return;
            lock (Sync)
            {
                if (x < 0) { w += x; x = 0; }
                if (y < 0) { h += y; y = 0; }
                if (x + w > Width) w = Width - x;
                if (y + h > Height) h = Height - y;
                if (w <= 0 || h <= 0) return;
                byte[] target = inFrame ? pendingCells : dirtyCells;
                if (target == null) return;
                int cx0 = Math.Min(x / CellSize, cellsX - 1);
                int cy0 = Math.Min(y / CellSize, cellsY - 1);
                int cx1 = Math.Min((x + w - 1) / CellSize, cellsX - 1);
                int cy1 = Math.Min((y + h - 1) / CellSize, cellsY - 1);
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    int row = cy * cellsX;
                    for (int cx = cx0; cx <= cx1; cx++) target[row + cx] = 1;
                }
            }
        }

        /// <summary>取脏区：先按行合并连续网格，再纵向合并相同区间。</summary>
        public List<Int32Rect> TakeDirty()
        {
            lock (Sync)
            {
                List<Int32Rect> result = new List<Int32Rect>();
                if (inFrame) return result;   // 解码到一半，不把半帧交给 UI
                if (dirtyCells == null || cellsX <= 0 || cellsY <= 0) return result;

                Dictionary<long, Int32Rect> open = new Dictionary<long, Int32Rect>();
                Dictionary<long, Int32Rect> next = new Dictionary<long, Int32Rect>();
                for (int cy = 0; cy < cellsY; cy++)
                {
                    next.Clear();
                    int row = cy * cellsX;
                    for (int cx = 0; cx < cellsX; )
                    {
                        if (dirtyCells[row + cx] == 0) { cx++; continue; }
                        int start = cx;
                        while (cx < cellsX && dirtyCells[row + cx] != 0) cx++;
                        long key = ((long)start << 32) | (uint)cx;
                        Int32Rect r;
                        if (open.TryGetValue(key, out r))
                        {
                            open.Remove(key);
                            next[key] = new Int32Rect(r.X, r.Y, r.Width, r.Height + CellSize);
                        }
                        else
                        {
                            next[key] = new Int32Rect(start * CellSize, cy * CellSize,
                                (cx - start) * CellSize, CellSize);
                        }
                    }
                    foreach (KeyValuePair<long, Int32Rect> kv in open) AddClamped(result, kv.Value);
                    Dictionary<long, Int32Rect> swap = open;
                    open = next;
                    next = swap;
                }
                foreach (KeyValuePair<long, Int32Rect> kv in open) AddClamped(result, kv.Value);

                Array.Clear(dirtyCells, 0, dirtyCells.Length);
                return result;
            }
        }

        void AddClamped(List<Int32Rect> result, Int32Rect r)
        {
            int x = Math.Max(0, Math.Min(r.X, Width));
            int y = Math.Max(0, Math.Min(r.Y, Height));
            int w = Math.Min(r.Width, Width - x);
            int h = Math.Min(r.Height, Height - y);
            if (w > 0 && h > 0) result.Add(new Int32Rect(x, y, w, h));
        }

        public void WriteRaw(int x, int y, int w, int h, byte[] src)
        {
            if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height) return;
            lock (Sync)
            {
                int stride = Width * 4;
                for (int row = 0; row < h; row++)
                    Buffer.BlockCopy(src, row * w * 4, Pixels, (y + row) * stride + x * 4, w * 4);
                MarkDirty(x, y, w, h);
            }
        }

        public void Fill(int x, int y, int w, int h, uint pixel)
        {
            if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height) return;
            lock (Sync)
            {
                byte b0 = (byte)(pixel & 0xFF);
                byte b1 = (byte)((pixel >> 8) & 0xFF);
                byte b2 = (byte)((pixel >> 16) & 0xFF);
                byte b3 = (byte)((pixel >> 24) & 0xFF);
                int stride = Width * 4;
                for (int row = 0; row < h; row++)
                {
                    int off = (y + row) * stride + x * 4;
                    for (int col = 0; col < w; col++)
                    {
                        Pixels[off] = b0;
                        Pixels[off + 1] = b1;
                        Pixels[off + 2] = b2;
                        Pixels[off + 3] = b3;
                        off += 4;
                    }
                }
                MarkDirty(x, y, w, h);
            }
        }

        public void CopyRect(int dstX, int dstY, int w, int h, int srcX, int srcY)
        {
            if (dstX < 0 || dstY < 0 || srcX < 0 || srcY < 0 || w <= 0 || h <= 0 ||
                dstX + w > Width || dstY + h > Height || srcX + w > Width || srcY + h > Height) return;
            lock (Sync)
            {
                int stride = Width * 4;
                int need = w * h * 4;
                if (copyScratch.Length < need) copyScratch = new byte[need];
                for (int row = 0; row < h; row++)
                    Buffer.BlockCopy(Pixels, (srcY + row) * stride + srcX * 4, copyScratch, row * w * 4, w * 4);
                for (int row = 0; row < h; row++)
                    Buffer.BlockCopy(copyScratch, row * w * 4, Pixels, (dstY + row) * stride + dstX * 4, w * 4);
                MarkDirty(dstX, dstY, w, h);
            }
        }
    }
}
