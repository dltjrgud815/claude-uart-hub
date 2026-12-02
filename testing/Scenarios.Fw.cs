// `uart fw`(펌웨어 넣기) 시나리오: 제품 프로필 fw·usb_update 파싱·검증 · 보드 이름으로 규칙 고르기 · FwPlan 계산(구성 대조·시리얼·이미지 크기·
// 여유 공간·템플릿·md5/df/ls 출력 읽기) · FTP 응답 읽기 · config cables.<id>.fw_lock·fw_auto·fw_cfg. 보드·USB·LAN·확인 창이 필요한 흐름 자체는 실보드에서 시험한다.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace UartHub.Testing
{
    internal static class FwScenarios
    {
        static readonly (string k, string v)[] FwBase =
        {
            ("board_re", "\"^evb-x$\""),
            ("cfg", "\"cfg_evb_x_1g\""),
            ("cfg_file_re", "\"^buildinfo_(\\\\w+)\\\\.txt$\""),
            ("dest_dir", "\"/media/card\""),
            ("file_re", "\"^evb-x_fw_v\\\\d+\\\\.\\\\d+\\\\.bin$\""),
        };

        static readonly (string k, string v)[] UsbBase =
        {
            ("board_re", "\"^evb-x$\""),
            ("intercept_after_re", "\"shell start|app start\""),
            ("intercept", "\"mount -o bind /tmp/noop /opt/net/start\""),
            ("intercept_check", "\"grep -q /opt/net/start /proc/mounts\""),
            ("gadget_on", "\"modprobe g_mass_storage file={image} iSerialNumber={serial}\""),
            ("gadget_off", "\"rmmod g_mass_storage\""),
            ("stage_dir", "\"/media/card/uhfw\""),
        };

        /// <summary>규칙 JSON: 기본에 over 를 덮어쓴다(값 null = 그 키를 뺌). 키 이름은 바꾸지 않는다(오류 문구 검사가 다른 키에 속지 않게).</summary>
        static string RuleJson((string k, string v)[] b, params (string k, string v)[] over)
        {
            var d = b.ToDictionary(x => x.k, x => x.v);
            foreach (var (k, v) in over) { if (v == null) d.Remove(k); else d[k] = v; }
            return "{" + string.Join(", ", d.Select(kv => "\"" + kv.Key + "\": " + kv.Value)) + "}";
        }

        static string Err(string json)
        {
            try { ProductProfile.Parse(json); return null; }
            catch (ProductProfile.ProfileException e) { return e.Message; }
        }

        static string WithFw(string key, string value) => "{ \"fw\": [" + RuleJson(FwBase, (key, value)) + "] }";
        static string WithUsb(string key, string value) => "{ \"usb_update\": [" + RuleJson(UsbBase, (key, value)) + "] }";

        static string CfgErr(string json)
        {
            try { Config.Parse(json).ValidateOrThrow(); return null; }
            catch (ConfigException e) { return string.Join("; ", e.Errors); }
        }

        [Scenario("fw-plan", "uart fw: fw·usb_update 파싱(필수 키·cfg 이름·{image}{serial}·안전한 폴더·토큰 금지·기본값) · 보드로 규칙 고르기 · 구성 대조 · FwPlan 계산 · FTP 응답 · fw_lock·fw_auto·fw_cfg",
                  Order = 7, TimeoutS = 30)]
        public static void FwPlanScenario(ScenarioContext ctx)
        {
            // ---- 정상 규칙
            var p = ProductProfile.Parse("{ \"name\": \"evb-x\", \"fw\": [" + RuleJson(FwBase) + "], \"usb_update\": [" + RuleJson(UsbBase) + "] }");
            var f = p.FwFor("evb-x");
            ctx.Check(p.Fw.Count == 1 && f != null && f.Cfg == "cfg_evb_x_1g" && f.DestDir == "/media/card" && f.UpdateTimeoutS == 420 && f.VersionCmd == "cat /proc/version" && f.BootMarkerRe == ""
                      && f.File.IsMatch("evb-x_fw_v1.20.bin") && !f.File.IsMatch("evb-y_fw_v1.20.bin"),
                      "fw 규칙: 필드·기본값(update_timeout_s 420·version_cmd)·file_re");
            var u = p.UsbUpdateFor("evb-x");
            ctx.Check(p.UsbUpdate.Count == 1 && u != null && u.StageDir == "/media/card/uhfw" && u.InterceptTries == 3, "usb_update 규칙: 필드·기본값(intercept_tries 3)");
            ctx.Check(p.FwFor("evb-y") == null && p.FwFor(null) == null && p.UsbUpdateFor("evb-y") == null && ProductProfile.Generic.FwFor("evb-x") == null && ProductProfile.Generic.UsbUpdateFor("evb-x") == null,
                      "보드 이름이 안 맞거나 프로필이 없으면 규칙 없음");
            var two = ProductProfile.Parse("{ \"fw\": [" + RuleJson(FwBase, ("board_re", "\"^evb-(x|z)$\""), ("cfg", "\"cfg_first\"")) + ", " + RuleJson(FwBase, ("cfg", "\"cfg_second\"")) + "] }");
            ctx.Check(two.FwFor("evb-x").Cfg == "cfg_first" && two.FwFor("evb-z").Cfg == "cfg_first", "규칙이 여럿 맞으면 처음 것");

            // ---- fw 검증 오류
            string miss = Err("{ \"fw\": [ { \"board_re\": \"^a$\" } ] }");
            ctx.Check(miss != null && miss.Contains(".cfg:") && miss.Contains("cfg_file_re") && miss.Contains("dest_dir") && miss.Contains(".file_re"), "fw 필수 키가 없으면 오류(빠진 키 이름이 다 나옴): " + miss);
            foreach (var bad in new[] { "\"-x\"", "\"a b\"", "\"cfg_a;rm\"", "\"a/b\"", "\"" + new string('a', 129) + "\"" })
                ctx.Check(Err(WithFw("cfg", bad)) is string e0 && e0.Contains(".cfg:"), "cfg 이름은 영문·숫자로 시작, 영문·숫자·_ . - 128자까지: " + (bad.Length > 20 ? "129자" : bad));
            ctx.Check(Err(WithFw("cfg", "\"evb-x.1g_v2\"")) == null, "cfg 이름: 영문·숫자·_ . - 허용");
            ctx.Check(Err(WithFw("cfg_file_re", "\"^buildinfo\\\\.txt$\"")) is string e9 && e9.Contains("cfg_file_re"), "cfg_file_re 에 묶음 ( ) 이 없으면 오류");
            ctx.Check(Err(WithFw("cfg_file_re", "\"([\"")) is string e10 && e10.Contains("cfg_file_re"), "cfg_file_re 정규식 오류");
            foreach (var bad in new[] { "\"/mnt\"", "\"/a/../b\"", "\"relative/x\"", "\"/a b/c\"" })
                ctx.Check(Err(WithFw("dest_dir", bad)) is string e1 && e1.Contains("dest_dir"), "안전하지 않은 dest_dir 거부: " + bad);
            ctx.Check(Err(WithFw("update_timeout_s", "10")) is string e2 && e2.Contains("update_timeout_s"), "update_timeout_s 범위 밖 거부");
            ctx.Check(Err(WithFw("file_re", "\"([\"")) is string e3 && e3.Contains("file_re"), "file_re 정규식 오류");
            ctx.Check(Err(WithFw("zzz", "1")) is string e4 && e4.Contains("zzz"), "fw 알 수 없는 키 거부");
            ctx.Check(Err("{ \"fw\": {} }") is string e5 && e5.Contains("fw"), "fw 는 배열");

            // ---- usb_update 검증 오류
            string umiss = Err("{ \"usb_update\": [ { \"board_re\": \"^a$\" } ] }");
            ctx.Check(umiss != null && umiss.Contains("intercept") && umiss.Contains("gadget_on") && umiss.Contains("stage_dir"), "usb_update 필수 키가 없으면 오류: " + umiss);
            ctx.Check(Err(WithUsb("gadget_on", "\"modprobe g_mass_storage file={image}\"")) is string u1 && u1.Contains("{serial}"), "gadget_on 에 {serial} 이 없으면 오류");
            foreach (var bad in new[] { "\"/mnt\"", "\"/a/../b\"", "\"relative/x\"", "\"/a b/c\"", "\"/a/$(rm)/b\"" })
                ctx.Check(Err(WithUsb("stage_dir", bad)) is string u2 && u2.Contains("stage_dir"), "안전하지 않은 stage_dir 거부: " + bad);
            ctx.Check(Err(WithUsb("intercept", "\"echo a{ENTER}rm -rf /\"")) is string u3 && u3.Contains("intercept"), "intercept 의 {ENTER} 토큰 거부");
            ctx.Check(Err(WithUsb("intercept_tries", "0")) is string u4 && u4.Contains("intercept_tries"), "intercept_tries 범위 밖 거부");
            ctx.Check(Err(WithUsb("dest_dir", "\"/media/card\"")) is string u5 && u5.Contains("dest_dir"), "usb_update 에 dest_dir 는 없음(fw 로 옮김) — 알 수 없는 키");
            ctx.Check(Err("{ \"usb_update\": {} }") is string u6 && u6.Contains("usb_update"), "usb_update 는 배열");

            // ---- 구성 대조(fw.cfg_file_re 의 그룹 1)
            var rx = f.CfgFile;
            var rel = new[] { "evb-x_fw_v1.20.bin", "kernel_info.txt", "buildinfo_cfg_evb_x_1g.txt", "loader_info.txt", "version.txt" };
            ctx.Check(FwPlan.ReleaseCfg(rel, rx, out string w0) == "cfg_evb_x_1g" && w0 == null, "구성 파일 이름의 그룹 1 이 구성 이름");
            ctx.Check(FwPlan.ReleaseCfg(new[] { "evb-x_fw_v1.20.bin", "version.txt" }, rx, out string w1) == null && w1 != null && w1.Contains("cfg_file_re"), "구성 파일이 없으면 null(굽지 않음): " + w1);
            ctx.Check(FwPlan.ReleaseCfg(new[] { "buildinfo_cfg_a.txt", "buildinfo_cfg_b.txt" }, rx, out string w2) == null && w2 != null && w2.Contains("cfg_a") && w2.Contains("cfg_b"),
                      "구성이 여럿이면 null: " + w2);
            ctx.Check(FwPlan.ReleaseCfg(new[] { "buildinfo_cfg_a.txt", "buildinfo_cfg_a.txt" }, rx, out _) == "cfg_a", "같은 구성이 두 번 나와도 하나");
            ctx.Check(FwPlan.ReleaseCfg(new[] { "buildinfo_cfg_evb_x.txt" }, rx, out _) != "cfg_evb_x_1g", "이름이 비슷해도 다른 구성(접두어 일치로 통과하지 않음)");
            ctx.Check(FwPlan.ReleaseCfg(new[] { "buildinfo_a b.txt", "xbuildinfo_a.txt", "buildinfo_.txt" }, rx, out _) == null, "형식이 아닌 이름·빈 그룹은 무시");

            // ---- FwPlan
            ctx.Check(FwPlan.Serial(7002) == "UHFW7002" && FwPlan.SafeName.IsMatch("evb-x_fw_v1.20.bin") && !FwPlan.SafeName.IsMatch("a b.bin")
                      && !FwPlan.SafeName.IsMatch("../x.bin") && !FwPlan.SafeName.IsMatch("a;rm.bin"),
                      "시리얼 = UHFW<포트>, 파일 이름은 셸에 안전한 글자만");
            ctx.Check(FwPlan.ImageMb(123456789) == 134 && FwPlan.ImageMb(1048576) == 17 && FwPlan.ImageMb(1) == 17,
                      "이미지 크기 = 올림(MiB) + 16: " + FwPlan.ImageMb(123456789));
            ctx.Check(FwPlan.NeedKb(123456789) == 134 * 1024 + 120564 + 8192, "USB 여유 공간 요구 = 이미지 + 사본 + 8MiB: " + FwPlan.NeedKb(123456789));
            ctx.Check(FwPlan.LanNeedKb(123456789) == 120564 + 8192, "LAN 여유 공간 요구 = 파일 + 8MiB: " + FwPlan.LanNeedKb(123456789));
            ctx.Check(FwPlan.StageConflict("/media/card", "/media/card") && FwPlan.StageConflict("/media/card/uhfw", "/media/card/uhfw/x") && !FwPlan.StageConflict("/media/card/uhfw", "/media/card")
                      && !FwPlan.StageConflict("/media/card/uh", "/media/card/uhfw"),
                      "작업 폴더가 트리거 위치와 같거나 그 위면 충돌");
            ctx.Check(FwPlan.Fill("x file={image} s={serial} {image}", "/a/i.img", "UHFW1") == "x file=/a/i.img s=UHFW1 /a/i.img", "템플릿 채우기");
            ctx.Check(FwPlan.Parent("/media/card/uhfw") == "/media/card", "상위 폴더");
            var md5Out = new[] { "noise", "0123456789ABCDEF0123456789ABCDEF  /tmp/uhfw_mnt/a.bin", "fedcba9876543210fedcba9876543210  /media/card/uhfw/upload.tmp" };
            ctx.Check(FwPlan.Md5Of(md5Out, "/tmp/uhfw_mnt/a.bin") == "0123456789abcdef0123456789abcdef" && FwPlan.Md5Of(md5Out, "/media/card/uhfw/upload.tmp") == "fedcba9876543210fedcba9876543210"
                      && FwPlan.Md5Of(md5Out, "/x") == null, "md5sum 출력에서 경로별 해시(소문자)");
            ctx.Check(FwPlan.DfAvailKb(new[] { "/dev/sdb1        31000000  21000000   10000000  68% /media/card", "" }) == 10000000 && FwPlan.DfAvailKb(new[] { "garbage" }) == -1,
                      "df -k 마지막 줄의 Available");
            var left = FwPlan.Leftovers(new[] { "DCIM", "evb-x_fw_v0.90.bin", " evb-x_fw_v1.20.bin ", "evb-x_fw_v1.20.bin.bak", "" }, f.File);
            ctx.Check(left.SequenceEqual(new[] { "evb-x_fw_v0.90.bin", "evb-x_fw_v1.20.bin" }), "트리거 위치에 남은 FW 파일: " + string.Join(",", left));

            // ---- FTP 응답
            ctx.Check(FtpPut.PasvPort("227 Entering Passive Mode (169,254,70,2,195,80)") == 50000 && FtpPut.PasvPort("227 PASV ok (10,0,0,1,0,21)") == 21
                      && FtpPut.PasvPort("227 nothing") == -1 && FtpPut.PasvPort("227 (1,2,3,4,256,1)") == -1 && FtpPut.PasvPort("227 (1,2,3,4,0,0)") == -1,
                      "PASV 응답의 데이터 포트");
            ctx.Check(FtpPut.Code("220 Operation successful") == 220 && FtpPut.Code("22") == -1 && FtpPut.Code("abc def") == -1, "응답 코드");
            var q = new Queue<string>(new[] { "211-Features:", " PASV", "211-not end", "211 End", "next" });
            ctx.Check(FtpPut.ReadReply(() => q.Count > 0 ? q.Dequeue() : null) == "211 End" && q.Peek() == "next", "여러 줄 응답은 끝 줄까지");
            var q2 = new Queue<string>(new[] { "150 Ok to send data" });
            ctx.Check(FtpPut.ReadReply(() => q2.Count > 0 ? q2.Dequeue() : null) == "150 Ok to send data", "한 줄 응답");
            string closed = null;
            try { FtpPut.ReadReply(() => null); } catch (System.IO.IOException e) { closed = e.Message; }
            ctx.Check(closed != null, "연결이 닫히면 IOException");

            // ---- 케이블 설정
            var cfg = Config.Parse("{ \"cables\": { \"A1\": { \"fw_lock\": true }, \"B2\": { \"alias\": \"b\", \"fw_auto\": true, \"fw_cfg\": \"cfg_evb_x_2g\" } } }");
            ctx.Check(cfg.Cables["A1"].FwLock && !cfg.Cables["B2"].FwLock && !cfg.Cables["A1"].FwAuto && cfg.Cables["B2"].FwAuto && cfg.Cables["A1"].FwCfg == null && cfg.Cables["B2"].FwCfg == "cfg_evb_x_2g",
                      "cables.<id>.fw_lock·fw_auto·fw_cfg 읽기(없으면 false·null)");

            // ---- 트레이 자동 굽기 항목 상태(Supervisor.FwAutoState): 규칙 있는 보드만 보이고, 규칙이 없어도 켜져 있으면 끄기용으로 보인다
            var fwProf = ProductProfile.Parse(WithFw("cfg", "\"cfg_evb_x_1g\""));
            string cfgPath = System.IO.Path.Combine(ctx.Dir, "fwauto_config.json");
            System.IO.File.WriteAllText(cfgPath, "﻿{ \"cables\": { \"A1\": { \"fw_auto\": true }, \"B2\": { \"fw_lock\": true }, \"C3\": {} } }");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", "a1") == (true, false, true), "규칙 있는 보드 + fw_auto(대소문자 다른 id) → (켜짐, 잠김 아님, 규칙)");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", "B2") == (false, true, true), "fw_lock → 잠김");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", "C3") == (false, false, true) && Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", "Z9") == (false, false, true), "설정 없는 케이블 → 꺼짐");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-y", "C3") == null && Supervisor.FwAutoState(cfgPath, fwProf, null, "C3") == null && Supervisor.FwAutoState(cfgPath, ProductProfile.Generic, "evb-x", "C3") == null,
                      "규칙 없는 보드·보드 이름 모름·일반 프로필 + 꺼짐 → 숨김");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-y", "A1") == (true, false, false) && Supervisor.FwAutoState(cfgPath, ProductProfile.Generic, null, "A1") == (true, false, false),
                      "규칙이 없어도 fw_auto 가 켜져 있으면 끄기용으로 보임(규칙 없음)");
            string badProfPath = System.IO.Path.Combine(ctx.Dir, "bad_profile.json");
            System.IO.File.WriteAllText(badProfPath, "{ \"fw\": [ { \"board_re\": \"^evb-x$\" } ] }");
            var badProf = ProductProfile.Load(badProfPath);
            ctx.Check(badProf.Error != null && Supervisor.FwAutoState(cfgPath, badProf, "evb-x", "C3") == null && Supervisor.FwAutoState(cfgPath, badProf, "evb-x", "A1") == (true, false, false),
                      "프로필 오류면 규칙 없음으로 봄(꺼져 있으면 숨김, 켜져 있으면 끄기용)");
            ctx.Check(Supervisor.FwAutoState(System.IO.Path.Combine(ctx.Dir, "none.json"), fwProf, "evb-x", "A1") == (false, false, true), "config.json 이 없으면 꺼짐");
            System.IO.File.WriteAllText(cfgPath, "{ \"cables\": { \"A1\": { \"fw_auto\": \"yes\" } } }");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", "A1") == null, "config.json 이 틀리면 숨김");
            System.IO.File.WriteAllText(cfgPath, "{ \"cables\": ");
            ctx.Check(Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", "A1") == null && Supervisor.FwAutoState(cfgPath, fwProf, "evb-x", null) == null, "JSON 이 깨졌거나 케이블 id 가 없으면 숨김");
            ctx.Check(CfgErr("{ \"cables\": { \"A1\": { \"fw_lock\": \"yes\" } } }") is string c1 && c1.Contains("fw_lock"), "fw_lock 이 true/false 가 아니면 오류");
            ctx.Check(CfgErr("{ \"cables\": { \"A1\": { \"fw_auto\": 1 } } }") is string c2 && c2.Contains("fw_auto"), "fw_auto 가 true/false 가 아니면 오류");
            foreach (var bad in new[] { "\"a b\"", "\"../x\"", "true" })
                ctx.Check(CfgErr("{ \"cables\": { \"A1\": { \"fw_cfg\": " + bad + " } } }") is string c3 && c3.Contains("fw_cfg"), "fw_cfg 이름 형식 오류: " + bad);
        }
    }
}
