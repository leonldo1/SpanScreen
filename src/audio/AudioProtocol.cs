using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NewLanVnc.AppShare;

namespace NewLanVnc.Audio
{
    /// <summary>
    /// 远程控制双向音频通道协议（复用 16000 TLS + 密码挑战，SNI = nlv2-audio.local，零额外端口）：
    /// - 下行（受控端主机 → 控制端笔记本）：48kHz / 16-bit / Stereo PCM（20ms = 3840 B）
    /// - 上行（控制端笔记本麦克风 → 受控端主机虚拟麦注入端）：48kHz / 16-bit / Mono PCM（20ms = 1920 B）
    /// </summary>
    internal static class AudioProtocol
    {
        public const ushort Version = 1;
        public const string Sni = "nlv2-audio.local";
        public const byte AgentChannel = 9;

        public const int SampleRate = 48000;
        public const int DownChannels = 2;
        public const int UpChannels = 1;
        public const int BitsPerSample = 16;
        public const int FrameMs = 20;
        public const int FrameSamples = SampleRate * FrameMs / 1000; // 960
        public const int DownFrameBytes = FrameSamples * DownChannels * (BitsPerSample / 8); // 3840
        public const int UpFrameBytes = FrameSamples * UpChannels * (BitsPerSample / 8);     // 1920

        public const int MaxPayloadBytes = 256 * 1024;

        public const byte MsgHello = 0x01;          // 控制端 → 受控端
        public const byte MsgDeviceList = 0x02;     // 受控端 → 控制端（JSON）
        public const byte MsgConfig = 0x03;         // 控制端 → 受控端（JSON）
        public const byte MsgDownPcm = 0x04;        // 受控端 → 控制端（[seq:u32][flags:u8][pcm]）
        public const byte MsgUpPcm = 0x05;          // 控制端 → 受控端（[seq:u32][flags:u8][pcm]）
        public const byte MsgStatus = 0x06;         // 受控端 → 控制端（JSON）
        public const byte MsgRefreshDevices = 0x07; // 控制端 → 受控端
        public const byte MsgPing = 0x08;
        public const byte MsgPong = 0x09;
        public const byte MsgBye = 0x0A;

        public const byte PcmFlagSilence = 0x01;

        public static void WriteFrame(Stream s, byte type, byte[] payload, object writeLock)
        {
            byte[] data = payload ?? new byte[0];
            if (data.Length > MaxPayloadBytes) throw new InvalidDataException("Audio frame too large: " + data.Length);
            byte[] hdr = new byte[5];
            hdr[0] = type;
            int len = data.Length;
            hdr[1] = (byte)(len & 0xFF);
            hdr[2] = (byte)((len >> 8) & 0xFF);
            hdr[3] = (byte)((len >> 16) & 0xFF);
            hdr[4] = (byte)((len >> 24) & 0xFF);

            if (writeLock != null)
            {
                lock (writeLock)
                {
                    s.Write(hdr, 0, 5);
                    if (len > 0) s.Write(data, 0, len);
                    s.Flush();
                }
            }
            else
            {
                s.Write(hdr, 0, 5);
                if (len > 0) s.Write(data, 0, len);
                s.Flush();
            }
        }

        public static bool ReadFrame(Stream s, out byte type, out byte[] payload)
        {
            type = 0;
            payload = null;
            byte[] hdr = new byte[5];
            if (ReadExact(s, hdr, 0, 5) < 5) return false;
            type = hdr[0];
            int len = hdr[1] | (hdr[2] << 8) | (hdr[3] << 16) | (hdr[4] << 24);
            if (len < 0 || len > MaxPayloadBytes) throw new InvalidDataException("Invalid audio frame len: " + len);
            payload = new byte[len];
            if (len > 0 && ReadExact(s, payload, 0, len) < len) return false;
            return true;
        }

