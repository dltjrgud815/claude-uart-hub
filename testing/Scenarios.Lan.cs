// USB-LAN 직결 통로(`/connect-board COMx`, Lan.cs) 시나리오: 제품 프로필 usb_lan 파싱·검증 · config cables.<id>.lan(true/false·객체·링크로컬 IP 만) ·
// Config.WithCableLan(그 키만 바꾸고 나머지 원문 그대로, 객체면 그대로 둠) · LanPlan(보드 IP·올리기/내리기 스크립트·run 길이·결과 해석·재시도 간격).
// PC 어댑터 여러 개(LanIface.cs): 169.254 판정·MAC 형식·어댑터 찾기 순서·pc_iface JSON·소스 지정 ICMP·FTP 소스 바인딩(루프백).
// 보드·랜선이 필요한 LanManager 의 실제 동작은 실보드에서 시험한다.
using System;
using System.Collections.Generic;
using System.Linq;

namespace UartHub.Testing
{
    internal static class LanScenarios
    {
        // 가상 제품(경로·명령은 설명용). 실제 제품 규칙만큼 길게 써서 run 길이 상한을 함께 확인한다.
        static readonly (string k, string v)[] Base =
        {
            ("board_re", "\"^evb-x$\""),
            ("power_on", "\"modprobe evbx-usb-hcd;echo 1 > /sys/class/evbx/bsp/host_usb_pwr\""),
            ("power_off", "\"echo 0 > /sys/class/evbx/bsp/host_usb_pwr\""),
            ("ext_vbus_check", "\"{ cd /sys/class/gpio;[ -e gpio123 ]||echo 123 >export;[ \\\"$(cat gpio123/value)\\\" = 1 ];}\""),
            ("iface", "\"eth0\""),
            ("inbox", "\"/media/card/uhlan/inbox\""),
        };

        static string RuleJson(params (string k, string v)[] over)
        {
            var d = Base.ToDictionary(x => x.k, x => x.v);
            foreach (var (k, v) in over) { if (v == null) d.Remove(k); else d[k] = v; }
            return "{" + string.Join(", ", d.Select(kv => "\"" + kv.Key + "\": " + kv.Value)) + "}";
        }

        static string Err(string json)
        {
            try { ProductProfile.Parse(json); return null; }
            catch (ProductProfile.ProfileException e) { return e.Message; }
        }

        /// <summary>루프백 가짜 FTP: 연결 하나를 받아 replies[0] 을 인사로, 그 뒤 명령 한 줄마다 다음 응답을 보낸다. (FtpLoginOk 결과, 받은 명령들)</summary>
        static (bool ok, List<string> cmds) FakeFtp(params string[] replies)
        {
            var (p, cmds) = FakeFtpProbe(replies);
            return (p == LanPlan.FtpProbe.Ok, cmds);
        }

        static (LanPlan.FtpProbe probe, List<string> cmds) FakeFtpProbe(params string[] replies) => FakeFtpProbeFrom(null, replies);

        /// <summary>FakeFtpProbe 와 같되 FtpCheck 를 PC 주소 src 에 바인딩해서 부른다.</summary>
        static (LanPlan.FtpProbe probe, List<string> cmds) FakeFtpProbeFrom(string src, params string[] replies)
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            var cmds = new List<string>();
            var th = new System.Threading.Thread(() =>
            {
                try
                {
                    using var s = l.AcceptTcpClient();
                    s.ReceiveTimeout = 3000;
                    var ns = s.GetStream();
                    var rd = new System.IO.StreamReader(ns, System.Text.Encoding.ASCII);
                    for (int i = 0; ; i++)
                    {
                        if (i < replies.Length) { var b = System.Text.Encoding.ASCII.GetBytes(replies[i]); ns.Write(b, 0, b.Length); }
                        string line = rd.ReadLine();
                        if (line == null) return;
                        lock (cmds) cmds.Add(line);
                    }
                }
                catch (Exception) { }
            }) { IsBackground = true };
            th.Start();
            LanPlan.FtpProbe ok;
            try { ok = LanPlan.FtpCheck("127.0.0.1", port, 500, src); }
            finally { l.Stop(); }
            th.Join(4000);
            lock (cmds) return (ok, new List<string>(cmds));
        }

