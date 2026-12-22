using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>
    /// 用 Windows CCD API 重新挂载被 ChangeDisplaySettingsEx detach 的 IddCx 显示。
    /// ChangeDisplaySettingsEx 对已从拓扑移除的间接显示会返回 -1，只有 SetDisplayConfig 能挂回。
    /// </summary>
    internal static class DisplayConfigApi
    {
        // wingdi.h: QDC_ALL_PATHS=0x1，QDC_ONLY_ACTIVE_PATHS=0x2。写成 0x2 会只返回
        // 活动路径，未活动的虚拟屏路径永远找不到（曾误判为“驱动没有挂载”）。
        // 不用 QDC_VIRTUAL_MODE_AWARE：它会让路径的 modeInfoIdx 变成 INVALID，
        // 回写时如果没有对应的虚拟模式数组，SetDisplayConfig 直接返回 87。
        const uint QDC_ALL_PATHS = 0x00000001;
        const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
        const uint SDC_APPLY = 0x00000080;
        const uint SDC_ALLOW_CHANGES = 0x00000400;
        const uint SDC_SAVE_TO_DATABASE = 0x00000200;
        const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
        const uint DISPLAYCONFIG_PATH_MODE_IDX_INVALID = 0xFFFFFFFF;
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
        // 未公开 CCD 类型（Windows 显示设置自己使用；Win10 19045 实测可用）：
        // GET=-3 读 min/cur/max 相对档位；SET=-4 写 scaleRel。不是 wingdi.h 的公开枚举。
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE = unchecked((uint)-3);
        const uint DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE = unchecked((uint)-4);

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RATIONAL { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        struct PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PATH_INFO
        {
            public PATH_SOURCE_INFO sourceInfo;
            public PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        // 必须显式声明全部 64 字节字段。只声明前 16 字节时，
        // StructureToPtr/PtrToStructure 会把后 48 字节清零/丢弃，SetDisplayConfig 返回 err=87。
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        struct MODE_INFO
        {
            public uint infoType;
            public uint id;
            public LUID adapterId;
            public uint r0;
            public uint r1;
            public uint r2;
            public uint r3;
            public uint r4;
            public uint r5;
            public uint r6;
            public uint r7;
            public uint r8;
            public uint r9;
            public uint r10;
            public uint r11;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DEVICE_INFO_HEADER
        {
            public uint type;
            public uint size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct TARGET_DEVICE_NAME
        {
            public DEVICE_INFO_HEADER header;
            public uint flags;
            public uint outputTechnology;
            public ushort edidManufactureId;
            public ushort edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
        }

        // 0x20：header(20) + min/cur/max(12)。相对档位，0 = 推荐缩放。
        [StructLayout(LayoutKind.Sequential)]
        struct DPI_SCALE_GET
        {
            public DEVICE_INFO_HEADER header;
            public int minScaleRel;
            public int curScaleRel;
            public int maxScaleRel;
        }

        // 0x18：header(20) + scaleRel(4)。
        [StructLayout(LayoutKind.Sequential)]
        struct DPI_SCALE_SET
        {
            public DEVICE_INFO_HEADER header;
            public int scaleRel;
        }

        [DllImport("user32.dll")]
        static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements,
            out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
            [Out] PATH_INFO[] pathArray, ref uint numModeInfoArrayElements,
            [Out] MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        static extern int SetDisplayConfig(uint numPathArrayElements,
            [In] PATH_INFO[] pathArray, uint numModeInfoArrayElements,
            [In] MODE_INFO[] modeInfoArray, uint flags);

        [DllImport("user32.dll")]
        static extern int DisplayConfigGetDeviceInfo(ref TARGET_DEVICE_NAME deviceName);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        static extern int GetDpiScale(ref DPI_SCALE_GET info);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")]
        static extern int SetDpiScale(ref DPI_SCALE_SET info);

        [StructLayout(LayoutKind.Sequential)]
        struct SavedPath
        {
            public uint SourceLuidLow;
            public int SourceLuidHigh;
            public uint SourceId;
            public uint TargetLuidLow;
            public int TargetLuidHigh;
            public uint TargetId;
            public uint OutputTechnology;
            public uint SourceModeIdx;
            public uint TargetModeIdx;
            public byte[] SourceMode;
            public byte[] TargetMode;
        }

        static string SnapshotPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", "vdd_path.bin");
            }
        }

        static bool IsVddName(string s)
        {
            // DN-08: 仅精确匹配 MttVDD 专属标识，避免误伤 Parsec/Sunshine/Spacedesk 等第三方虚拟屏
            if (string.IsNullOrEmpty(s)) return false;
            return s.Contains("mttvdd") || s.Contains("mtt1337") || s.Contains("vdd by mtt");
        }

        static byte[] ModeBytes(MODE_INFO mode)
        {
            int size = Marshal.SizeOf(typeof(MODE_INFO));
            byte[] b = new byte[size];
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(mode, p, false);
                Marshal.Copy(p, b, 0, size);
            }
            finally { Marshal.FreeHGlobal(p); }
            return b;
        }

        static MODE_INFO ModeFromBytes(byte[] b)
        {
            if (b == null || b.Length < Marshal.SizeOf(typeof(MODE_INFO)))
                return new MODE_INFO();
            IntPtr p = Marshal.AllocHGlobal(b.Length);
            try
            {
                Marshal.Copy(b, 0, p, b.Length);
                return (MODE_INFO)Marshal.PtrToStructure(p, typeof(MODE_INFO));
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public static void CaptureVddPath()
        {
            try
            {
                uint pathCount, modeCount;
                if (GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out pathCount, out modeCount) != 0)
                    return;
                PATH_INFO[] paths = new PATH_INFO[pathCount];
                MODE_INFO[] modes = new MODE_INFO[modeCount];
                if (QueryDisplayConfig(QDC_ALL_PATHS, ref pathCount, paths, ref modeCount, modes,
                    IntPtr.Zero) != 0) return;
                for (int i = 0; i < pathCount; i++)
                {
                    TARGET_DEVICE_NAME name = new TARGET_DEVICE_NAME();
                    name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                    name.header.size = (uint)Marshal.SizeOf(typeof(TARGET_DEVICE_NAME));
                    name.header.adapterId = paths[i].targetInfo.adapterId;
                    name.header.id = paths[i].targetInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref name) != 0) continue;
                    string all = (name.monitorFriendlyDeviceName + "|" + name.monitorDevicePath)
                        .ToLowerInvariant();
                    if (!IsVddName(all)) continue;
                    // 只抓活动路径：历史/幽灵 MTT1337 路径的 modeInfoIdx 可能无效，
                    // 存下来的零模式在冷启动回填时没有意义。
                    if ((paths[i].flags & DISPLAYCONFIG_PATH_ACTIVE) == 0) continue;
                    SavedPath s = new SavedPath();
                    s.SourceLuidLow = paths[i].sourceInfo.adapterId.LowPart;
                    s.SourceLuidHigh = paths[i].sourceInfo.adapterId.HighPart;
                    s.SourceId = paths[i].sourceInfo.id;
                    s.TargetLuidLow = paths[i].targetInfo.adapterId.LowPart;
                    s.TargetLuidHigh = paths[i].targetInfo.adapterId.HighPart;
                    s.TargetId = paths[i].targetInfo.id;
                    s.OutputTechnology = paths[i].targetInfo.outputTechnology;
                    s.SourceModeIdx = paths[i].sourceInfo.modeInfoIdx;
                    s.TargetModeIdx = paths[i].targetInfo.modeInfoIdx;
                    s.SourceMode = ModeBytes(s.SourceModeIdx < modeCount ? modes[s.SourceModeIdx] : new MODE_INFO());
                    s.TargetMode = ModeBytes(s.TargetModeIdx < modeCount ? modes[s.TargetModeIdx] : new MODE_INFO());
                    Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath));
                    using (BinaryWriter w = new BinaryWriter(File.Create(SnapshotPath)))
                    {
                        w.Write(s.SourceLuidLow); w.Write(s.SourceLuidHigh); w.Write(s.SourceId);
                        w.Write(s.TargetLuidLow); w.Write(s.TargetLuidHigh); w.Write(s.TargetId);
                        w.Write(s.OutputTechnology);
                        w.Write(s.SourceModeIdx); w.Write(s.TargetModeIdx);
                        // 必须用 Write(byte[],int,int)：Write(byte[]) 会先写 7 位长度前缀，
                        // 与 ReadBytes(64) 不对称，回读时整个模式结构会错位。
                        w.Write(s.SourceMode, 0, s.SourceMode.Length);
                        w.Write(s.TargetMode, 0, s.TargetMode.Length);
                    }
                    Log.Write("ccd path captured target=" + s.TargetId +
                        " srcMode=" + s.SourceModeIdx + " tgtMode=" + s.TargetModeIdx);
                    return;
                }
                Log.Write("ccd capture: vdd path not found");
            }
            catch (Exception e) { Log.Write("ccd capture: " + e.Message); }
        }

        static bool TryLoadSaved(out SavedPath s)
        {
            s = new SavedPath();
            try
            {
                if (!File.Exists(SnapshotPath)) return false;
                using (BinaryReader r = new BinaryReader(File.OpenRead(SnapshotPath)))
                {
                    s.SourceLuidLow = r.ReadUInt32(); s.SourceLuidHigh = r.ReadInt32();
                    s.SourceId = r.ReadUInt32(); s.TargetLuidLow = r.ReadUInt32();
                    s.TargetLuidHigh = r.ReadInt32(); s.TargetId = r.ReadUInt32();
                    s.OutputTechnology = r.ReadUInt32();
                    s.SourceModeIdx = r.ReadUInt32(); s.TargetModeIdx = r.ReadUInt32();
                    s.SourceMode = r.ReadBytes(64);
                    s.TargetMode = r.ReadBytes(64);
                }
                return s.SourceMode.Length == 64 && s.TargetMode.Length == 64;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 把 VDD 显示器缩放自动设成与笔记本一致（未公开 CCD GET -3 / SET -4）。
        /// 只改虚拟屏这个 source，不影响物理屏；失败返回 false，由调用方回退逻辑分辨率。
        /// </summary>
        public static bool SetVddDpiPercent(int percent)
        {
            try
            {
                if (percent <= 0) return false;
                uint pathCount, modeCount;
                if (GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out pathCount, out modeCount) != 0)
                    return false;
                PATH_INFO[] paths = new PATH_INFO[pathCount];
                MODE_INFO[] modes = new MODE_INFO[modeCount];
                if (QueryDisplayConfig(QDC_ALL_PATHS, ref pathCount, paths, ref modeCount, modes,
                    IntPtr.Zero) != 0) return false;

                int idx = -1;
                for (int i = 0; i < pathCount; i++)
                {
                    TARGET_DEVICE_NAME name = new TARGET_DEVICE_NAME();
                    name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                    name.header.size = (uint)Marshal.SizeOf(typeof(TARGET_DEVICE_NAME));
                    name.header.adapterId = paths[i].targetInfo.adapterId;
                    name.header.id = paths[i].targetInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref name) != 0) continue;
                    string all = ((name.monitorFriendlyDeviceName ?? "") + "|" +
                        (name.monitorDevicePath ?? "")).ToLowerInvariant();
                    if (!IsVddName(all)) continue;
                    idx = i;
                    if ((paths[i].flags & DISPLAYCONFIG_PATH_ACTIVE) != 0) break;
                }
                if (idx < 0) { Log.Write("ccd dpi: vdd path not found"); return false; }

                DPI_SCALE_GET g = new DPI_SCALE_GET();
                g.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE;
                g.header.size = (uint)Marshal.SizeOf(typeof(DPI_SCALE_GET));
                g.header.adapterId = paths[idx].sourceInfo.adapterId;
                g.header.id = paths[idx].sourceInfo.id;
                int rc = GetDpiScale(ref g);
                if (rc != 0)
                {
                    Log.Write("ccd dpi get rc=" + rc);
                    return false;
                }

                // Windows 缩放档位表；scaleRel 是相对推荐值的步进（0=推荐）。
                int[] vals = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };
                int recIdx = Math.Abs(g.minScaleRel);
                int targetIdx = 0, best = int.MaxValue;
                for (int i = 0; i < vals.Length; i++)
                {
                    int d = Math.Abs(vals[i] - percent);
                    if (d < best) { best = d; targetIdx = i; }
                }
                // 当前档位按“推荐档 + curScaleRel”换算，不能只比较 curScaleRel：
                // 800×600 时 min/max/cur 全为 0，200% 的 targetRel=4 会被夹成 0，
                // 旧代码误判成“already”并返回 true，实际没发 SET，随后回退 1080×720。
                int curIdx = recIdx + g.curScaleRel;
                if (curIdx < 0) curIdx = 0;
                if (curIdx >= vals.Length) curIdx = vals.Length - 1;
                int curPercent = vals[curIdx];
                int targetRel = targetIdx - recIdx;
                if (Math.Abs(curPercent - percent) <= 10)
                {
                    Log.Write("ccd dpi already percent=" + percent + " cur=" + curPercent +
                        " rel=" + targetRel);
                    return true;
                }
                if (targetRel < g.minScaleRel || targetRel > g.maxScaleRel)
                {
                    Log.Write(string.Format(
                        "ccd dpi cannot percent={0} targetRel={1} (min={2} cur={3} max={4})",
                        percent, targetRel, g.minScaleRel, g.curScaleRel, g.maxScaleRel));
                    return false;
                }
                int rel = targetRel;

                DPI_SCALE_SET s = new DPI_SCALE_SET();
                s.header.type = DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE;
                s.header.size = (uint)Marshal.SizeOf(typeof(DPI_SCALE_SET));
                s.header.adapterId = paths[idx].sourceInfo.adapterId;
                s.header.id = paths[idx].sourceInfo.id;
                s.scaleRel = rel;
                rc = SetDpiScale(ref s);
                Log.Write(string.Format(
                    "ccd dpi set percent={0} rel={1} (min={2} cur={3} max={4}) rc={5}",
                    percent, rel, g.minScaleRel, g.curScaleRel, g.maxScaleRel, rc));
                return rc == 0;
            }
            catch (Exception e)
            {
                Log.Write("ccd dpi: " + e.Message);
                return false;
            }
        }

        public static bool ReattachVdd()
        {
            try
            {
                uint pathCount, modeCount;
                int err = GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out pathCount, out modeCount);
                if (err != 0) { Log.Write("ccd sizes err=" + err); return false; }
                PATH_INFO[] paths = new PATH_INFO[pathCount];
                MODE_INFO[] modes = new MODE_INFO[modeCount];
                err = QueryDisplayConfig(QDC_ALL_PATHS, ref pathCount, paths, ref modeCount, modes,
                    IntPtr.Zero);
                if (err != 0) { Log.Write("ccd query err=" + err); return false; }

                int vddIdx = -1;
                string vddFriendly = "";
                string vddDevPath = "";
                uint vddFlags = 0;
                uint vddTarget = 0;
                int nameErrors = 0;
                for (int i = 0; i < pathCount; i++)
                {
                    TARGET_DEVICE_NAME name = new TARGET_DEVICE_NAME();
                    name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                    name.header.size = (uint)Marshal.SizeOf(typeof(TARGET_DEVICE_NAME));
                    name.header.adapterId = paths[i].targetInfo.adapterId;
                    name.header.id = paths[i].targetInfo.id;
                    int de = DisplayConfigGetDeviceInfo(ref name);
                    if (de != 0)
                    {
                        // 200+ 条历史路径里偶有失效项，只统计数量，避免刷屏。
                        nameErrors++;
                        continue;
                    }
                    string friendly = name.monitorFriendlyDeviceName ?? "";
                    string devPath = name.monitorDevicePath ?? "";
                    string all = (friendly + "|" + devPath).ToLowerInvariant();
                    if (!IsVddName(all)) continue;
                    if ((paths[i].flags & DISPLAYCONFIG_PATH_ACTIVE) != 0)
                    {
                        Log.Write(string.Format(
                            "ccd paths={0} nameErr={1} vddIdx={2} active=1 target={3} friendly=[{4}]",
                            pathCount, nameErrors, i, paths[i].targetInfo.id, friendly));
                        return true;
                    }
                    if (vddIdx < 0)
                    {
                        vddIdx = i;
                        vddFriendly = friendly;
                        vddDevPath = devPath;
                        vddFlags = paths[i].flags;
                        vddTarget = paths[i].targetInfo.id;
                    }
                }
                Log.Write(string.Format(
                    "ccd paths={0} nameErr={1} vddIdx={2} target={3} flags={4} friendly=[{5}] dev=[{6}]",
                    pathCount, nameErrors, vddIdx, vddTarget, vddFlags, vddFriendly, vddDevPath));

                // 只回写“当前活动路径 + 虚拟屏路径”，不要把 200 多条历史/幽灵路径
                // 一起交给 SetDisplayConfig，否则容易踩到失效路径和无效模式索引。
                List<PATH_INFO> work = new List<PATH_INFO>();
                for (int i = 0; i < pathCount; i++)
                {
                    if (i == vddIdx) continue;
                    if ((paths[i].flags & DISPLAYCONFIG_PATH_ACTIVE) != 0) work.Add(paths[i]);
                }

                int fallbackVddIdx = -1;
                int fallbackSrcIdx = 0;
                if (vddIdx >= 0)
                {
                    PATH_INFO p = paths[vddIdx];
                    p.flags |= DISPLAYCONFIG_PATH_ACTIVE;
                    p.sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    p.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    p.targetInfo.targetAvailable = 1;
                    p.targetInfo.statusFlags = 0;
                    p.sourceInfo.statusFlags = 0;
                    work.Add(p);
                    Log.Write("ccd vdd path found, reattaching idx=" + vddIdx + " friendly=" + vddFriendly);
                }
                else
                {
                    SavedPath saved;
                    if (!TryLoadSaved(out saved))
                    {
                        Log.Write("ccd vdd path not found and no snapshot");
                        return false;
                    }
                    PATH_INFO p = new PATH_INFO();
                    p.sourceInfo.adapterId.LowPart = saved.SourceLuidLow;
                    p.sourceInfo.adapterId.HighPart = saved.SourceLuidHigh;
                    p.sourceInfo.id = saved.SourceId;
                    p.targetInfo.adapterId.LowPart = saved.TargetLuidLow;
                    p.targetInfo.adapterId.HighPart = saved.TargetLuidHigh;
                    p.targetInfo.id = saved.TargetId;
                    p.targetInfo.outputTechnology = saved.OutputTechnology;
                    p.sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    p.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    p.targetInfo.targetAvailable = 1;
                    p.flags = DISPLAYCONFIG_PATH_ACTIVE;
                    // 自动选模式失败时才回退到快照里捕获的模式；把它们追加到 modes 末尾，
                    // 不影响活动路径原有的 modeInfoIdx。
                    int srcIdx = (int)modeCount;
                    Array.Resize(ref modes, (int)modeCount + 2);
                    modes[srcIdx] = ModeFromBytes(saved.SourceMode);
                    modes[srcIdx + 1] = ModeFromBytes(saved.TargetMode);
                    modeCount += 2;
                    work.Add(p);
                    fallbackVddIdx = work.Count - 1;
                    fallbackSrcIdx = srcIdx;
                    Log.Write("ccd saved vdd path appended target=" + saved.TargetId +
                        " modes=" + srcIdx + "," + (srcIdx + 1));
                }

                uint flags = SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                             SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE;
                err = SetDisplayConfig((uint)work.Count, work.ToArray(), 0, null, flags);
                Log.Write("ccd reattach paths=" + work.Count + " modes=auto err=" + err);
                if (err != 0)
                {
                    PATH_INFO[] withModes = work.ToArray();
                    if (fallbackVddIdx >= 0)
                    {
                        withModes[fallbackVddIdx].sourceInfo.modeInfoIdx = (uint)fallbackSrcIdx;
                        withModes[fallbackVddIdx].targetInfo.modeInfoIdx = (uint)(fallbackSrcIdx + 1);
                    }
                    // 活动路径的 modeInfoIdx 指向 modes 里的有效项；虚拟屏保持 INVALID，
                    // 由 SDC_ALLOW_CHANGES 选一个可用模式（本机实测 0,null 会因这些索引返回 87）。
                    err = SetDisplayConfig((uint)work.Count, withModes, modeCount, modes, flags);
                    Log.Write("ccd reattach fallback modes=" + modeCount + " err=" + err);
                }
                return err == 0;
            }
            catch (Exception e)
            {
                Log.Write("ccd reattach: " + e.Message);
                return false;
            }
        }
    }
}
