using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 对端屏幕相对本机主屏幕的方位。
    /// 若发起端选择 Right（对方在右侧），则接受端自动镜像为 Left（对方在左侧）。
    /// </summary>
    internal enum CollabEdge : byte
    {
        Left = 0,
        Right = 1,
        Top = 2,
        Bottom = 3
    }

    internal static class CollabEdgeUtil
    {
        public static CollabEdge Opposite(CollabEdge edge)
        {
            switch (edge)
            {
                case CollabEdge.Left: return CollabEdge.Right;
                case CollabEdge.Right: return CollabEdge.Left;
                case CollabEdge.Top: return CollabEdge.Bottom;
                case CollabEdge.Bottom: return CollabEdge.Top;
                default: return CollabEdge.Left;
            }
        }

        public static string DisplayName(CollabEdge edge)
        {
            switch (edge)
            {
                case CollabEdge.Left: return "左侧";
                case CollabEdge.Right: return "右侧";
                case CollabEdge.Top: return "上方";
                case CollabEdge.Bottom: return "下方";
                default: return "右侧";
            }
        }
    }

    /// <summary>
    /// 多屏协同通道 SNI 与帧协议常量（对称全双工：A↔B 使用完全相同的消息类型）。
    /// 帧格式：[1B type][4B big-endian length][payload]。
    /// </summary>
    internal static class CollabProtocol
    {
        public const ushort Version = 1;
        public const string SniCtrl = "nlv2-collab-ctrl.local";
        public const string SniVidAb = "nlv2-collab-vid-ab.local";
        public const string SniVidBa = "nlv2-collab-vid-ba.local";

        public const byte AgentChannelCtrl = 4;
        public const byte AgentChannelVidAb = 5;
        public const byte AgentChannelVidBa = 6;

        public const int SessionIdLength = 16;
        public const int MaxFrameBytes = 16 * 1024 * 1024;

        // ---- 握手与生命周期 ----
        public const byte MsgHello = 0x01;
        public const byte MsgHelloAck = 0x02;
        public const byte MsgPing = 0x03;
        public const byte MsgPong = 0x04;
        public const byte MsgBye = 0x05;
        public const byte MsgTopologyUpdate = 0x06;

        // ---- 双向软件 KVM ----
        public const byte MsgKvmEnter = 0x10;
        public const byte MsgKvmLeave = 0x11;
        public const byte MsgKvmMouseMove = 0x12;
        public const byte MsgKvmMouseButton = 0x13;
        public const byte MsgKvmMouseWheel = 0x14;
        public const byte MsgKvmKey = 0x15;
        public const byte MsgKvmUnicode = 0x16;
        public const byte MsgKvmReleaseAll = 0x17;

        // ---- 舞台窗口流与悬浮代理窗 ----
        public const byte MsgStageLayout = 0x20;
        public const byte MsgWindowIcon = 0x21;
        public const byte MsgProxyMouse = 0x22;
        public const byte MsgProxyKey = 0x23;
        public const byte MsgProxyText = 0x24;
        public const byte MsgProxyActivate = 0x25;
        public const byte MsgProxyAction = 0x26;
        public const byte MsgWindowReturn = 0x27;
        public const byte MsgWindowHandoff = 0x28;
        public const byte MsgStageReady = 0x29;

        // ---- 双向剪贴板 ----
        public const byte MsgClipText = 0x30;
        public const byte MsgClipPng = 0x31;

        // ---- 窗口标志 ----
        public const uint WinFlagPopup = 1u << 0;
        public const uint WinFlagTopmost = 1u << 1;
        public const uint WinFlagMinimized = 1u << 2;
        public const uint WinFlagMaximized = 1u << 3;
        public const uint WinFlagActive = 1u << 4;
        // 高 16..23 位编码子窗/对话框 DPI 补偿百分比（0=不缩放，125..250=放大倍率%），保持协议版本 1 向后兼容
        public const int WinFlagDpiBoostShift = 16;
        public const uint WinFlagDpiBoostMask = 0xFFu << WinFlagDpiBoostShift;

        // ---- 代理鼠标动作 ----
        public const byte MouseMove = 0;
        public const byte MouseDown = 1;
        public const byte MouseUp = 2;
        public const byte MouseWheel = 3;
        public const byte MouseHWheel = 4;

        // ---- 代理窗口控制动作 ----
        public const byte ProxyActionRestore = 0;
        public const byte ProxyActionMinimize = 1;
        public const byte ProxyActionMaximize = 2;
        public const byte ProxyActionClose = 3;
        public const byte ProxyActionMove = 4;

        public static string NewSessionId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, SessionIdLength);
        }

        public static bool ReadFrame(Stream s, out byte type, out byte[] payload)
        {
            type = 0;
            payload = null;
            byte[] hdr = new byte[5];
            int n = ReadExact(s, hdr, 0, 5);
            if (n < 5) return false;
            int len = (hdr[1] << 24) | (hdr[2] << 16) | (hdr[3] << 8) | hdr[4];
            if (len < 0 || len > MaxFrameBytes)
                throw new IOException("协同帧长度非法: " + len);
            payload = len == 0 ? new byte[0] : new byte[len];
            if (len > 0 && ReadExact(s, payload, 0, len) < len) return false;
            type = hdr[0];
            return true;
        }

        public static void WriteFrame(Stream s, byte type, byte[] payload, object writeLock)
        {
            int len = payload == null ? 0 : payload.Length;
            if (len > MaxFrameBytes) throw new IOException("协同帧超限: " + len);
            byte[] hdr = new byte[5];
            hdr[0] = type;
            hdr[1] = (byte)(len >> 24);
            hdr[2] = (byte)(len >> 16);
            hdr[3] = (byte)(len >> 8);
            hdr[4] = (byte)len;
            if (writeLock != null)
            {
                lock (writeLock)
                {
                    s.Write(hdr, 0, 5);
                    if (len > 0) s.Write(payload, 0, len);
                    s.Flush();
                }
            }
            else
            {
                s.Write(hdr, 0, 5);
                if (len > 0) s.Write(payload, 0, len);
                s.Flush();
            }
        }

        public static int ReadExact(Stream s, byte[] buf, int off, int count)
        {
            int got = 0;
            while (got < count)
            {
                int r = s.Read(buf, off + got, count - got);
                if (r <= 0) return got;
                got += r;
            }
            return got;
        }

        public static void WriteString(BinaryWriter w, string s)
        {
            byte[] b = string.IsNullOrEmpty(s) ? new byte[0] : Encoding.UTF8.GetBytes(s);
            w.Write(b.Length);
            if (b.Length > 0) w.Write(b);
        }

        public static string ReadString(BinaryReader r, int maxBytes)
        {
            int len = r.ReadInt32();
            if (len < 0 || len > maxBytes) throw new IOException("字符串长度非法: " + len);
            if (len == 0) return "";
            byte[] b = r.ReadBytes(len);
            if (b.Length < len) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(b);
        }
    }

    internal sealed class CollabHello
    {
        public ushort Version = CollabProtocol.Version;
        public string SessionId = "";
        public string HostName = "";
        public int ScreenW;
        public int ScreenH;
        public int DpiPct = 100;
        public int WorkX;
        public int WorkY;
        public int WorkW;
        public int WorkH;
        public CollabEdge PeerSide = CollabEdge.Right;
        public bool VddReady;
        public bool CanVideo = true;

        public byte[] Encode()
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(Version);
                CollabProtocol.WriteString(w, SessionId);
                CollabProtocol.WriteString(w, HostName);
                w.Write(ScreenW);
                w.Write(ScreenH);
                w.Write(DpiPct);
                w.Write(WorkX);
                w.Write(WorkY);
                w.Write(WorkW);
                w.Write(WorkH);
                w.Write((byte)PeerSide);
                w.Write((byte)(VddReady ? 1 : 0));
                w.Write((byte)(CanVideo ? 1 : 0));
                return ms.ToArray();
            }
        }

        public static CollabHello Decode(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
            {
                CollabHello h = new CollabHello();
                h.Version = r.ReadUInt16();
                h.SessionId = CollabProtocol.ReadString(r, 128);
                h.HostName = CollabProtocol.ReadString(r, 256);
                h.ScreenW = r.ReadInt32();
                h.ScreenH = r.ReadInt32();
                h.DpiPct = r.ReadInt32();
                h.WorkX = r.ReadInt32();
                h.WorkY = r.ReadInt32();
                h.WorkW = r.ReadInt32();
                h.WorkH = r.ReadInt32();
                h.PeerSide = (CollabEdge)r.ReadByte();
                h.VddReady = r.ReadByte() != 0;
                h.CanVideo = r.ReadByte() != 0;
                return h;
            }
        }
    }

    internal sealed class CollabHelloAck
    {
        public bool Allow;
        public string Reason = "";
        public string HostName = "";
        public int ScreenW;
        public int ScreenH;
        public int DpiPct = 100;
        public int WorkX;
        public int WorkY;
        public int WorkW;
        public int WorkH;
        public bool VddReady;
        public bool CanVideo = true;

        public byte[] Encode()
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write((byte)(Allow ? 1 : 0));
                CollabProtocol.WriteString(w, Reason);
                CollabProtocol.WriteString(w, HostName);
                w.Write(ScreenW);
                w.Write(ScreenH);
                w.Write(DpiPct);
                w.Write(WorkX);
                w.Write(WorkY);
                w.Write(WorkW);
                w.Write(WorkH);
                w.Write((byte)(VddReady ? 1 : 0));
                w.Write((byte)(CanVideo ? 1 : 0));
                return ms.ToArray();
            }
        }

        public static CollabHelloAck Decode(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
            {
                CollabHelloAck a = new CollabHelloAck();
                a.Allow = r.ReadByte() != 0;
                a.Reason = CollabProtocol.ReadString(r, 1024);
                a.HostName = CollabProtocol.ReadString(r, 256);
                a.ScreenW = r.ReadInt32();
                a.ScreenH = r.ReadInt32();
                a.DpiPct = r.ReadInt32();
                a.WorkX = r.ReadInt32();
                a.WorkY = r.ReadInt32();
                a.WorkW = r.ReadInt32();
                a.WorkH = r.ReadInt32();
                a.VddReady = r.ReadByte() != 0;
                a.CanVideo = r.ReadByte() != 0;
                return a;
            }
        }
    }

    internal sealed class StageWindowInfo
    {
        public ulong Hwnd;
        public int X;
        public int Y;
        public int W;
        public int H;
        public uint Flags;
        public ulong OwnerHwnd;
        public ushort ZOrder;
        public string Title = "";

        public bool IsPopup { get { return (Flags & CollabProtocol.WinFlagPopup) != 0; } }
        public bool IsTopmost { get { return (Flags & CollabProtocol.WinFlagTopmost) != 0; } }
        public bool IsMinimized { get { return (Flags & CollabProtocol.WinFlagMinimized) != 0; } }
        public bool IsMaximized { get { return (Flags & CollabProtocol.WinFlagMaximized) != 0; } }
        public bool IsActive { get { return (Flags & CollabProtocol.WinFlagActive) != 0; } }
        public int DpiBoostPct { get { return (int)((Flags & CollabProtocol.WinFlagDpiBoostMask) >> CollabProtocol.WinFlagDpiBoostShift); } }
    }

    internal sealed class StageLayoutMsg
    {
        public int StageW;
        public int StageH;
        public List<StageWindowInfo> Windows = new List<StageWindowInfo>();

        public byte[] Encode()
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(StageW);
                w.Write(StageH);
                int count = Windows == null ? 0 : Math.Min(Windows.Count, 256);
                w.Write((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    StageWindowInfo it = Windows[i];
                    w.Write(it.Hwnd);
                    w.Write(it.X);
                    w.Write(it.Y);
                    w.Write(it.W);
                    w.Write(it.H);
                    w.Write(it.Flags);
                    w.Write(it.OwnerHwnd);
                    w.Write(it.ZOrder);
                    CollabProtocol.WriteString(w, it.Title);
                }
                return ms.ToArray();
            }
        }

        public static StageLayoutMsg Decode(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
            {
                StageLayoutMsg m = new StageLayoutMsg();
                m.StageW = r.ReadInt32();
                m.StageH = r.ReadInt32();
                int count = r.ReadUInt16();
                if (count > 256) throw new IOException("窗口数量超限: " + count);
                for (int i = 0; i < count; i++)
                {
                    StageWindowInfo it = new StageWindowInfo();
                    it.Hwnd = r.ReadUInt64();
                    it.X = r.ReadInt32();
                    it.Y = r.ReadInt32();
                    it.W = r.ReadInt32();
                    it.H = r.ReadInt32();
                    it.Flags = r.ReadUInt32();
                    it.OwnerHwnd = r.ReadUInt64();
                    it.ZOrder = r.ReadUInt16();
                    it.Title = CollabProtocol.ReadString(r, 1024);
                    m.Windows.Add(it);
                }
                return m;
            }
        }
    }

    internal static class CollabCodec
    {
        public static byte[] EncodeKvmEnter(CollabEdge edge, float normPos,
            bool carrying, ulong carryHwnd, int grabX, int grabY)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write((byte)edge);
                w.Write(normPos);
                w.Write((byte)(carrying ? 1 : 0));
                w.Write(carryHwnd);
                w.Write(grabX);
                w.Write(grabY);
                return ms.ToArray();
            }
        }

        public static void DecodeKvmEnter(byte[] data, out CollabEdge edge, out float normPos,
            out bool carrying, out ulong carryHwnd, out int grabX, out int grabY)
        {
            if (data == null || data.Length < 22) throw new InvalidDataException("KvmEnter frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms))
            {
                edge = (CollabEdge)r.ReadByte();
                normPos = r.ReadSingle();
                carrying = r.ReadByte() != 0;
                carryHwnd = r.ReadUInt64();
                grabX = r.ReadInt32();
                grabY = r.ReadInt32();
            }
        }

        public static byte[] EncodeKvmLeave(CollabEdge edge, float normPos)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write((byte)edge);
                w.Write(normPos);
                return ms.ToArray();
            }
        }

        public static void DecodeKvmLeave(byte[] data, out CollabEdge edge, out float normPos)
        {
            if (data == null || data.Length < 5) throw new InvalidDataException("KvmLeave frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms))
            {
                edge = (CollabEdge)r.ReadByte();
                normPos = r.ReadSingle();
            }
        }

        public static byte[] EncodeKvmMouseMove(int dx, int dy)
        {
            byte[] b = new byte[8];
            Buffer.BlockCopy(BitConverter.GetBytes(dx), 0, b, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(dy), 0, b, 4, 4);
            return b;
        }

        public static void DecodeKvmMouseMove(byte[] data, out int dx, out int dy)
        {
            if (data == null || data.Length < 8) throw new InvalidDataException("KvmMouseMove frame truncated");
            dx = BitConverter.ToInt32(data, 0);
            dy = BitConverter.ToInt32(data, 4);
        }

        public static byte[] EncodeKvmMouseButton(byte button, bool down)
        {
            return new byte[] { button, (byte)(down ? 1 : 0) };
        }

        public static void DecodeKvmMouseButton(byte[] data, out byte button, out bool down)
        {
            if (data == null || data.Length < 2) throw new InvalidDataException("KvmMouseButton frame truncated");
            button = data[0];
            down = data[1] != 0;
        }

        public static byte[] EncodeKvmMouseWheel(int delta, bool horizontal)
        {
            byte[] b = new byte[5];
            Buffer.BlockCopy(BitConverter.GetBytes(delta), 0, b, 0, 4);
            b[4] = (byte)(horizontal ? 1 : 0);
            return b;
        }

        public static void DecodeKvmMouseWheel(byte[] data, out int delta, out bool horizontal)
        {
            if (data == null || data.Length < 5) throw new InvalidDataException("KvmMouseWheel frame truncated");
            delta = BitConverter.ToInt32(data, 0);
            horizontal = data[4] != 0;
        }

        public static byte[] EncodeKvmKey(ushort vk, ushort scan, bool down, bool extended)
        {
            byte[] b = new byte[5];
            Buffer.BlockCopy(BitConverter.GetBytes(vk), 0, b, 0, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(scan), 0, b, 2, 2);
            b[4] = (byte)((down ? 1 : 0) | (extended ? 2 : 0));
            return b;
        }

        public static void DecodeKvmKey(byte[] data, out ushort vk, out ushort scan,
            out bool down, out bool extended)
        {
            if (data == null || data.Length < 5) throw new InvalidDataException("KvmKey frame truncated");
            vk = BitConverter.ToUInt16(data, 0);
            scan = BitConverter.ToUInt16(data, 2);
            down = (data[4] & 1) != 0;
            extended = (data[4] & 2) != 0;
        }

        public static byte[] EncodeProxyMouse(ulong hwnd, int stageX, int stageY,
            byte action, int buttonOrDelta)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(hwnd);
                w.Write(stageX);
                w.Write(stageY);
                w.Write(action);
                w.Write(buttonOrDelta);
                return ms.ToArray();
            }
        }

        public static void DecodeProxyMouse(byte[] data, out ulong hwnd, out int stageX,
            out int stageY, out byte action, out int buttonOrDelta)
        {
            if (data == null || data.Length < 21) throw new InvalidDataException("ProxyMouse frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms))
            {
                hwnd = r.ReadUInt64();
                stageX = r.ReadInt32();
                stageY = r.ReadInt32();
                action = r.ReadByte();
                buttonOrDelta = r.ReadInt32();
            }
        }

        public static byte[] EncodeProxyKey(ulong hwnd, ushort vk, ushort scan,
            bool down, bool extended)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(hwnd);
                w.Write(vk);
                w.Write(scan);
                w.Write((byte)((down ? 1 : 0) | (extended ? 2 : 0)));
                return ms.ToArray();
            }
        }

        public static void DecodeProxyKey(byte[] data, out ulong hwnd, out ushort vk,
            out ushort scan, out bool down, out bool extended)
        {
            if (data == null || data.Length < 13) throw new InvalidDataException("ProxyKey frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms))
            {
                hwnd = r.ReadUInt64();
                vk = r.ReadUInt16();
                scan = r.ReadUInt16();
                byte f = r.ReadByte();
                down = (f & 1) != 0;
                extended = (f & 2) != 0;
            }
        }

        public static byte[] EncodeProxyText(ulong hwnd, string text)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(hwnd);
                CollabProtocol.WriteString(w, text);
                return ms.ToArray();
            }
        }

        public static void DecodeProxyText(byte[] data, out ulong hwnd, out string text)
        {
            if (data == null || data.Length < 12) throw new InvalidDataException("ProxyText frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
            {
                hwnd = r.ReadUInt64();
                text = CollabProtocol.ReadString(r, 65536);
            }
        }

        public static byte[] EncodeProxyActivate(ulong hwnd, bool active)
        {
            byte[] b = new byte[9];
            Buffer.BlockCopy(BitConverter.GetBytes(hwnd), 0, b, 0, 8);
            b[8] = (byte)(active ? 1 : 0);
            return b;
        }

        public static void DecodeProxyActivate(byte[] data, out ulong hwnd, out bool active)
        {
            if (data == null || data.Length < 9) throw new InvalidDataException("ProxyActivate frame truncated");
            hwnd = BitConverter.ToUInt64(data, 0);
            active = data[8] != 0;
        }

        public static byte[] EncodeProxyAction(ulong hwnd, byte action, int x, int y, int w, int h)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                bw.Write(hwnd);
                bw.Write(action);
                bw.Write(x);
                bw.Write(y);
                bw.Write(w);
                bw.Write(h);
                return ms.ToArray();
            }
        }

        public static void DecodeProxyAction(byte[] data, out ulong hwnd, out byte action,
            out int x, out int y, out int w, out int h)
        {
            if (data == null || data.Length < 25) throw new InvalidDataException("ProxyAction frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader br = new BinaryReader(ms))
            {
                hwnd = br.ReadUInt64();
                action = br.ReadByte();
                x = br.ReadInt32();
                y = br.ReadInt32();
                w = br.ReadInt32();
                h = br.ReadInt32();
            }
        }

        public static byte[] EncodeWindowReturn(ulong hwnd, CollabEdge edge, float normPos,
            int grabX, int grabY, bool mouseDown)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(hwnd);
                w.Write((byte)edge);
                w.Write(normPos);
                w.Write(grabX);
                w.Write(grabY);
                w.Write((byte)(mouseDown ? 1 : 0));
                return ms.ToArray();
            }
        }

        public static void DecodeWindowReturn(byte[] data, out ulong hwnd, out CollabEdge edge,
            out float normPos, out int grabX, out int grabY, out bool mouseDown)
        {
            if (data == null || data.Length < 22) throw new InvalidDataException("WindowReturn frame truncated");
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader r = new BinaryReader(ms))
            {
                hwnd = r.ReadUInt64();
                edge = (CollabEdge)r.ReadByte();
                normPos = r.ReadSingle();
                grabX = r.ReadInt32();
                grabY = r.ReadInt32();
                mouseDown = r.ReadByte() != 0;
            }
        }

        public static byte[] EncodeWindowIcon(ulong hwnd, byte[] png)
        {
            int len = png == null ? 0 : png.Length;
            byte[] b = new byte[8 + len];
            Buffer.BlockCopy(BitConverter.GetBytes(hwnd), 0, b, 0, 8);
            if (len > 0) Buffer.BlockCopy(png, 0, b, 8, len);
            return b;
        }

        public static void DecodeWindowIcon(byte[] data, out ulong hwnd, out byte[] png)
        {
            if (data == null || data.Length < 8) throw new InvalidDataException("WindowIcon frame truncated");
            hwnd = BitConverter.ToUInt64(data, 0);
            int len = data.Length - 8;
            png = new byte[Math.Max(0, len)];
            if (len > 0) Buffer.BlockCopy(data, 8, png, 0, len);
        }

        public static byte[] EncodeStageReady(int stageW, int stageH, bool hasVideo)
        {
            byte[] b = new byte[9];
            Buffer.BlockCopy(BitConverter.GetBytes(stageW), 0, b, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(stageH), 0, b, 4, 4);
            b[8] = (byte)(hasVideo ? 1 : 0);
            return b;
        }

        public static void DecodeStageReady(byte[] data, out int stageW, out int stageH, out bool hasVideo)
        {
            if (data == null || data.Length < 9) throw new InvalidDataException("StageReady frame truncated");
            stageW = BitConverter.ToInt32(data, 0);
            stageH = BitConverter.ToInt32(data, 4);
            hasVideo = data[8] != 0;
        }
    }
}
