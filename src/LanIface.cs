// PC 쪽 USB-LAN 어댑터 고르기 — 보드마다 PC 어댑터가 따로 있으면 어댑터가 모두 169.254/16 자동 주소를 받아,
// Windows 는 경로 메트릭이 가장 낮은 어댑터 하나로만 보낸다(그 뒤의 보드만 닿음).
//   허브는 보드 IP 에 닿는 어댑터를 ICMP(소스 주소 지정 IcmpSendEcho2Ex)로 찾고, 그 어댑터 주소에 바인딩해 ping·FTP 를 한다.
//   Windows 는 strong host 송신이라 소스 주소가 나가는 어댑터를 정한다(2026-12-09 실측, 관리자 권한 없이). 경로표는 바꾸지 않는다.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace UartHub
{
    /// <summary>PC 어댑터 하나(IPv4 169.254/16 주소가 있는 것).</summary>
    public sealed class PcIf
    {
        public string Name, Desc, Mac, Ip;
        public int Index = -1;

        /// <summary>lan.pc_iface 의 값. mac 은 소문자 aa:bb:… (WSL ip link 와 같은 형식).</summary>
        public JObj ToJson() => new JObj().Set("name", Name).Set("mac", Mac).Set("ip", Ip);

        public bool Same(PcIf o) => o != null && string.Equals(Mac, o.Mac, StringComparison.OrdinalIgnoreCase) && Ip == o.Ip;

        public override string ToString() => Name + " " + Mac + " " + Ip;
    }

    public static class PcNet
    {
        /// <summary>IPv4 169.254.0.0/16 인가(PC 쪽 주소 — 수동 주소도 있으므로 /16 전체).</summary>
        public static bool IsLinkLocal(string ip)
            => IPAddress.TryParse(ip ?? "", out var a) && a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is byte[] b && b[0] == 169 && b[1] == 254;

        /// <summary>MAC 바이트 → 소문자 aa:bb:cc:dd:ee:ff. 없으면 null.</summary>
        public static string MacText(byte[] b)
            => b == null || b.Length == 0 ? null : string.Join(":", b.Select(x => x.ToString("x2", CultureInfo.InvariantCulture)));

        /// <summary>후보 어댑터: 올라가 있고(Up) 루프백·터널이 아니며 IPv4 169.254 주소가 있는 것(중복·무효·확인 중 주소 제외). ifIndex 순.</summary>
        public static List<PcIf> Candidates()
        {
            var r = new List<PcIf>();
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (Exception) { return r; }
            foreach (var n in all)
            {
                try
                {
                    if (n.OperationalStatus != OperationalStatus.Up) continue;
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    var p = n.GetIPProperties();
                    var a = p.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && IsLinkLocal(u.Address.ToString()) && Usable(u));
                    if (a == null) continue;
                    int idx = -1;
                    try { idx = p.GetIPv4Properties()?.Index ?? -1; } catch (Exception) { }
                    r.Add(new PcIf { Name = n.Name, Desc = n.Description, Mac = MacText(n.GetPhysicalAddress()?.GetAddressBytes()), Ip = a.Address.ToString(), Index = idx });
                }
                catch (Exception) { }
            }
            return r.OrderBy(x => x.Index).ToList();
        }

        static bool Usable(UnicastIPAddressInformation u)
        {
            try
            {
                var s = u.DuplicateAddressDetectionState;
                return s != DuplicateAddressDetectionState.Duplicate && s != DuplicateAddressDetectionState.Invalid && s != DuplicateAddressDetectionState.Tentative;
            }
            catch (Exception) { return true; }
        }

        /// <summary>보드에 닿는 어댑터: prefMac(지난번에 닿은 어댑터) 먼저, 나머지는 목록 순서. tried = 시도한 순서. 없으면 null.</summary>
        public static PcIf Find(IReadOnlyList<PcIf> cands, string prefMac, Func<PcIf, bool> reach, out List<PcIf> tried)
        {
            tried = new List<PcIf>();
            if (cands == null || cands.Count == 0) return null;
            bool Pref(PcIf x) => prefMac != null && string.Equals(x.Mac, prefMac, StringComparison.OrdinalIgnoreCase);
            foreach (var c in cands.Where(Pref).Concat(cands.Where(x => !Pref(x))))
            {
                tried.Add(c);
                if (reach(c)) return c;
            }
            return null;
        }

        /// <summary>ICMP echo 한 번. src 가 있으면 그 주소에서(그 어댑터로 나감, IcmpSendEcho2Ex), 없으면 경로표대로(Ping).</summary>
        public static bool Echo(string src, string dst, int ms)
        {
            if (string.IsNullOrEmpty(src))
            {
                try { using var p = new Ping(); return p.Send(dst, ms).Status == IPStatus.Success; }
                catch (Exception) { return false; }
            }
            if (!IPAddress.TryParse(src, out var s) || !IPAddress.TryParse(dst ?? "", out var d)
                || s.AddressFamily != AddressFamily.InterNetwork || d.AddressFamily != AddressFamily.InterNetwork) return false;
            IntPtr h;
            try { h = IcmpCreateFile(); }
            catch (Exception) { return false; }
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            try
            {
                var req = new byte[32];
                for (int i = 0; i < req.Length; i++) req[i] = (byte)('a' + i % 23);
                var rep = new byte[256];   // ICMP_ECHO_REPLY(x64 40B) + 데이터 32B + 8B + IO_STATUS_BLOCK 16B 이상
                uint n = IcmpSendEcho2Ex(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, Addr(s), Addr(d), req, (ushort)req.Length, IntPtr.Zero, rep, (uint)rep.Length, (uint)Math.Max(1, ms));
                return n > 0 && BitConverter.ToUInt32(rep, 4) == 0 && BitConverter.ToUInt32(rep, 0) == Addr(d);   // Status == IP_SUCCESS, 답한 주소 == 보드
            }
            catch (Exception) { return false; }
            finally { try { IcmpCloseHandle(h); } catch (Exception) { } }
        }

        /// <summary>src 가 있으면 그 주소에 바인딩한 TcpClient(없으면 보통). 그 주소가 이제 PC 에 없으면 SocketException.</summary>
        public static TcpClient Tcp(string src)
        {
            if (string.IsNullOrEmpty(src)) return new TcpClient();
            var ep = new IPEndPoint(IPAddress.Parse(src), 0);
            var t = new TcpClient(AddressFamily.InterNetwork);
            try { t.Client.Bind(ep); return t; }
            catch { t.Dispose(); throw; }   // 바인딩 실패(그 어댑터 주소가 이제 없음)면 소켓을 바로 닫는다
        }

        static uint Addr(IPAddress a) => BitConverter.ToUInt32(a.GetAddressBytes(), 0);   // 네트워크 바이트 순서 그대로(IPAddr)

        [DllImport("iphlpapi.dll", SetLastError = true)] static extern IntPtr IcmpCreateFile();
        [DllImport("iphlpapi.dll", SetLastError = true)] static extern bool IcmpCloseHandle(IntPtr h);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint IcmpSendEcho2Ex(IntPtr h, IntPtr ev, IntPtr apc, IntPtr ctx, uint src, uint dst, byte[] data, ushort size, IntPtr opt, byte[] reply, uint replySize, uint timeout);
    }
}
