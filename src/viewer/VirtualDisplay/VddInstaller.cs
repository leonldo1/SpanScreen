using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>
    /// 用 SetupAPI 安装/移除 root-enumerated 的 MttVDD 设备，不依赖 devcon.exe。
    /// 必须在管理员进程中调用（由控制端通过 UAC 启动的 helper 执行）。
    /// </summary>
    internal static class VddInstaller
    {
        static Guid DisplayClassGuid =
            new Guid("4D36E968-E325-11CE-BFC1-08002BE10318");

        const uint DIGCF_PRESENT = 0x00000002;
        const uint DIGCF_ALLCLASSES = 0x00000004;
        const uint SPDRP_HARDWAREID = 0x00000001;
        const uint DIF_REGISTERDEVICE = 0x00000019;
        const uint DIF_REMOVE = 0x00000005;
        const uint DIF_PROPERTYCHANGE = 0x00000012;
        // setupapi.h: DICS_ENABLE=1, DICS_DISABLE=2, DICS_PROPCHANGE=3。
        // 写成 2 会把设备停用而不是重启。
        const uint DICS_ENABLE = 0x00000001;
        const uint DICS_PROPCHANGE = 0x00000003;
        const uint DICS_FLAG_GLOBAL = 0x00000001;
        const string VddDeviceInstanceId = @"ROOT\MTTVDD\0000";

        [StructLayout(LayoutKind.Sequential)]
        struct SP_CLASSINSTALL_HEADER
        {
            public uint cbSize;
            public uint InstallFunction;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_PROPCHANGE_PARAMS
        {
            public SP_CLASSINSTALL_HEADER ClassInstallHeader;
            public uint StateChange;
            public uint Scope;
            public uint HwProfile;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid ClassGuid;
            public int DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiCreateDeviceInfo(IntPtr deviceInfoSet, string deviceName,
            ref Guid classGuid, string deviceDescription, IntPtr hwndParent, uint creationFlags,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiSetDeviceRegistryProperty(IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData, uint property, byte[] propertyBuffer,
            uint propertyBufferSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiSetClassInstallParams(IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData, ref SP_PROPCHANGE_PARAMS classInstallParams,
            uint classInstallParamsSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator,
            IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData, uint property, out uint propertyRegDataType,
            byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwndParent,
            string hardwareId, string infPath, uint flags, out bool rebootRequired);

        public static bool IsAdmin
        {
            get
            {
                try
                {
                    using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    {
                        WindowsPrincipal p = new WindowsPrincipal(id);
                        return p.IsInRole(WindowsBuiltInRole.Administrator);
                    }
                }
                catch (Exception) { return false; }
            }
        }

        public static bool Install(out bool rebootRequired, out string error)
        {
            rebootRequired = false;
            error = "";
            if (!IsAdmin) { error = "需要管理员权限"; return false; }
            System.Collections.Generic.List<System.IO.FileStream> driverLocks = null;
            try
            {
                string infPath;
                VddPackage.EnsureElevatedLocked(out infPath, out driverLocks);
                VddSettings.WriteDefaultsIfMissing();
                // DN-08: 仅依据精确的 Root\MttVDD 硬件 ID 判断驱动是否已存在，不再受第三方虚拟屏干扰
                if (VddController.IsDevicePresent())
                    return true;
                if (!CreateRootDevice(out error)) return false;
                bool reboot;
                if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, VddPackage.HardwareId,
                    infPath, 0, out reboot))
                {
                    error = "安装驱动失败: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    bool ignoredReboot;
                    string ignoredErr;
                    Remove(out ignoredReboot, out ignoredErr);
                    return false;
                }
                rebootRequired = reboot;
                Log.Write("vdd driver installed reboot=" + reboot);
                // 设备节点/显示枚举可能滞后，给 SetupAPI 一点时间。
                for (int i = 0; i < 30; i++)
                {
                    if (VddController.IsDevicePresent()) return true;
                    System.Threading.Thread.Sleep(300);
                }
                error = reboot
                    ? "驱动已安装，需要重启主机后才能启用虚拟屏"
                    : "驱动已安装，但虚拟显示设备未出现，请重启主机后再试";
                return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
            finally
            {
                if (driverLocks != null)
                {
                    foreach (System.IO.FileStream fs in driverLocks)
                    {
                        try { fs.Dispose(); } catch (Exception) { }
                    }
                }
            }
        }

        /// <summary>
        /// 重写安全模式集并重启 VDD 设备，让驱动重新读取 XML（例如新增分辨率后）。
        /// 需要在管理员进程中调用；不删除设备，不改变驱动绑定。
        /// </summary>
        public static bool Reload(out string error)
        {
            error = "";
            if (!IsAdmin) { error = "需要管理员权限"; return false; }
            try
            {
                VddSettings.WriteDefaultsIfMissing();
                IntPtr set = SetupDiGetClassDevs(ref DisplayClassGuid, IntPtr.Zero, IntPtr.Zero,
                    DIGCF_PRESENT | DIGCF_ALLCLASSES);
                if (set == IntPtr.Zero || set == new IntPtr(-1))
                {
                    error = "枚举显示设备失败: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    return false;
                }
                bool found = false;
                try
                {
                    SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
                    data.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                    for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                    {
                        if (!HasHardwareId(set, ref data)) continue;
                        found = true;
                        // 先确保设备处于启用状态：设备被停用时，PROPCHANGE 会“成功”
                        // 但不会把它带起来；启用后再重启才会重新读取 XML。
                        bool en = SetDeviceState(set, ref data, DICS_ENABLE);
                        Log.Write("vdd reload: enable=" + en);
                        System.Threading.Thread.Sleep(600);
                        if (!SetDeviceState(set, ref data, DICS_PROPCHANGE))
                        {
                            error = "重启显示设备失败: " +
                                new Win32Exception(Marshal.GetLastWin32Error()).Message;
                            return false;
                        }
                        break;
                    }
                }
                finally { SetupDiDestroyDeviceInfoList(set); }
                if (!found) { error = "未找到虚拟显示设备"; return false; }
                Log.Write("vdd reload: settings rewritten, device restart requested");
                // 设备重启异步，等它重新枚举；驱动在 EvtDeviceAdd 时重新读取 XML。
                for (int i = 0; i < 40; i++)
                {
                    if (VddController.FindVddDevice() != null) return true;
                    System.Threading.Thread.Sleep(250);
                }
                error = "设备已重启，但虚拟显示设备未重新出现";
                return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        static bool SetDeviceState(IntPtr set, ref SP_DEVINFO_DATA data, uint state)
        {
            SP_PROPCHANGE_PARAMS p = new SP_PROPCHANGE_PARAMS();
            p.ClassInstallHeader.cbSize =
                (uint)Marshal.SizeOf(typeof(SP_CLASSINSTALL_HEADER));
            p.ClassInstallHeader.InstallFunction = DIF_PROPERTYCHANGE;
            p.StateChange = state;
            p.Scope = DICS_FLAG_GLOBAL;
            p.HwProfile = 0;
            if (!SetupDiSetClassInstallParams(set, ref data, ref p,
                (uint)Marshal.SizeOf(typeof(SP_PROPCHANGE_PARAMS))))
                return false;
            return SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref data);
        }

        static bool CreateRootDevice(out string error)
        {
            error = "";
            IntPtr set = SetupDiCreateDeviceInfoList(ref DisplayClassGuid, IntPtr.Zero);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
            {
                error = "SetupDiCreateDeviceInfoList: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            try
            {
                SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
                data.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                if (!SetupDiCreateDeviceInfo(set, VddDeviceInstanceId, ref DisplayClassGuid,
                    "Virtual Display Driver", IntPtr.Zero, 0, ref data))
                {
                    error = "SetupDiCreateDeviceInfo: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    return false;
                }
                byte[] hw = Encoding.Unicode.GetBytes(VddPackage.HardwareId + "\0\0");
                if (!SetupDiSetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID,
                    hw, (uint)hw.Length))
                {
                    error = "SetupDiSetDeviceRegistryProperty: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    return false;
                }
                if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref data))
                {
                    error = "DIF_REGISTERDEVICE: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    return false;
                }
                return true;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        public static bool Remove(out bool rebootRequired, out string error)
        {
            rebootRequired = false;
            error = "";
            if (!IsAdmin) { error = "需要管理员权限"; return false; }
            bool removed = false;
            IntPtr set = SetupDiGetClassDevs(ref DisplayClassGuid, IntPtr.Zero, IntPtr.Zero,
                DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) { error = "枚举显示设备失败"; return false; }
            try
            {
                SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
                data.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    if (!HasHardwareId(set, ref data)) continue;
                    if (SetupDiCallClassInstaller(DIF_REMOVE, set, ref data))
                    {
                        removed = true;
                        // 设备删除后 devnode 会变化，重新枚举从 0 开始
                        i = uint.MaxValue;
                    }
                    else
                    {
                        error = "DIF_REMOVE: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            Log.Write("vdd driver remove=" + removed);
            return removed;
        }

        static bool HasHardwareId(IntPtr set, ref SP_DEVINFO_DATA data)
        {
            uint type, need;
            byte[] buf = new byte[1024];
            if (!SetupDiGetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID, out type,
                buf, (uint)buf.Length, out need)) return false;
            string text = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(need, (uint)buf.Length));
            foreach (string id in text.Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                if (id.Equals(VddPackage.HardwareId, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }
}