        public static int ReadExact(Stream s, byte[] buf, int off, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, off + got, count - got);
                if (n <= 0) return got;
                got += n;
            }
            return got;
        }

        public static byte[] EncodePcmPacket(uint seq, byte flags, byte[] pcm, int offset, int count)
        {
            int bodyLen = (pcm != null && count > 0) ? count : 0;
            byte[] buf = new byte[5 + bodyLen];
            buf[0] = (byte)(seq & 0xFF);
            buf[1] = (byte)((seq >> 8) & 0xFF);
            buf[2] = (byte)((seq >> 16) & 0xFF);
            buf[3] = (byte)((seq >> 24) & 0xFF);
            buf[4] = flags;
            if (bodyLen > 0) Buffer.BlockCopy(pcm, offset, buf, 5, bodyLen);
            return buf;
        }

        public static bool DecodePcmPacket(byte[] data, out uint seq, out byte flags, out int pcmOffset, out int pcmLen)
        {
            seq = 0; flags = 0; pcmOffset = 0; pcmLen = 0;
            if (data == null || data.Length < 5) return false;
            seq = (uint)(data[0] | (data[1] << 8) | (data[2] << 16) | (data[3] << 24));
            flags = data[4];
            pcmOffset = 5;
            pcmLen = data.Length - 5;
            return true;
        }

        /// <summary>计算 16-bit PCM 峰值电平（0~100），用于界面电平条和静音门控。</summary>
        public static int ComputePeakLevel(byte[] pcm16, int offset, int count)
        {
            if (pcm16 == null || count < 2) return 0;
            int maxAbs = 0;
            int end = offset + (count & ~1);
            for (int i = offset; i < end; i += 2)
            {
                short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                int a = s == short.MinValue ? 32767 : (s < 0 ? -s : s);
                if (a > maxAbs) maxAbs = a;
            }
            return (int)Math.Min(100, (maxAbs * 100L) / 32767L);
        }

        /// <summary>按增益比例缩放 16-bit PCM（带饱和限幅，用于外放防回声轻微闪避）。</summary>
        public static void ApplyGainInPlace(byte[] pcm16, int offset, int count, float gain)
        {
            if (pcm16 == null || count < 2 || Math.Abs(gain - 1.0f) < 0.001f) return;
            int end = offset + (count & ~1);
            for (int i = offset; i < end; i += 2)
            {
                short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                int v = (int)Math.Round(s * gain);
                if (v > 32767) v = 32767;
                else if (v < -32768) v = -32768;
                pcm16[i] = (byte)(v & 0xFF);
                pcm16[i + 1] = (byte)((v >> 8) & 0xFF);
            }
        }
    }

    internal sealed class AudioEndpointInfo
    {
        public string Id = "";
        public string Name = "";
        public bool IsDefault;
        public bool IsVirtualCable;

        public Dictionary<string, object> ToMap()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["id"] = Id ?? "";
            d["name"] = Name ?? "";
            d["isDefault"] = IsDefault;
            d["isVirtualCable"] = IsVirtualCable;
            return d;
        }

        public static AudioEndpointInfo FromMap(Dictionary<string, object> d)
        {
            AudioEndpointInfo e = new AudioEndpointInfo();
            if (d == null) return e;
            e.Id = MiniJson.GetString(d, "id", "");
            e.Name = MiniJson.GetString(d, "name", "");
            e.IsDefault = MiniJson.GetBool(d, "isDefault", false);
            e.IsVirtualCable = MiniJson.GetBool(d, "isVirtualCable", false);
            return e;
        }
    }

    /// <summary>虚拟音频设备智能识别、配对建议与防回声自环守卫（纯逻辑，便于单元测试）。</summary>
    internal static class AudioDeviceAdvisor
    {
        static readonly string[] VirtualKeywords = new string[]
        {
            "cable input", "vb-audio", "voicemeeter", "virtual audio",
            "hi-fi cable", "steam streaming", "virtual cable", "line 1 (virtual"
        };

        public static bool IsVirtualCableRenderName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string low = name.ToLowerInvariant();
            for (int i = 0; i < VirtualKeywords.Length; i++)
            {
                if (low.IndexOf(VirtualKeywords[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 为受控端自动推荐「听音抓取端点」与「虚拟麦注入端点」：
        /// 1) 虚拟麦注入端优先选 VB-Cable（CABLE Input）或其他已知虚拟音频线；
        /// 2) 听音抓取端优先选非注入端的系统默认扬声器，天然防止同一条虚拟线自环回声。
        /// </summary>
        public static void ChooseRecommendedDevices(
            List<AudioEndpointInfo> renderDevices,
            out string captureRenderId,
            out string injectRenderId)
        {
            captureRenderId = "";
            injectRenderId = "";
            if (renderDevices == null || renderDevices.Count == 0) return;

            // 1) 找虚拟麦注入端：优先 CABLE Input，其次其他虚拟音频线
            for (int i = 0; i < renderDevices.Count; i++)
            {
                string n = (renderDevices[i].Name ?? "").ToLowerInvariant();
                if (n.IndexOf("cable input", StringComparison.Ordinal) >= 0)
                {
                    injectRenderId = renderDevices[i].Id;
                    break;
                }
            }
            if (string.IsNullOrEmpty(injectRenderId))
            {
                for (int i = 0; i < renderDevices.Count; i++)
                {
                    if (renderDevices[i].IsVirtualCable || IsVirtualCableRenderName(renderDevices[i].Name))
                    {
                        injectRenderId = renderDevices[i].Id;
                        break;
                    }
                }
            }

            // 2) 找听音抓取端：优先选“默认且不等于虚拟麦注入端”的播放设备
            for (int i = 0; i < renderDevices.Count; i++)
            {
                if (renderDevices[i].IsDefault &&
                    !string.Equals(renderDevices[i].Id, injectRenderId, StringComparison.OrdinalIgnoreCase))
                {
                    captureRenderId = renderDevices[i].Id;
                    break;
                }
            }
            // 若默认扬声器恰好是虚拟麦注入端，则选任意另一个非注入端播放设备
            if (string.IsNullOrEmpty(captureRenderId))
            {
                for (int i = 0; i < renderDevices.Count; i++)
                {
                    if (!string.Equals(renderDevices[i].Id, injectRenderId, StringComparison.OrdinalIgnoreCase))
                    {
                        captureRenderId = renderDevices[i].Id;
                        break;
                    }
                }
            }
            // 仅存唯一一个播放设备时退回它（但开启双向时会被防自环守卫拦截并给出清晰提示）
            if (string.IsNullOrEmpty(captureRenderId))
                captureRenderId = renderDevices[0].Id;
        }

        /// <summary>根据虚拟麦注入端名称（如 CABLE Input）匹配受控端上会议软件应选择的麦克风名称（如 CABLE Output）。</summary>
        public static string SuggestMeetingMicName(string injectRenderName, List<AudioEndpointInfo> captureDevices)
        {
            string inj = injectRenderName ?? "";
            string injLow = inj.ToLowerInvariant();
            if (captureDevices != null)
            {
                if (injLow.IndexOf("cable input", StringComparison.Ordinal) >= 0)
                {
                    for (int i = 0; i < captureDevices.Count; i++)
                    {
                        string cn = captureDevices[i].Name ?? "";
                        if (cn.IndexOf("CABLE Output", StringComparison.OrdinalIgnoreCase) >= 0)
                            return cn;
                    }
                }
                if (injLow.IndexOf("voicemeeter", StringComparison.Ordinal) >= 0)
                {
                    for (int i = 0; i < captureDevices.Count; i++)
                    {
                        string cn = captureDevices[i].Name ?? "";
                        if (cn.IndexOf("VoiceMeeter Output", StringComparison.OrdinalIgnoreCase) >= 0)
                            return cn;
                    }
                }
                if (injLow.IndexOf("virtual", StringComparison.Ordinal) >= 0)
                {
                    for (int i = 0; i < captureDevices.Count; i++)
                    {
                        string cn = captureDevices[i].Name ?? "";
                        if (cn.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0)
                            return cn;
                    }
                }
            }
            if (injLow.IndexOf("cable input", StringComparison.Ordinal) >= 0)
                return "CABLE Output (VB-Audio Virtual Cable)";
            return string.IsNullOrEmpty(inj) ? "" : ("与「" + inj + "」配对的虚拟麦克风");
        }

        /// <summary>校验双向同时开启时是否存在同端点回声死循环风险。</summary>
        public static bool IsSelfLoopConflict(bool downlink, bool uplink, string captureRenderId, string injectRenderId)
        {
            if (!downlink || !uplink) return false;
            if (string.IsNullOrEmpty(captureRenderId) || string.IsNullOrEmpty(injectRenderId)) return false;
            return string.Equals(captureRenderId, injectRenderId, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 线程安全、零分配抗抖动 PCM 环形缓冲区：
    /// - 起步缓冲达到 prebufferBytes 后开始出声，吸收初始网络抖动；
    /// - 队列积压超过 maxLatencyBytes 时丢弃最旧帧（对齐到 blockAlign），防止会议声音延迟越积越大；
    /// - 短暂欠载时自动补零静音，绝不重复旧样点产生爆音。
    /// </summary>
    internal sealed class PcmRingBuffer
    {
        readonly object lk = new object();
        readonly byte[] ring;
        readonly int blockAlign;
        readonly int prebufferBytes;
        readonly int maxLatencyBytes;
        int readPos;
        int writePos;
        int count;
        bool primed;

        public PcmRingBuffer(int capacityBytes, int alignBytes, int prebuffer, int maxLatency)
        {
            blockAlign = Math.Max(2, alignBytes);
            int cap = AlignDown(Math.Max(blockAlign * 64, capacityBytes), blockAlign);
            ring = new byte[cap];
            prebufferBytes = AlignDown(Math.Max(0, Math.Min(cap / 2, prebuffer)), blockAlign);
            maxLatencyBytes = AlignDown(Math.Max(prebufferBytes + blockAlign * 4, Math.Min(cap, maxLatency)), blockAlign);
        }

        public int BufferedBytes { get { lock (lk) return count; } }

        public void Clear()
        {
            lock (lk)
            {
                readPos = 0;
                writePos = 0;
                count = 0;
                primed = false;
            }
        }

        public void Write(byte[] data, int offset, int length)
        {
            if (data == null || length <= 0) return;
            int n = AlignDown(length, blockAlign);
            if (n <= 0) return;
            lock (lk)
            {
                if (n >= ring.Length)
                {
                    offset += n - ring.Length;
                    n = ring.Length;
                    readPos = 0;
                    writePos = 0;
                    count = 0;
                }

                // 若总积压将超过低延迟上限，丢弃最旧样本追回目标延迟（对齐帧边界）
                int targetMax = Math.Min(ring.Length, maxLatencyBytes);
                if (count + n > targetMax)
                {
                    int keep = AlignDown(Math.Max(prebufferBytes, targetMax / 2), blockAlign);
                    int desiredTotal = Math.Max(n, keep);
                    int drop = (count + n) - desiredTotal;
                    if (drop > count) drop = count;
                    drop = AlignDown(drop, blockAlign);
                    if (drop > 0)
                    {
                        readPos = (readPos + drop) % ring.Length;
                        count -= drop;
                    }
                }

                int first = Math.Min(n, ring.Length - writePos);
                Buffer.BlockCopy(data, offset, ring, writePos, first);
                if (n > first)
                    Buffer.BlockCopy(data, offset + first, ring, 0, n - first);
                writePos = (writePos + n) % ring.Length;
                count += n;
                if (!primed && count >= prebufferBytes)
                    primed = true;
            }
        }

        /// <summary>向目标缓冲读取指定字节；若尚未起播或欠载，剩余部分自动填充静音零值，返回实际取自队列的字节数。</summary>
        public int Read(byte[] dest, int offset, int length)
        {
            if (dest == null || length <= 0) return 0;
            int aligned = AlignDown(length, blockAlign);
            int copied = 0;
            lock (lk)
            {
                if (primed && count > 0)
                {
                    copied = Math.Min(aligned, count);
                    int first = Math.Min(copied, ring.Length - readPos);
                    Buffer.BlockCopy(ring, readPos, dest, offset, first);
                    if (copied > first)
                        Buffer.BlockCopy(ring, 0, dest, offset + first, copied - first);
                    readPos = (readPos + copied) % ring.Length;
                    count -= copied;
                    if (count == 0) primed = false;
                }
            }
            if (copied < length)
                Array.Clear(dest, offset + copied, length - copied);
            return copied;
        }

        static int AlignDown(int v, int align)
        {
            return (v / align) * align;
        }
    }
}
