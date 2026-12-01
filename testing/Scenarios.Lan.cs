// USB-LAN 직결 통로(`/connect-uart COMx lan`, Lan.cs) 시나리오: 제품 프로필 usb_lan 파싱·검증 · config cables.<id>.lan(true/false·객체·링크로컬 IP 만) ·
// Config.WithCableLan(그 키만 바꾸고 나머지 원문 그대로, 객체면 그대로 둠) · LanPlan(보드 IP·올리기/내리기 스크립트·run 길이·결과 해석·재시도 간격).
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
            ("power_on", "\"echo 1 > /sys/devices/platform/evbx/usb_host_power\""),
            ("power_off", "\"echo 0 > /sys/devices/platform/evbx/usb_host_power\""),
            ("ext_vbus_check", "\"[ \\\"$(cat /sys/class/gpio/gpio123/value)\\\" = 1 ]\""),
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

        static string With(string key, string value) => "{ \"usb_lan\": [" + RuleJson((key, value)) + "] }";

        static string CfgErr(string json)
        {
            try { Config.Parse(json).ValidateOrThrow(); return null; }
            catch (ConfigException e) { return string.Join("; ", e.Errors); }
        }

        [Scenario("lan-plan", "USB-LAN: usb_lan 파싱(필수 키·기본값·iface·inbox 검증) · cables.<id>.lan(true/false·객체·링크로컬 IP 만) · WithCableLan(그 키만, 객체면 그대로) · " +
                              "LanPlan(보드 IP·스크립트 내용·run 길이 상한·rc/출력 해석·재시도 간격)",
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

            // ---- LanPlan
            ctx.Check(LanPlan.BoardIp(7002, "auto") == "169.254.70.2" && LanPlan.BoardIp(7254, null) == "169.254.70.254" && LanPlan.BoardIp(7001, "169.254.9.9") == "169.254.9.9"
                      && LanPlan.BoardIp(7001, "192.168.1.5") == null && LanPlan.BoardIp(0, "auto") == null && Config.IsLinkLocalHost(LanPlan.BoardIp(18142, "auto")),
                      "보드 IP: 169.254.70.<포트-7000>, 설정값, 링크로컬 밖 거부, 그 밖의 포트도 링크로컬");
            string up = LanPlan.UpScript(r, "169.254.70.2");
            ctx.Check(up.Contains(r.PowerOn) && up.Contains(r.PowerOff) && up.Contains(r.ExtVbusCheck + "||exit 10") && up.Contains("A=169.254.70.2") && up.Contains("B=" + r.Inbox)
                      && up.Contains("tcpsvd -E $A 21 ftpd -w -A $B") && !up.Contains("telnetd") && up.IndexOf('\n') < 0,
                      "올리기 스크립트: 규칙 명령·외부 5V 검사(exit 10)·IP·inbox·FTP 만(telnet 없음)·한 줄");
            ctx.Check(up.IndexOf("f;sleep 1;" + r.ExtVbusCheck, StringComparison.Ordinal) > 0, "외부 5V 검사 전에 5V 를 먼저 끈다(우리 5V 도 감지 핀을 바꿈)");
            ctx.Check(LanPlan.FitsRun(up) && LanPlan.FitsRun(LanPlan.UpScript(r, "169.254.254.254")), "제품 규칙만큼 긴 규칙도 run 상한 안: " + System.Text.Encoding.UTF8.GetByteCount(up) + "B");
            ctx.Check(!LanPlan.FitsRun(new string('x', 900)), "상한을 넘으면 false");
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
    }
}