        static string With(string key, string value) => "{ \"usb_lan\": [" + RuleJson((key, value)) + "] }";

        static string CfgErr(string json)
        {
            try { Config.Parse(json).ValidateOrThrow(); return null; }
            catch (ConfigException e) { return string.Join("; ", e.Errors); }
        }

        [Scenario("lan-plan", "USB-LAN: usb_lan 파싱(필수 키·기본값·iface·inbox 검증) · cables.<id>.lan(true/false·객체·링크로컬 IP 만) · WithCableLan(그 키만, 객체면 그대로) · WithCableFwAuto(트레이 자동 굽기) · " +
                              "LanPlan(보드 IP·스크립트 내용·전용 FTP 포트·run 길이 상한·FTP 로그인 확인·rc/출력 해석·재시도 간격)",
                  Order = 8, TimeoutS = 30)]
        public static void LanPlanScenario(ScenarioContext ctx)
        {
            // ---- 프로필 usb_lan
            var p = ProductProfile.Parse("{ \"usb_lan\": [" + RuleJson() + "] }");
            var r = p.UsbLanFor("evb-x");
            ctx.Check(p.UsbLan.Count == 1 && r != null && r.Iface == "eth0" && r.Inbox == "/media/card/uhlan/inbox" && r.MinUptimeS == 25 && p.UsbLanFor("evb-y") == null && ProductProfile.Generic.UsbLanFor("evb-x") == null,
                      "정상 규칙·보드 이름으로 고르기·기본 min_uptime_s 25");
            var d = ProductProfile.Parse("{ \"usb_lan\": [" + RuleJson(("power_off", null), ("ext_vbus_check", null), ("iface", null)) + "] }").UsbLanFor("evb-x");
            ctx.Check(d.PowerOff == ":" && d.ExtVbusCheck == "true" && d.Iface == "eth0", "선택 키 기본값: power_off ':' · ext_vbus_check 'true' · iface eth0");
            string miss = Err("{ \"usb_lan\": [ { \"board_re\": \"^a$\" } ] }");
            ctx.Check(miss != null && miss.Contains("power_on") && miss.Contains("inbox"), "필수 키(power_on·inbox) 없으면 오류: " + miss);
            ctx.Check(Err(With("iface", "\"eth0; rm -rf /\"")) is string e1 && e1.Contains("iface"), "iface 는 영문 소문자·숫자만");
            foreach (var bad in new[] { "\"/mnt\"", "\"/a/../b\"", "\"/a b/c\"" })
                ctx.Check(Err(With("inbox", bad)) is string e2 && e2.Contains("inbox"), "안전하지 않은 inbox 거부: " + bad);
            ctx.Check(Err(With("power_on", "\"a\\nb\"")) is string e3 && e3.Contains("power_on"), "명령은 한 줄");
            ctx.Check(Err(With("min_uptime_s", "-1")) is string e4 && e4.Contains("min_uptime_s"), "min_uptime_s 범위");
            ctx.Check(Err(With("zzz", "1")) is string e5 && e5.Contains("zzz"), "알 수 없는 키 거부");

            // ---- config cables.<id>.lan
            var cfg = Config.Parse("{ \"cables\": { \"A1\": { \"lan\": true }, \"B2\": { \"lan\": { \"enabled\": false, \"ip\": \"169.254.70.9\", \"during_aging\": true } }, \"C3\": { \"baud\": 9600 } } }");
            ctx.Check(cfg.Cables["A1"].Lan.Enabled && cfg.Cables["A1"].Lan.Ip == "auto" && !cfg.Cables["B2"].Lan.Enabled && cfg.Cables["B2"].Lan.Ip == "169.254.70.9"
                      && cfg.Cables["B2"].Lan.DuringAging && cfg.Cables["C3"].Lan == null, "lan: true·객체·없음");
            foreach (var bad in new[] { "\"192.168.1.5\"", "\"169.254.0.5\"", "\"169.254.255.1\"", "\"169.254.70\"", "\"169.254.070.2\"" })
                ctx.Check(CfgErr("{ \"cables\": { \"A1\": { \"lan\": { \"enabled\": true, \"ip\": " + bad + " } } } }") is string ce && ce.Contains(".ip"), "링크로컬 밖·잘못된 IP 거부: " + bad);
            ctx.Check(CfgErr("{ \"cables\": { \"A1\": { \"lan\": \"yes\" } } }") is string ce2 && ce2.Contains("lan"), "lan 이 bool·객체가 아니면 오류");
            ctx.Check(Config.IsLinkLocalHost("169.254.1.0") && Config.IsLinkLocalHost("169.254.254.255") && !Config.IsLinkLocalHost("169.254.0.1") && !Config.IsLinkLocalHost("10.0.0.1"),
                      "링크로컬 범위 169.254.1.0~169.254.254.255");

            // ---- WithCableLan
            string src = "{\n  // 주석\n  \"cables\": {\n    \"A1\": { \"alias\": \"a\", \"baud\": 9600 },\n    \"B2\": { \"lan\": { \"enabled\": true } }\n  },\n  \"base_port\": 7001\n}\n";
            string n1 = Config.WithCableLan(src, "a1", true, out string w1);
            ctx.Check(n1 != null && n1.Contains("// 주석") && Config.Parse(n1).CableFor("A1").Lan.Enabled && Config.Parse(n1).CableFor("A1").Baud == 9600 && Config.Parse(n1).CableFor("A1").Alias == "a",
                      "기존 케이블에 lan 을 넣음(주석·다른 키 그대로): " + w1);
            string n2 = Config.WithCableLan(n1, "A1", false, out _);
            ctx.Check(n2 != null && !Config.Parse(n2).CableFor("A1").Lan.Enabled && n2.Length == n1.Length + 1, "true → false 는 그 값만 바뀜");
            ctx.Check(Config.WithCableLan(src, "B2", false, out string w3) == null && w3 != null, "lan 이 객체면 그대로 둠(직접 고침): " + w3);
            string n4 = Config.WithCableLan(src, "Z9", true, out _);
            ctx.Check(n4 != null && Config.Parse(n4).CableFor("Z9").Lan.Enabled && Config.Parse(n4).CableFor("B2").Lan.Enabled, "없는 케이블이면 항목을 더함");
            ctx.Check(Config.WithCableLan(null, "Z9", true, out _) is string n5 && Config.Parse(n5).CableFor("Z9").Lan.Enabled, "빈 config 면 새로 만듦");
            ctx.Check(Config.WithCableBaud(src, "A1", 57600, out _) is string nb && Config.Parse(nb).CableFor("A1").Baud == 57600 && Config.Parse(nb).CableFor("B2").Lan.Enabled,
                      "WithCableBaud 는 그대로 동작(일반형으로 바꾼 뒤)");

            // ---- WithCableFwAuto(트레이 COM 포트 ▸ COMx ▸ 자동 굽기)
            string fsrc = "\uFEFF{\r\n  // 자동 굽기\r\n  \"cables\": {\r\n    \"A1\": { \"lan\": true, \"fw_lock\": true, \"fw_cfg\": \"cfg_x\" },\r\n    \"B2\": { \"fw_auto\": false }\r\n  }\r\n}\r\n";
            string f1 = Config.WithCableFwAuto(fsrc, "a1", true, out string fw1);
            var c1 = f1 != null ? Config.Parse(f1.TrimStart('\uFEFF')).CableFor("A1") : null;
            ctx.Check(c1 != null && c1.FwAuto && c1.FwLock && c1.FwCfg == "cfg_x" && c1.Lan.Enabled && f1[0] == '\uFEFF' && f1.Contains("// 자동 굽기") && f1.Contains("\r\n"),
                      "없는 fw_auto 를 넣음(BOM·CRLF·주석·fw_lock·fw_cfg·lan 그대로): " + fw1);
            string f2 = Config.WithCableFwAuto(fsrc, "B2", true, out _);
            ctx.Check(f2 != null && Config.Parse(f2.TrimStart('\uFEFF')).CableFor("B2").FwAuto && f2.Length == fsrc.Length - 1 && f2.Replace("\"fw_auto\": true", "\"fw_auto\": false") == fsrc,
                      "있는 fw_auto 는 그 값만 바꿈(false → true)");
            string f3 = Config.WithCableFwAuto(f2, "B2", false, out _);
            ctx.Check(f3 == fsrc, "다시 끄면 원문과 같음");
            ctx.Check(Config.WithCableFwAuto(fsrc, "Z9", true, out _) is string f4 && Config.Parse(f4.TrimStart('\uFEFF')).CableFor("Z9").FwAuto && Config.Parse(f4.TrimStart('\uFEFF')).CableFor("A1").FwLock,
                      "없는 케이블이면 항목을 더함");
            ctx.Check(Config.WithCableFwAuto(null, "Z9", true, out _) is string f5 && Config.Parse(f5).CableFor("Z9").FwAuto, "빈 config 면 새로 만듦");
            ctx.Check(Config.WithCableFwAuto("{ \"cables\": { \"A1\": { \"fw_auto\": { \"x\": 1 } } } }", "A1", true, out string fw6) == null && fw6 != null, "fw_auto 가 객체면 그대로 둠: " + fw6);

            // ---- LanPlan
            ctx.Check(LanPlan.BoardIp(7002, "auto") == "169.254.70.2" && LanPlan.BoardIp(7254, null) == "169.254.70.254" && LanPlan.BoardIp(7001, "169.254.9.9") == "169.254.9.9"
                      && LanPlan.BoardIp(7001, "192.168.1.5") == null && LanPlan.BoardIp(0, "auto") == null && Config.IsLinkLocalHost(LanPlan.BoardIp(18142, "auto")),
                      "보드 IP: 169.254.70.<포트-7000>, 설정값, 링크로컬 밖 거부, 그 밖의 포트도 링크로컬");
            string up = LanPlan.UpScript(r, "169.254.70.2");
            ctx.Check(up.Contains(r.PowerOn) && up.Contains(r.PowerOff) && up.Contains(r.ExtVbusCheck + "||exit 10") && up.Contains("A=169.254.70.2") && up.Contains("B=" + r.Inbox)
                      && up.Contains("tcpsvd -E $A " + LanPlan.FtpPort + " ftpd -w -A $B") && up.Contains("\"$A:" + LanPlan.FtpPort + " \"") && !up.Contains("telnetd") && up.IndexOf('\n') < 0,
                      "올리기 스크립트: 규칙 명령·외부 5V 검사(exit 10)·IP·inbox·FTP 만(telnet 없음)·한 줄");
            ctx.Check(LanPlan.FtpPort != 21 && !up.Contains(" 21 ") && !up.Contains(":21 "), "FTP 는 21 이 아닌 전용 포트(SDK 이미지 inetd 의 ftpd 가 21 을 잡고 있음)");
            ctx.Check(up.IndexOf("f;sleep 1;" + r.ExtVbusCheck, StringComparison.Ordinal) > 0, "외부 5V 검사 전에 5V 를 먼저 끈다(우리 5V 도 감지 핀을 바꿈)");
            ctx.Check(LanPlan.FitsRun(up) && LanPlan.FitsRun(LanPlan.UpScript(r, "169.254.254.254")), "제품 규칙만큼 긴 규칙도 run 상한 안: " + System.Text.Encoding.UTF8.GetByteCount(up) + "B");
            ctx.Check(!LanPlan.FitsRun(new string('x', 900)), "상한을 넘으면 false");

            // ---- FtpLoginOk: 올라갔는지 = 허브 ftpd 에 로그인까지(TCP 연결만으로는 다른 ftpd 에 속는다)
            var (ok1, cmds1) = FakeFtp("220 ready\r\n", "331 pass\r\n", "230 ok\r\n");
            ctx.Check(ok1 && cmds1.Count >= 2 && cmds1[0] == "USER " + LanPlan.FtpUser && cmds1[1] == "PASS " + LanPlan.FtpPass, "220 → USER → 331 → PASS → 230 이면 true: " + string.Join(" | ", cmds1));
            ctx.Check(FakeFtp("220 ready\r\n", "230 ok\r\n").ok, "USER 에 바로 230 이어도 true");
            ctx.Check(FakeFtp("220-welcome\r\n220-second\r\n220 ready\r\n", "230 ok\r\n").ok, "여러 줄 인사(220-…220 )도 끝 줄까지 읽음");
            ctx.Check(!FakeFtp("220 ready\r\n", "331 pass\r\n", "530 Login failed\r\n").ok, "로그인 거부(530 — 로그인이 필요한 다른 ftpd)면 false");
            ctx.Check(!FakeFtp("421 busy\r\n").ok, "인사가 220 이 아니면 false");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ctx.Check(!FakeFtp().ok && sw.ElapsedMilliseconds < 3000, "인사가 없으면 시간 초과로 false: " + sw.ElapsedMilliseconds + "ms");
            var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            closed.Start(); int cp = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
            ctx.Check(!LanPlan.FtpLoginOk("127.0.0.1", cp, 1000) && LanPlan.FtpCheck("127.0.0.1", cp, 1000) == LanPlan.FtpProbe.NoConnect, "닫힌 포트면 false(NoConnect)");
            ctx.Check(FakeFtpProbe("220 ready\r\n", "331 pass\r\n", "530 Login failed\r\n").probe == LanPlan.FtpProbe.NoLogin && FakeFtpProbe().probe == LanPlan.FtpProbe.NoLogin,
                      "연결은 되는데 로그인 거부·인사 없음 = NoLogin(진단 ftp_login — PC 쪽 문제가 아님)");
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            ctx.Check(FakeFtpProbe("220-a\r\n").probe == LanPlan.FtpProbe.NoLogin && sw2.ElapsedMilliseconds < 3000, "여러 줄 인사가 끝나지 않아도 전체 한도(500ms) 안에 끝남: " + sw2.ElapsedMilliseconds + "ms");
            ctx.Check(LanPlan.ErrorText("ftp_login").Contains(LanPlan.FtpPort.ToString()), "ftp_login 오류 문구");
            ctx.Check(LanPlan.DownScript(r).Contains(r.PowerOff) && LanPlan.DownScript(d).Contains(";:;"), "내리기: power_off(없으면 ':')");

            var ok = LanPlan.Interpret(0, new[] { "noise", "UH_LAN_OK 169.254.70.2 1000" });
            ctx.Check(ok.State == "up" && ok.Mbps == 1000, "rc 0 + OK 줄 → up(속도)");
            ctx.Check(LanPlan.Interpret(0, new[] { "x" }).Error == "no_ok_mark", "rc 0 인데 OK 줄 없음 → failed");
            var wt = LanPlan.Interpret(20, new[] { "UH_LAN_WAIT 12" });
            ctx.Check(wt.State == "wait" && wt.WaitS == 12 && LanPlan.Interpret(20, new string[0]).WaitS == 10, "rc 20 → 기다림(초)");
            var codes = new Dictionary<long, string> { [10] = "ext_vbus", [11] = "no_iface", [12] = "ip_in_use", [13] = "ifconfig", [14] = "no_carrier", [99] = "rc_99" };
            ctx.Check(codes.All(kv => LanPlan.Interpret(kv.Key, null).State == "failed" && LanPlan.Interpret(kv.Key, null).Error == kv.Value), "종료코드 10~14·기타");
            ctx.Check(LanPlan.BackoffS("ext_vbus", 1) == 300 && LanPlan.BackoffS("no_carrier", 1) == 30 && LanPlan.BackoffS("no_carrier", 3) == 120 && LanPlan.BackoffS("no_iface", 9) == 600,
                      "재시도 간격: 외부 5V·IP 겹침 5분, 그 밖 30·60·120·300·600초");
        }

