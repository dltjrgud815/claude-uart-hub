// USB-LAN 직결 통로(`/connect-board COMx`): 보드 USB 포트에 USB-LAN 어댑터를 꽂고 랜선으로 PC 와 잇는 구성.
//
//   LanManager(코어): lan 이 켜진 케이블마다 2초 주기로 본다. 올라가 있으면 Windows 에서 보드 IP 로 ping(15초마다, 두 번 연속 실패면 끊김)
//   — 콘솔에서 재부팅(부팅 표시)을 보면 ping 을 기다리지 않고 바로 끊김으로 본다.
//   내려가 있으면 그 보드의 프롬프트에 올리기 스크립트(제품 프로필 usb_lan 규칙으로 채움)를 run 으로 보낸다 — 사람 우선 규칙 그대로(Arbiter),
//   .log 태그 '[hub-lan]'. 재부팅하면 보드 설정이 사라지므로 다시 올린다(보드·SD 에 남는 것 없음).
//   보드 서비스는 FTP 하나(보드 링크로컬 IP 에만, 전용 포트 LanPlan.FtpPort, inbox 로 chroot). telnet 은 띄우지 않는다.
//   올라갔는지는 TCP 연결이 아니라 FTP 로그인까지 본다 — 이미지에 따라 inetd 가 다른 ftpd(로그인 필요)를 21 에 띄워 두기 때문.
//   에이징 세션 중에는 자동으로 올리지 않는다(cables.<id>.lan.during_aging 으로 켬).
//   스크립트 종료코드: 0 올라감(UH_LAN_OK <ip> <Mbps>) · 20 부팅 직후라 기다림(UH_LAN_WAIT <초>) · 10 외부 5V 있음(PC USB 케이블?) — 켜지 않음
//                      · 11 어댑터 안 잡힘 · 12 같은 IP 가 이미 있음 · 13 ifconfig 실패 · 14 링크 없음(랜선·PC 어댑터).
//   PC 어댑터가 보드마다 따로 있으면(모두 169.254/16) 보드 IP 에 닿는 어댑터를 찾아(LanIface.cs PcNet) 그 주소로 바인딩해 ping·FTP 확인을 하고
//   lan.pc_iface 로 알린다 — CLI(uart fw 의 FTP)·WSL(uart netif)이 같은 어댑터를 쓴다.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UartHub
{
    /// <summary>LAN 통로의 순수 계산(시험에서 직접 부른다).</summary>
    public static class LanPlan
    {
        public const string OkMark = "UH_LAN_OK", WaitMark = "UH_LAN_WAIT", DownMark = "UH_LAN_DOWN";
        /// <summary>Arbiter 의 run 상한(이스케이프 뒤 900B)보다 조금 작게.</summary>
        public const int MaxScriptBytes = 880;
        /// <summary>보드 FTP 포트. 21 을 쓰지 않는다 — SDK 이미지는 inetd 가 0.0.0.0:21 에 로그인이 필요한 ftpd 를 띄워 두어
        /// 허브 ftpd 가 그 포트를 잡지 못하고, 21 로 붙으면 그쪽 ftpd 에 닿는다(2026-12-01 실보드).</summary>
        public const int FtpPort = 2121;
        /// <summary>허브 ftpd(-A) 로그인. 비밀번호를 물으면 아무 값이나 받는다.</summary>
        public const string FtpUser = "anonymous", FtpPass = "uarthub";

        /// <summary>보드 IP: 설정값(169.254.x.y) 또는 auto = 169.254.70.&lt;포트-7000&gt;(7001~7254), 그 밖의 포트는 169.254.71.&lt;(포트-1)%254+1&gt;.</summary>
        public static string BoardIp(int port, string cfgIp)
        {
            if (!string.IsNullOrEmpty(cfgIp) && cfgIp != "auto") return Config.IsLinkLocalHost(cfgIp) ? cfgIp : null;
            if (port <= 0) return null;
            int n = port - 7000;
            return n >= 1 && n <= 254 ? "169.254.70." + n.ToString(CultureInfo.InvariantCulture)
                                      : "169.254.71." + ((port - 1) % 254 + 1).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>올리기 스크립트(한 줄, run 으로 보냄). 이미 올라가 있으면 아무것도 바꾸지 않고 OK.</summary>
        public static string UpScript(ProductProfile.UsbLanRule r, string ip)
        {
            string off = string.IsNullOrWhiteSpace(r.PowerOff) ? ":" : r.PowerOff, chk = string.IsNullOrWhiteSpace(r.ExtVbusCheck) ? "true" : r.ExtVbusCheck;
            // f = 5V 끄기, e = 인터페이스 있음, c = 링크 있음, x <조건> <초> = 조건이 될 때까지 기다리기, w = 링크 10초(없으면 14).
            // 같은 조각을 두 번 쓰지 않아 run 상한(900B) 안에 든다.
            return "u=$(cut -d. -f1 /proc/uptime);[ $u -lt " + r.MinUptimeS + " ]&&{ echo " + WaitMark + " $((" + r.MinUptimeS + "-u));exit 20;};"
                 + "I=" + r.Iface + ";E=/sys/class/net/$I;A=" + ip + ";B=" + r.Inbox + ";"
                 + "f(){ " + off + ";};e(){ [ -e $E ];};c(){ [ \"$(cat $E/carrier)\" = 1 ];};x(){ n=0;until $1||[ $n -ge $2 ];do sleep 1;n=$((n+1));done;};w(){ x c 10;c||exit 14;};"
                 + "if ! e;then f;sleep 1;" + chk + "||exit 10;t=0;while [ $t -lt 3 ];do t=$((t+1));" + r.PowerOn
                 + ";x e 20;e&&break;f;sleep 2;done;e||exit 11;fi;"
                 + "ifconfig $I|grep -q \"addr:$A \"||{ ifconfig $I up;w;arping -D -q -c 2 -I $I $A||exit 12;ifconfig $I $A netmask 255.255.0.0 up||exit 13;};w;"
                 + "mkdir -p $B;netstat -ltn|grep -q \"$A:" + FtpPort + " \"||(tcpsvd -E $A " + FtpPort + " ftpd -w -A $B >/dev/null 2>&1 &);"   // 표준 입력은 run 의 sh -c 가 이미 /dev/null
                 + "echo " + OkMark + " $A $(cat $E/speed)";
        }

        /// <summary>내리기: FTP 끄기 → 인터페이스 내리기 → 5V 끄기(power_off 가 없으면 끄지 않음).</summary>
        public static string DownScript(ProductProfile.UsbLanRule r)
            => "killall tcpsvd 2>/dev/null;ifconfig " + r.Iface + " down 2>/dev/null;" + (string.IsNullOrWhiteSpace(r.PowerOff) ? ":" : r.PowerOff) + ";echo " + DownMark;

        /// <summary>run 의 sh -c '…' 봉인 뒤 길이(작은따옴표 이스케이프)가 상한 안인가.</summary>
        public static bool FitsRun(string script) => System.Text.Encoding.UTF8.GetByteCount(script.Replace("'", "'\\''")) <= MaxScriptBytes;

        /// <summary>FTP 확인 결과: 로그인됨 · TCP 연결 안 됨 · 연결은 되지만 로그인 안 됨(다른 ftpd·ftpd 가 곧 끊음·시간 초과).</summary>
        public enum FtpProbe { Ok, NoConnect, NoLogin }

        /// <summary>허브 ftpd 에 로그인이 되는가(220 → USER → 230, 또는 331 → PASS → 230). ms = 연결부터 로그인까지 전체 한도.
        /// src = PC 어댑터 주소(그 어댑터로 나감, null 이면 경로표대로). 그 주소에 바인딩하지 못하면 NoConnect.</summary>
        public static FtpProbe FtpCheck(string host, int port, int ms, string src = null)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var t = PcNet.Tcp(src);
                try { if (!t.ConnectAsync(host, port).Wait(ms) || !t.Connected) return FtpProbe.NoConnect; }
                catch (Exception) { return FtpProbe.NoConnect; }
                try
                {
                    var ns = t.GetStream();
                    using var rd = new System.IO.StreamReader(ns, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
                    int Left() { int r = ms - (int)sw.ElapsedMilliseconds; if (r <= 0) throw new System.IO.IOException("FTP: deadline"); return r; }
                    string Read() { t.ReceiveTimeout = Left(); return rd.ReadLine(); }
                    void Send(string cmd) { t.SendTimeout = Left(); var b = System.Text.Encoding.ASCII.GetBytes(cmd + "\r\n"); ns.Write(b, 0, b.Length); }
                    if (FtpPut.Code(FtpPut.ReadReply(Read)) != 220) return FtpProbe.NoLogin;
                    Send("USER " + FtpUser);
                    int code = FtpPut.Code(FtpPut.ReadReply(Read));
                    if (code == 331) { Send("PASS " + FtpPass); code = FtpPut.Code(FtpPut.ReadReply(Read)); }
                    if (code != 230) return FtpProbe.NoLogin;
                    try { t.SendTimeout = 500; var q = System.Text.Encoding.ASCII.GetBytes("QUIT\r\n"); ns.Write(q, 0, q.Length); } catch (Exception) { }
                    return FtpProbe.Ok;
                }
                catch (Exception) { return FtpProbe.NoLogin; }
            }
            catch (Exception) { return FtpProbe.NoConnect; }
        }

        /// <summary>FtpCheck 가 Ok 인가.</summary>
        public static bool FtpLoginOk(string host, int port, int ms) => FtpCheck(host, port, ms) == FtpProbe.Ok;

        public sealed class Outcome
        {
            public string State;     // up · wait · failed
            public string Error;     // ext_vbus · no_iface · ip_in_use · ifconfig · no_carrier · rc_<n>
            public int WaitS;
            public long Mbps = -1;
        }

        /// <summary>올리기 스크립트의 rc·출력 해석.</summary>
        public static Outcome Interpret(long rc, IEnumerable<string> lines)
        {
            var ls = (lines ?? Enumerable.Empty<string>()).Select(x => (x ?? "").Trim()).ToList();
            if (rc == 0)
            {
                var ok = ls.LastOrDefault(x => x.StartsWith(OkMark + " ", StringComparison.Ordinal));
                if (ok == null) return new Outcome { State = "failed", Error = "no_ok_mark" };
                var f = ok.Split(' ');
                long mb = f.Length >= 3 && long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : -1;
                return new Outcome { State = "up", Mbps = mb };
            }
            if (rc == 20)
            {
                var w = ls.LastOrDefault(x => x.StartsWith(WaitMark + " ", StringComparison.Ordinal));
                int s = w != null && int.TryParse(w.Substring(WaitMark.Length + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x2) ? x2 : 10;
                return new Outcome { State = "wait", WaitS = Math.Max(1, Math.Min(600, s)) };
            }
            string e = rc switch { 10 => "ext_vbus", 11 => "no_iface", 12 => "ip_in_use", 13 => "ifconfig", 14 => "no_carrier", _ => "rc_" + rc.ToString(CultureInfo.InvariantCulture) };
            return new Outcome { State = "failed", Error = e };
        }

        /// <summary>실패 뒤 다음 시도까지(초): 외부 5V·IP 겹침은 5분, 그 밖은 30·60·120·300·600초.</summary>
        public static int BackoffS(string error, int fails)
        {
            if (error == "ext_vbus" || error == "ip_in_use") return 300;
            int[] steps = { 30, 60, 120, 300, 600 };
            return steps[Math.Max(0, Math.Min(steps.Length - 1, fails - 1))];
        }

        public static string ErrorText(string e) => e switch
        {
            "ext_vbus" => L.T("외부 5V 가 있음(보드 USB 가 PC 에 USB 케이블로 꽂혀 있을 수 있음) — 5V 를 켜지 않음", "External 5V present (the board USB may be cabled to a PC) — 5V not turned on"),
            "no_iface" => L.T("USB-LAN 어댑터가 잡히지 않음(5V 를 3번 켜 봄)", "USB-LAN adapter not detected (5V turned on 3 times)"),
            "ip_in_use" => L.T("같은 IP 를 이미 다른 기기가 씀", "Another device already uses the IP"),
            "ifconfig" => L.T("주소 지정 실패", "Assigning the address failed"),
            "no_carrier" => L.T("링크 없음(랜선·PC 쪽 어댑터 확인)", "No link (check the LAN cable and the PC-side adapter)"),
            "ping" => L.T("ping 응답 없음", "No ping reply"),
            "reboot" => L.T("보드 재부팅(콘솔의 부팅 표시)", "Board rebooted (boot marker on the console)"),
            "pc_unreachable" => L.T("보드는 올라갔지만 PC 의 어느 169.254 어댑터에서도 닿지 않음(PC 쪽 어댑터·랜선 확인 — 시도한 어댑터는 pc_tried)",
                                    "The board is up but no 169.254 adapter on the PC reaches it (check the PC-side adapter and cable — adapters tried: pc_tried)"),
            "ftp_login" => L.T("PC 에서 보드 FTP 포트(" + FtpPort + ")에 닿지만 로그인이 안 됨(보드에 ftpd 가 없거나 다른 프로그램이 그 포트를 씀)", "The PC reaches the board FTP port (" + FtpPort + ") but cannot log in (no ftpd on the board, or another program uses the port)"),
            "ftp_connect" => L.T("PC 어댑터(pc_iface)로 보드에 닿지만(ping) FTP 포트(" + FtpPort + ")가 연결을 받지 않음(보드 ftpd 가 안 떴거나 막힘)",
                                 "The PC adapter (pc_iface) reaches the board (ping) but the FTP port (" + FtpPort + ") does not accept connections (the board ftpd is not running or is blocked)"),
            "no_rule" => L.T("이 보드에 맞는 usb_lan 규칙이 없음(제품 프로필)", "No usb_lan rule matches this board (product profile)"),
            "bad_ip" => L.T("보드 IP 를 정하지 못함(cables.<id>.lan.ip)", "Could not decide the board IP (cables.<id>.lan.ip)"),
            "too_long" => L.T("올리기 스크립트가 run 길이 상한을 넘음(프로필 명령을 줄일 것)", "The bring-up script exceeds the run length limit (shorten the profile commands)"),
            "console_busy" => L.T("콘솔을 쓰지 못함(사람 입력·부팅 중) — 잠시 뒤 다시", "Console not available (human input or booting) — retrying shortly"),
            _ => e,
        };
    }

    /// <summary>LAN 통로 상태 관리(코어 서비스). 스레드: 2초 타이머 + 케이블별 작업 하나(Task).</summary>
    public sealed class LanManager : IDisposable
    {
        sealed class St
        {
            public string State = "off", Ip, Error, Board;
            public long SinceMs, NextTryMs, LastPingMs = long.MinValue, Mbps = -1;
            public long SilentAttachPos = -1, SilentTriedMs = long.MinValue;   // 출력 없는 보드에 올리기를 보낸 attach(AttachRxPos)·시각 — 같은 attach 에선 10분에 한 번만
            public int Fails, PingFails, BootMark = -1;   // BootMark = 올라갈 때의 부팅 표시 수(PromptTracker BootMatches) — 달라지면 재부팅
            public volatile bool Busy;
            public DateTime? UpAt;
            public PcIf PcIf;               // 보드에 닿는 PC 어댑터(이번 확인) — up·ftp_login 일 때 lan.pc_iface
            public string PrefMac;          // 지난번에 닿은 어댑터(다음 찾기에서 먼저 봄 — 지우지 않음)
            public List<PcIf> Tried;        // pc_unreachable 일 때 시도한 어댑터(lan.pc_tried)
        }

        readonly Hub hub;
        readonly object l = new object();
        readonly Dictionary<string, St> map = new Dictionary<string, St>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, bool> overrideOn = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        Timer timer;
        volatile bool stopped;
        const int TickMs = 2000, PingEveryMs = 15000, RunTimeoutS = 120;

        public LanManager(Hub hub) { this.hub = hub; }

        public void Start() { if (timer == null) timer = new Timer(_ => Tick(), null, TickMs, TickMs); }
        public void Stop() { stopped = true; timer?.Dispose(); timer = null; }
        public void Dispose() => Stop();

        long Now => hub.Clock.MonoMs;

        /// <summary>이 케이블의 lan 사용 여부: 실행 중 설정(cable lan·lan up/down) &gt; config.json.</summary>
        public bool Enabled(Cable c)
        {
            lock (l) if (overrideOn.TryGetValue(c.Id, out bool on)) return on;
            return hub.Config.CableFor(c.Id).Lan?.Enabled ?? false;
        }

        /// <summary>cable lan &lt;id&gt; on|off 와 lan up·down 이 부른다(실행 중에만 — 저장은 부르는 쪽).</summary>
        public void SetEnabled(string cableId, bool on)
        {
            lock (l)
            {
                overrideOn[cableId] = on;
                if (map.TryGetValue(cableId, out var st) && on && st.State != "up") { st.Fails = 0; st.NextTryMs = 0; }
            }
        }

        St Get(Cable c)
        {
            lock (l)
            {
                if (!map.TryGetValue(c.Id, out var st)) map[c.Id] = st = new St { SinceMs = Now };
                return st;
            }
        }

        void Set(Cable c, St st, string state, string error = null, bool mark = true)
        {
            string old;
            lock (l)
            {
                old = st.State + "|" + st.Error; st.State = state; st.Error = error; st.SinceMs = Now;
                if (state != "up" && state != "failed") { st.PcIf = null; st.Tried = null; }   // 어댑터는 이번 확인 결과만 알린다(PrefMac 은 남김)
            }
            if (!mark || old == state + "|" + error) return;
            string msg = state == "up" ? "lan up " + st.Ip + (st.Mbps > 0 ? " " + st.Mbps + "Mbps" : "") + " (ftp" + (st.PcIf != null ? ", " + st.PcIf.Name : "") + ")"
                       : state == "failed" ? "lan failed " + error + " — " + LanPlan.ErrorText(error)
                       : state == "lost" ? "lan lost " + st.Ip + " (" + (error ?? "ping") + ")"
                       : state == "off" ? "lan off" : null;
            if (msg == null) return;
            c.PostEvent("*** " + msg + " ***");
            hub.Log.Write("lan " + c.Id + " " + msg);
        }

        // ------------------------------------------------------------------ 주기 처리
        void Tick()
        {
            if (stopped) return;
            try
            {
                foreach (var c in hub.Cables.Snapshot())
                {
                    if (!c.IsAttached || c.TcpPort <= 0) continue;
                    bool en = Enabled(c);
                    St st;
                    lock (l)
                    {
                        if (!map.TryGetValue(c.Id, out st) && !en) continue;
                    }
                    st = Get(c);
                    if (st.Busy) continue;
                    if (!en) { if (st.State != "off") Set(c, st, "off"); continue; }
                    string board = c.Board ?? hub.Tracker(c)?.Snapshot().Board;
                    st.Board = board;
                    var rule = ProductProfile.Current.UsbLanFor(board);
                    if (rule == null) { Set(c, st, "failed", "no_rule"); continue; }
                    string ip = LanPlan.BoardIp(c.TcpPort, hub.Config.CableFor(c.Id).Lan?.Ip);
                    if (ip == null) { Set(c, st, "failed", "bad_ip"); continue; }
                    st.Ip = ip;
                    long now = Now;
                    if (st.State == "up")
                    {
                        int boots = hub.Tracker(c)?.Snapshot().BootMatches ?? -1;
                        if (st.BootMark >= 0 && boots >= 0 && boots != st.BootMark)
                        {
                            // 재부팅하면 보드의 주소·FTP 가 사라진다 — ping 두 번(30초)을 기다리지 않는다
                            Set(c, st, "lost", "reboot");
                            st.Fails = 0; st.PingFails = 0; st.NextTryMs = now + 5000;
                            continue;
                        }
                        if (st.LastPingMs != long.MinValue && now - st.LastPingMs < PingEveryMs) continue;
                        st.LastPingMs = now;
                        st.Busy = true;
                        Task.Run(() => PingCheck(c, st));
                        continue;
                    }
                    if (now < st.NextTryMs) continue;
                    var cc = hub.Config.CableFor(c.Id);
                    if (hub.Control.Sessions.Get(c.TcpPort) != null && !(cc.Lan?.DuringAging ?? false))
                    {
                        Set(c, st, "skipped_aging", null, false);
                        st.NextTryMs = now + 60000;
                        continue;
                    }
                    // 올리기 run 을 보내지 않고 15초 뒤 다시 보는 경우 — 보내면 게이트에서 2분 기다리다 '!!! [hub-lan] dropped' 줄만 콘솔 로그에 쌓인다:
                    //  · 사람이 쓰는 중(입력·화면 모드)
                    //  · 연결 뒤 보드 출력이 0바이트인데 이 attach 에서 이미 한 번 보냈음(10분 안) — 첫 번째는 보낸다: 큐의 요청이 자동 깨우기(Arbiter.AutoNudge)로
                    //    조용히 프롬프트에 있는 보드를 깨운다(그래도 0바이트면 꺼졌거나 배선 문제 — 10분에 한 번만 다시).
                    // 부팅 중·상태 모름(출력 있음)은 그대로 보낸다 — 같은 자동 깨우기가 재부팅 뒤 프롬프트를 깨운다
                    var psn = hub.Tracker(c)?.Snapshot();
                    bool silent = ControlServer.NoOutput(c);
                    bool silentTried = silent && st.SilentAttachPos == c.AttachRxPos && st.SilentTriedMs != long.MinValue && now - st.SilentTriedMs < 600000;
                    if (silentTried || (psn != null && (psn.State == PromptState.HumanTyping || psn.State == PromptState.Fullscreen)))
                    {
                        if (st.State != "lost" && st.State != "failed" && (st.State != "waiting" || st.Error != "console_busy")) Set(c, st, "waiting", "console_busy", false);   // lost·failed 는 이유를 그대로 둔다
                        st.NextTryMs = now + 15000;
                        continue;
                    }
                    if (silent) { st.SilentAttachPos = c.AttachRxPos; st.SilentTriedMs = now; }
                    string script = LanPlan.UpScript(rule, ip);
                    if (!LanPlan.FitsRun(script)) { Set(c, st, "failed", "too_long"); st.NextTryMs = now + 600000; continue; }
                    st.Busy = true;
                    if (st.State != "lost" && st.State != "failed") Set(c, st, "starting", null, false);
                    Task.Run(() => BringUp(c, st, script));
                }
            }
            catch (Exception e) { hub.Log.Write("lan tick error: " + e.GetType().Name + ": " + e.Message); }
        }

        void PingCheck(Cable c, St st)
        {
            try
            {
                string src = st.PcIf?.Ip;   // 찾아 둔 어댑터로(없으면 경로표대로)
                bool ok = PcNet.Echo(src, st.Ip, 1500) || PcNet.Echo(src, st.Ip, 1500);
                if (!ok && FindIface(st, out _) is PcIf f) { SetIface(c, st, f); ok = true; }   // 옮겨 꽂았거나 어댑터 주소가 바뀜 — 후보 전체에서 다시 찾는다
                if (ok) { st.PingFails = 0; return; }
                if (++st.PingFails >= 2) { Set(c, st, "lost", "ping"); st.NextTryMs = Now; st.Fails = 0; st.PingFails = 0; }
            }
            catch (Exception e) { hub.Log.Write("lan ping error " + c.Id + ": " + e.Message); }
            finally { st.Busy = false; }
        }

        /// <summary>보드 IP 에 닿는 PC 어댑터(ICMP, 지난번 어댑터 먼저). 169.254 어댑터가 없거나 아무 어댑터도 닿지 않으면 null.</summary>
        static PcIf FindIface(St st, out List<PcIf> tried)
            => PcNet.Find(PcNet.Candidates(), st.PrefMac, i => PcNet.Echo(i.Ip, st.Ip, 700), out tried);

        void SetIface(Cable c, St st, PcIf f)
        {
            bool changed = !f.Same(st.PcIf);
            st.PcIf = f; st.PrefMac = f.Mac;
            if (changed) hub.Log.Write("lan " + c.Id + " pc_iface " + f);
        }

        /// <summary>올리기 run 하나. 결과에 따라 up·wait·failed 와 다음 시도 시각.</summary>
        void BringUp(Cable c, St st, string script)
        {
            try
            {
                var (status, rc, outLines) = RunOnBoard(c, script, RunTimeoutS);
                long now = Now;
                if (status != "ok")
                {
                    // 사람 입력·부팅 중·재부팅 등 — 보드는 바뀌지 않았거나 알 수 없다. 15초 뒤 다시(실패 횟수는 늘리지 않음)
                    st.NextTryMs = now + 15000;
                    if (st.State == "starting") Set(c, st, "waiting", "console_busy", false);
                    return;
                }
                var o = LanPlan.Interpret(rc, outLines);
                st.Tried = null;
                if (o.State != "up") st.PcIf = null;
                if (o.State == "wait") { st.NextTryMs = now + o.WaitS * 1000L; Set(c, st, "waiting", "boot_uptime", false); return; }
                if (o.State == "up")
                {
                    // 막 주소를 받은 직후에는 Windows 쪽이 아직 못 닿을 수 있다(실측: 첫 확인 실패, 30초 뒤 성공) — 15초까지 다시 본다.
                    // 매번 보드에 닿는 PC 어댑터를 찾아(ICMP) 그 주소로 바인딩해 확인한다 — 못 찾으면 경로표대로(ICMP 를 막은 보드·169.254 어댑터가 없는 PC)
                    bool reach = false, tcpOnly = false;
                    PcIf via = null;
                    List<PcIf> tried = null;
                    var tw = Stopwatch.StartNew();
                    while (!stopped)
                    {
                        via = FindIface(st, out tried);
                        var probe = LanPlan.FtpCheck(st.Ip, LanPlan.FtpPort, 3000, via?.Ip);
                        if (probe == LanPlan.FtpProbe.Ok) { reach = true; break; }
                        tcpOnly = probe == LanPlan.FtpProbe.NoLogin;
                        if (tw.ElapsedMilliseconds >= 15000) break;
                        Thread.Sleep(1000);
                    }
                    if (via != null) SetIface(c, st, via);
                    else { st.PcIf = null; if (!reach) st.Tried = tried; }
                    if (reach)
                    {
                        st.Mbps = o.Mbps; st.Fails = 0; st.PingFails = 0; st.LastPingMs = Now; st.UpAt = hub.Clock.Now;
                        st.BootMark = hub.Tracker(c)?.Snapshot().BootMatches ?? -1;
                        Set(c, st, "up");
                        return;
                    }
                    o.Error = tcpOnly ? "ftp_login" : via != null ? "ftp_connect" : "pc_unreachable";   // ftp_connect = 어댑터는 ping 으로 닿지만 FTP 포트가 안 받음
                }
                st.Fails++;
                st.NextTryMs = Now + LanPlan.BackoffS(o.Error, st.Fails) * 1000L;
                Set(c, st, "failed", o.Error);
            }
            catch (Exception e) { hub.Log.Write("lan bring-up error " + c.Id + ": " + e.GetType().Name + ": " + e.Message); st.NextTryMs = Now + 60000; }
            finally { st.Busy = false; }
        }

        /// <summary>보드에 run 하나(사람 우선 규칙 그대로). (status, rc, 커널 줄을 뺀 출력).</summary>
        (string, long, List<string>) RunOnBoard(Cable c, string cmd, int timeoutS)
        {
            var r = new TxRequest { Kind = TxKind.Run, Gate = TxGate.Prompt, Cmd = cmd, TimeoutS = timeoutS, LogTag = "hub-lan" };
            var sub = hub.Arbiter.Submit(c, r, out _);
            if (!sub.Wait((timeoutS + 15) * 1000)) { sub.Cancel(); return ("timeout", -1, new List<string>()); }
            var res = sub.Result?.ToString();
            if (res == null) return ("hub_down", -1, new List<string>());
            using var d = JsonDocument.Parse(res);
            var e = d.RootElement;
            string status = e.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "?";
            long rc = e.TryGetProperty("rc", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetInt64() : -1;
            var kern = new HashSet<int>();
            if (e.TryGetProperty("kernel", out var k) && k.ValueKind == JsonValueKind.Array) foreach (var i in k.EnumerateArray()) if (i.ValueKind == JsonValueKind.Number) kern.Add(i.GetInt32());
            var lines = new List<string>();
            if (e.TryGetProperty("out", out var ol) && ol.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var ln in ol.EnumerateArray()) { if (!kern.Contains(i) && ln.ValueKind == JsonValueKind.String) lines.Add(ln.GetString()); i++; }
            }
            return (status, rc, lines);
        }

        // ------------------------------------------------------------------ 명령(ControlServer)
        /// <summary>lan &lt;c&gt; up: 이번 허브 실행 동안 켜고 바로 시도(저장은 /connect-board COMx).</summary>
        public void Up(Cable c)
        {
            SetEnabled(c.Id, true);
            var st = Get(c);
            lock (l) { st.Fails = 0; st.NextTryMs = 0; if (st.State == "up") st.LastPingMs = long.MinValue; }
        }

        /// <summary>lan &lt;c&gt; down: 끄고(이번 실행 동안) 보드에서 FTP·인터페이스·5V 를 내린다. (status, rc).</summary>
        public (string, long) Down(Cable c)
        {
            SetEnabled(c.Id, false);
            var st = Get(c);
            var rule = ProductProfile.Current.UsbLanFor(c.Board ?? hub.Tracker(c)?.Snapshot().Board);
            if (rule == null) { Set(c, st, "off"); return ("ok", 0); }
            for (int i = 0; i < 50 && st.Busy; i++) Thread.Sleep(200);
            var (status, rc, _) = RunOnBoard(c, LanPlan.DownScript(rule), 60);
            Set(c, st, "off");
            return (status, rc);
        }

        /// <summary>ls·status 의 lan 필드(가벼운 값만). lan 을 안 쓰고 상태도 없으면 null.</summary>
        public JObj Brief(Cable c)
        {
            bool en = Enabled(c);
            St st;
            lock (l) map.TryGetValue(c.Id, out st);
            if (!en && st == null) return null;
            var o = new JObj().Set("enabled", en).Set("state", st?.State ?? "pending");
            if (st?.Ip != null) o.Set("ip", st.Ip);
            // 보드에 닿는 PC 어댑터(이번 확인). ip 뒤에 둔다 — 래퍼(uart netif)는 lan 안의 첫 "ip" 를 보드 IP 로 읽는다
            if (st != null && (st.State == "up" || st.State == "failed"))
            {
                var pi = st.PcIf;
                var tr = st.Tried;
                if (pi != null) o.Set("pc_iface", pi.ToJson());
                else if (tr != null && st.State == "failed") o.Set("pc_tried", tr.Select(x => x.ToJson()));
            }
            if (st?.Error != null) o.Set("error", st.Error).Set("error_text", LanPlan.ErrorText(st.Error));
            if (st != null) o.Set("since_s", Math.Round(Math.Max(0, Now - st.SinceMs) / 1000.0, 1));
            if (st != null && st.Mbps > 0) o.Set("link_mbps", st.Mbps);
            if (st != null && st.State != "up" && st.NextTryMs > Now) o.Set("next_try_s", Math.Round((st.NextTryMs - Now) / 1000.0, 1));
            if (st?.UpAt != null) o.Set("up_at", st.UpAt.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            return o;
        }
    }
}
