using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace NewLanVnc
{
    internal sealed class IpInfo
    {
        public string Ip;
        public string Name;
    }

    internal static class NetInfo
    {
        static readonly string[] VirtualHints = { "virtual", "vmware", "hyper-v", "vethernet", "loopback", "tap", "vpn", "bluetooth", "teredo", "isatap" };

        public static List<IpInfo> ListIpv4()
        {
            List<IpInfo> found = new List<IpInfo>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(ua.Address)) continue;
                        found.Add(new IpInfo { Ip = ua.Address.ToString(), Name = nic.Name });
                    }
                }
            }
            catch (NetworkInformationException) { }
            return found.OrderBy(x => IsVirtual(x.Name) ? 1 : 0).ToList();
        }

        static bool IsVirtual(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            foreach (string h in VirtualHints) if (n.Contains(h)) return true;
            return false;
        }

        public static int? PortOwnerPid(int port)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint size = 0;
                NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint r = NativeMethods.GetExtendedTcpTable(buf, ref size, false, 2, 5, 0);
                    if (r == 122) continue;
                    if (r != 0) return null;
                    int n = Marshal.ReadInt32(buf);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr row = IntPtr.Add(buf, 4 + i * 24);
                        int state = Marshal.ReadInt32(row, 0);
                        int lport = Marshal.ReadInt32(row, 8);
                        int pid = Marshal.ReadInt32(row, 20);
                        int portN = ((lport & 0xFF) << 8) | ((lport >> 8) & 0xFF);
                        if (state == 2 && portN == port) return pid;
                    }
                    return null;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }

        public static int CountEstablished(int port)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint size = 0;
                NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint r = NativeMethods.GetExtendedTcpTable(buf, ref size, false, 2, 5, 0);
                    if (r == 122) continue;
                    if (r != 0) return 0;
                    int n = Marshal.ReadInt32(buf);
                    int count = 0;
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr row = IntPtr.Add(buf, 4 + i * 24);
                        int state = Marshal.ReadInt32(row, 0);
                        int lport = Marshal.ReadInt32(row, 8);
                        int portN = ((lport & 0xFF) << 8) | ((lport >> 8) & 0xFF);
                        if (state == 5 && portN == port) count++;
                    }
                    return count;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return 0;
        }

        /// <summary>首个已建立连接的远端地址（用于工作台显示「来自 x.x.x.x」）。</summary>
        public static string FirstEstablishedRemote(int port)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint size = 0;
                NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint r = NativeMethods.GetExtendedTcpTable(buf, ref size, false, 2, 5, 0);
                    if (r == 122) continue;
                    if (r != 0) return null;
                    int n = Marshal.ReadInt32(buf);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr row = IntPtr.Add(buf, 4 + i * 24);
                        int state = Marshal.ReadInt32(row, 0);
                        int lport = Marshal.ReadInt32(row, 8);
                        int portN = ((lport & 0xFF) << 8) | ((lport >> 8) & 0xFF);
                        if (state != 5 || portN != port) continue;
                        int raw = Marshal.ReadInt32(row, 12);
                        byte[] ip = new byte[]
                        {
                            (byte)raw, (byte)(raw >> 8), (byte)(raw >> 16), (byte)(raw >> 24)
                        };
                        IPAddress addr = new IPAddress(ip);
                        if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any)) continue;
                        return addr.ToString();
                    }
                    return null;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }

        public static string ProcessImagePath(int pid)
        {
            IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                uint size = 1024;
                if (NativeMethods.QueryFullProcessImageNameW(h, 0, sb, ref size)) return sb.ToString();
                return null;
            }
            finally { NativeMethods.CloseHandle(h); }
        }

        public static bool WaitListen(int port, double timeoutSec, Func<bool> hasExited)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(timeoutSec);
            while (DateTime.UtcNow < end)
            {
                if (hasExited != null && hasExited()) return false;
                try
                {
                    using (TcpClient c = new TcpClient())
                    {
                        IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, port, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(300))
                        {
                            c.EndConnect(ar);
                            return true;
                        }
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                Thread.Sleep(200);
            }
            return false;
        }

        public static bool WaitPortFree(int port, double timeoutSec)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(timeoutSec);
            while (DateTime.UtcNow < end)
            {
                if (PortOwnerPid(port) == null) return true;
                Thread.Sleep(200);
            }
            return false;
        }
    }
}