        [Scenario("lan-iface", "PC 어댑터 여러 개: 169.254 판정 · MAC 형식 · Find(지난번 어댑터 먼저·목록 순서·없으면 null·시도 목록) · pc_iface JSON · " +
                               "소스 지정 ICMP(루프백·PC 에 없는 주소) · FtpCheck·FtpPut 소스 바인딩(루프백 OK·없는 주소 NoConnect/IOException) · 실제 후보 목록",
                  Order = 8, TimeoutS = 30)]
        public static void LanIfaceScenario(ScenarioContext ctx)
        {
            const string NotMine = "192.0.2.123";   // TEST-NET-1 — PC 에 없는 주소(그 어댑터가 빠졌을 때와 같음)
            ctx.Check(PcNet.IsLinkLocal("169.254.9.120") && PcNet.IsLinkLocal("169.254.0.5") && !PcNet.IsLinkLocal("169.253.1.1") && !PcNet.IsLinkLocal("10.0.0.1")
                      && !PcNet.IsLinkLocal(null) && !PcNet.IsLinkLocal("fe80::1") && !PcNet.IsLinkLocal("169.254"), "PC 쪽 169.254/16 판정");
            ctx.Check(PcNet.MacText(new byte[] { 0x02, 0xAB, 0xCD, 0x00, 0x00, 0x01 }) == "02:ab:cd:00:00:01" && PcNet.MacText(new byte[0]) == null && PcNet.MacText(null) == null,
                      "MAC 은 소문자 aa:bb:…(WSL ip link 와 같은 형식)");

            // ---- 어댑터 찾기 순서
            var a = new PcIf { Name = "이더넷 4", Mac = "02:ab:cd:00:00:01", Ip = "169.254.190.144", Index = 9 };
            var b = new PcIf { Name = "이더넷 5", Mac = "02:ab:cd:00:00:02", Ip = "169.254.9.120", Index = 38 };
            var c = new PcIf { Name = "eth6", Mac = "02:00:00:00:00:06", Ip = "169.254.3.3", Index = 40 };
            var list = new List<PcIf> { a, b, c };
            var seen = new List<string>();
            var f1 = PcNet.Find(list, null, x => { seen.Add(x.Name); return x == b; }, out var t1);
            ctx.Check(f1 == b && string.Join(",", seen) == "이더넷 4,이더넷 5" && t1.Count == 2, "지난번 어댑터가 없으면 목록 순서, 처음 닿는 어댑터에서 멈춤: " + string.Join(",", seen));
            seen.Clear();
            var f2 = PcNet.Find(list, "02:AB:CD:00:00:02", x => { seen.Add(x.Name); return x == b; }, out _);
            ctx.Check(f2 == b && string.Join(",", seen) == "이더넷 5", "지난번 어댑터(MAC, 대소문자 무관)를 먼저 — 닿으면 다른 어댑터는 보지 않음: " + string.Join(",", seen));
            seen.Clear();
            var f3 = PcNet.Find(list, b.Mac, x => { seen.Add(x.Name); return x == c; }, out var t3);
            ctx.Check(f3 == c && string.Join(",", seen) == "이더넷 5,이더넷 4,eth6" && t3.Count == 3, "지난번 어댑터가 안 닿으면 나머지를 목록 순서로(옮겨 꽂음): " + string.Join(",", seen));
            var f4 = PcNet.Find(list, "aa:aa:aa:aa:aa:aa", x => false, out var t4);
            ctx.Check(f4 == null && t4.Count == 3 && t4[0] == a, "아무 어댑터도 안 닿으면 null + 시도한 어댑터 전부(pc_tried)");
            ctx.Check(PcNet.Find(new List<PcIf>(), "x", x => true, out var t5) == null && t5.Count == 0 && PcNet.Find(null, null, x => true, out _) == null,
                      "169.254 어댑터가 없으면 null(바인딩 없이 경로표대로)");
            using (var d = System.Text.Json.JsonDocument.Parse(a.ToJson().ToString()))
                ctx.Check(d.RootElement.GetProperty("name").GetString() == "이더넷 4" && d.RootElement.GetProperty("mac").GetString() == a.Mac
                          && d.RootElement.GetProperty("ip").GetString() == a.Ip && d.RootElement.EnumerateObject().Count() == 3, "pc_iface JSON = {name, mac, ip}: " + a.ToJson());
            ctx.Check(a.Same(new PcIf { Mac = "02:AB:CD:00:00:01", Ip = a.Ip }) && !a.Same(b) && !a.Same(null) && !a.Same(new PcIf { Mac = a.Mac, Ip = "169.254.1.2" }),
                      "같은 어댑터 = MAC·주소가 같음(바뀌면 hub.log 에 남김)");
            ctx.Check(LanPlan.ErrorText("pc_unreachable").Contains("pc_tried"), "pc_unreachable 문구가 시도한 어댑터(pc_tried)를 가리킴");
            ctx.Check(LanPlan.ErrorText("ftp_connect").Contains("pc_iface") && LanPlan.ErrorText("ftp_connect").Contains(LanPlan.FtpPort.ToString()) && LanPlan.BackoffS("ftp_connect", 1) == 30,
                      "ftp_connect(어댑터는 닿고 FTP 포트만 안 받음) 문구·재시도 간격 30초");

            // ---- 소스 지정 ICMP(IcmpSendEcho2Ex). 루프백은 관리자 권한 없이 답한다
            ctx.Check(PcNet.Echo("127.0.0.1", "127.0.0.1", 1000), "소스 지정 ICMP: 127.0.0.1 → 127.0.0.1 응답");
            ctx.Check(PcNet.Echo(null, "127.0.0.1", 1000), "소스 없음 = 경로표대로(Ping)");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ctx.Check(!PcNet.Echo(NotMine, "127.0.0.1", 500) && sw.ElapsedMilliseconds < 3000, "PC 에 없는 소스 주소면 false: " + sw.ElapsedMilliseconds + "ms");
            ctx.Check(!PcNet.Echo("x", "127.0.0.1", 500) && !PcNet.Echo("127.0.0.1", "nohost", 500) && !PcNet.Echo("::1", "127.0.0.1", 500), "잘못된 주소·IPv6 소스는 false");

            // ---- FTP 소스 바인딩
            ctx.Check(FakeFtpProbeFrom("127.0.0.1", "220 ready\r\n", "230 ok\r\n").probe == LanPlan.FtpProbe.Ok, "FtpCheck 를 127.0.0.1 에 바인딩해도 로그인 Ok");
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            ctx.Check(FakeFtpProbeFrom(NotMine, "220 ready\r\n", "230 ok\r\n").probe == LanPlan.FtpProbe.NoConnect && sw2.ElapsedMilliseconds < 3000,
                      "PC 에 없는 소스 주소면 바인딩 실패 = NoConnect: " + sw2.ElapsedMilliseconds + "ms");
            var lst = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            lst.Start();
            try
            {
                int lp = ((System.Net.IPEndPoint)lst.LocalEndpoint).Port;
                using (var t = FtpPut.Connect("127.0.0.1", lp, 2000, "127.0.0.1"))
                    ctx.Check(((System.Net.IPEndPoint)t.Client.LocalEndPoint).Address.Equals(System.Net.IPAddress.Loopback), "FtpPut 연결도 그 주소로 바인딩: " + t.Client.LocalEndPoint);
                string bindErr = null;
                try { FtpPut.Connect("127.0.0.1", lp, 2000, NotMine).Dispose(); }
                catch (System.IO.IOException e) { bindErr = e.Message; }
                ctx.Check(bindErr != null && bindErr.Contains("bind"), "FtpPut 바인딩 실패는 IOException(fw 의 transfer_failed): " + bindErr);
            }
            finally { lst.Stop(); }

            // ---- 이 PC 의 실제 후보(개수는 PC 마다 다름 — 모양만 본다)
            var real = PcNet.Candidates();
            ctx.Log("후보 어댑터 " + real.Count + "개: " + string.Join(" · ", real));
            ctx.Check(real.All(x => PcNet.IsLinkLocal(x.Ip) && !string.IsNullOrEmpty(x.Name)) && real.Select(x => x.Index).SequenceEqual(real.Select(x => x.Index).OrderBy(i => i)),
                      "실제 후보는 169.254 주소가 있는 어댑터만, ifIndex 순(" + real.Count + "개)");
        }
    }
}
