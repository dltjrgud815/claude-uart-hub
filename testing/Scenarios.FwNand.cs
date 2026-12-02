// `uart fw <포트> <빌드 폴더>`(제품 프로필 fw_nand) 시나리오: fw_nand 파싱·검증 · 보드 이름으로 규칙 고르기 · FwNandPlan(파일 고르기·모드·빌드 폴더·
// --parts 나누기·dest_dir 에 남은 이미지/트리거·여유 공간). 보드·LAN·updater 가 필요한 흐름 자체는 실보드에서 시험한다.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UartHub.Testing
{
    internal static class FwNandScenarios
    {
        // 가상 제품(이름은 설명용 — 공개 저장소에 제품 문자열을 넣지 않는다)
        static readonly (string k, string v)[] Base =
        {
            ("board_re", "\"^evb-x$\""),
            ("cfg", "\"cfg_evb_x_1g\""),
            ("cfg_file_re", "\"^buildinfo_(\\\\w+)\\\\.txt$\""),
            ("files", "[\"dtb.img\", \"boot.img\", \"kernel.img\", \"rootfs.img\"]"),
            ("parts", "{ \"dtb\": \"dtb.img\", \"boot\": \"boot.img\", \"kernel\": \"kernel.img\", \"rootfs\": \"rootfs.img\" }"),
            ("single_modes", "{ \"kernel.img\": \"kernel\", \"dtb.img\": \"dtb\", \"loader.img\": \"loader\" }"),
            ("multi_needs_any", "[\"dtb.img\", \"kernel.img\", \"rootfs.img\", \"loader.img\"]"),
            ("loader_file", "\"boot0/loader.img\""),
            ("never_files", "[\"autorun.bin\", \"update.txt\"]"),
            ("never_re", "\"_fw_.*\\\\.pkg$\""),
            ("dest_dir", "\"/media/card\""),
            ("write_cmd", "\"updater debug\""),
            ("done_re", "\"\\\\[done\\\\]\""),
        };

        static string RuleJson(params (string k, string v)[] over)
        {
            var d = Base.ToDictionary(x => x.k, x => x.v);
            foreach (var (k, v) in over) { if (v == null) d.Remove(k); else d[k] = v; }
            return "{" + string.Join(", ", d.Select(kv => "\"" + kv.Key + "\": " + kv.Value)) + "}";
        }

        static string Err(params (string k, string v)[] over)
        {
            try { ProductProfile.Parse("{ \"fw_nand\": [" + RuleJson(over) + "] }"); return null; }
            catch (ProductProfile.ProfileException e) { return e.Message; }
        }

        static string Sel(ProductProfile.FwNandRule r, string single, string parts, bool loader, out FwNandPlan.Pick p)
        {
            p = FwNandPlan.Select(r, single, FwNandPlan.SplitParts(parts), loader, out string why);
            return why;
        }

        [Scenario("fw-nand-plan", "uart fw 빌드 폴더: fw_nand 파싱(필수 키·이름·겹침·parts/single_modes/multi_needs_any 참조·loader_file 경로·기본값) · 보드로 규칙 고르기 · " +
                                  "FwNandPlan(파일 고르기·단일/다중 모드·로더·빌드 폴더·--parts·남은 이미지/트리거·여유 공간)",
                  Order = 7, TimeoutS = 30)]
        public static void FwNandPlanScenario(ScenarioContext ctx)
        {
            // ---- 파싱
            var p = ProductProfile.Parse("{ \"fw_nand\": [" + RuleJson() + "] }");
            var r = p.FwNandFor("evb-x");
            ctx.Check(p.FwNand.Count == 1 && r != null && p.FwNandFor("evb-y") == null && ProductProfile.Generic.FwNandFor("evb-x") == null, "정상 규칙·보드 이름으로 고르기");
            ctx.Check(r.Files.Count == 4 && r.Parts["kernel"] == "kernel.img" && r.SingleModes["loader.img"] == "loader" && r.LoaderName == "loader.img" && r.DestDir == "/media/card",
                      "files·parts·single_modes·loader_file(이름)·dest_dir");
            ctx.Check(r.ToolsCheck == "true" && r.IdleCheck == "true" && r.RebootCmd == "sync;reboot -f" && r.VersionCmd == "cat /proc/version" && r.WriteTimeoutS == 300 && r.UpdateTimeoutS == 240,
                      "선택 키 기본값");
            ctx.Check(r.IsNever("autorun.bin") && r.IsNever("evb-x_fw_v1.2.pkg") && !r.IsNever("kernel.img") && !r.IsNever("notes.txt"), "never_files·never_re");

            string miss = Err(("files", null), ("write_cmd", null), ("done_re", null));
            ctx.Check(miss != null && miss.Contains("files") && miss.Contains("write_cmd") && miss.Contains("done_re"), "필수 키(files·write_cmd·done_re) 없으면 오류: " + miss);
            ctx.Check(Err(("files", "[]")) is string e0 && e0.Contains("files"), "files 가 비면 오류");
            ctx.Check(Err(("files", "[\"a b.img\"]")) is string e1 && e1.Contains("files"), "파일 이름은 셸에 그대로 넣어도 되는 글자만");
            ctx.Check(Err(("files", "[\"a.img\", \"a.img\"]")) is string e2 && e2.Contains("a.img"), "같은 이름 두 번 거부");
            ctx.Check(Err(("never_files", "[\"kernel.img\"]")) is string e3 && e3.Contains("never_files"), "never_files 가 올리는 파일과 겹치면 오류");
            ctx.Check(Err(("never_files", "[\"loader.img\"]")) is string e3b && e3b.Contains("never_files"), "never_files 가 로더 이름과 겹쳐도 오류");
            ctx.Check(Err(("parts", "{ \"x\": \"nope.img\" }")) is string e4 && e4.Contains("parts.x"), "parts 가 files 에 없는 파일을 가리키면 오류");
            ctx.Check(Err(("parts", "{ \"Bad Name\": \"kernel.img\" }")) is string e4b && e4b.Contains("parts"), "parts 이름 규칙");
            ctx.Check(Err(("single_modes", "{ \"nope.img\": \"x\" }")) is string e5 && e5.Contains("single_modes"), "single_modes 가 모르는 파일이면 오류");
            ctx.Check(Err(("single_modes", "{ \"kernel.img\": \"k; rm\" }")) is string e5b && e5b.Contains("single_modes"), "모드 인자는 영문 소문자·숫자만");
            ctx.Check(Err(("multi_needs_any", "[\"nope.img\"]")) is string e6 && e6.Contains("multi_needs_any"), "multi_needs_any 가 모르는 파일이면 오류");
            foreach (var bad in new[] { "\"/abs/loader.img\"", "\"../loader.img\"", "\"boot0/../loader.img\"", "\"boot0//loader.img\"" })
                ctx.Check(Err(("loader_file", bad)) is string e7 && e7.Contains("loader_file"), "안전하지 않은 loader_file 거부: " + bad);
            ctx.Check(Err(("loader_file", "\"kernel.img\"")) is string e7b && e7b.Contains("loader_file"), "loader_file 이름이 files 에 있으면 오류(로더는 --loader 일 때만)");
            ctx.Check(Err(("dest_dir", "\"/media\"")) is string e8 && e8.Contains("dest_dir"), "dest_dir 은 두 단계 이상");
            ctx.Check(Err(("done_re", "\"(\"")) is string e9 && e9.Contains("done_re"), "done_re 정규식 오류");
            ctx.Check(Err(("write_cmd", "\"a\\nb\"")) is string e10 && e10.Contains("write_cmd"), "명령은 한 줄");
            ctx.Check(Err(("write_timeout_s", "10")) is string e11 && e11.Contains("write_timeout_s"), "write_timeout_s 범위");
            ctx.Check(Err(("zzz", "1")) is string e12 && e12.Contains("zzz"), "알 수 없는 키 거부");
            ctx.Check(Err(("cfg_file_re", "\"^buildinfo\\\\.txt$\"")) is string e13 && e13.Contains("cfg_file_re"), "cfg_file_re 에 묶음 ( ) 필요");

            // ---- 파일 고르기
            ctx.Check(Sel(r, null, null, false, out var a) == null && a.Rel.SequenceEqual(r.Files) && a.Mode == null && !a.Loader, "폴더 → files 전부, 다중 모드");
            ctx.Check(Sel(r, null, null, true, out var b) == null && b.Rel.Count == 5 && b.Rel.Last() == "boot0/loader.img" && b.Loader && b.Mode == null, "폴더 + --loader → 로더를 더함(다중)");
            ctx.Check(Sel(r, null, "kernel", false, out var k) == null && k.Rel.SequenceEqual(new[] { "kernel.img" }) && k.Mode == "kernel", "--parts 하나 + 단일 모드 있음 → 단일 모드");
            ctx.Check(Sel(r, null, "kernel,rootfs,kernel", false, out var kr) == null && kr.Rel.SequenceEqual(new[] { "kernel.img", "rootfs.img" }) && kr.Mode == null, "--parts 여럿(중복 제거) → 다중 모드");
            ctx.Check(Sel(r, null, "rootfs", false, out var rf) == null && rf.Mode == null && rf.Rel.Count == 1, "하나여도 single_modes 에 없으면 다중 모드");
            string w1 = Sel(r, null, "boot", false, out _);
            ctx.Check(w1 != null && w1.Contains("dtb.img"), "다중 모드인데 multi_needs_any 가 없으면 거부: " + w1);
            ctx.Check(Sel(r, null, "kernel,zzz", false, out _) is string w2 && w2.Contains("zzz") && w2.Contains("kernel"), "모르는 --parts 이름 거부(아는 이름 목록)");
            ctx.Check(FwNandPlan.SplitParts("a,,b") == null && FwNandPlan.SplitParts(" a , b ").SequenceEqual(new[] { "a", "b" }) && FwNandPlan.SplitParts(null).Count == 0, "--parts 나누기(빈 항목 거부)");
            ctx.Check(Sel(r, "kernel.img", null, false, out var s1) == null && s1.Rel.SequenceEqual(new[] { "kernel.img" }) && s1.Mode == "kernel", "파일 하나 → 그 파일, 단일 모드");
            ctx.Check(Sel(r, "kernel.img", "rootfs", false, out _) is string w3 && w3.Contains("--parts"), "파일 하나 + --parts 거부");
            ctx.Check(Sel(r, "kernel.img", null, true, out _) is string w4 && w4.Contains("--loader"), "로더가 아닌 파일 하나 + --loader 거부");
            ctx.Check(Sel(r, "loader.img", null, false, out _) is string w5 && w5.Contains("--loader"), "로더 파일은 --loader 없으면 거부");
            ctx.Check(Sel(r, "loader.img", null, true, out var ld) == null && ld.Rel.SequenceEqual(new[] { "boot0/loader.img" }) && ld.Mode == "loader" && ld.Loader, "로더 파일 + --loader → 로더 단일 모드");
            ctx.Check(Sel(r, "notes.txt", null, false, out _) is string w6 && w6.Contains("notes.txt"), "규칙에 없는 파일 거부");
            var noLd = ProductProfile.Parse("{ \"fw_nand\": [" + RuleJson(("loader_file", null), ("single_modes", "{ \"kernel.img\": \"kernel\" }"), ("multi_needs_any", null)) + "] }").FwNandFor("evb-x");
            ctx.Check(Sel(noLd, null, null, true, out _) is string w7 && w7.Contains("loader_file") && Sel(noLd, null, "boot", false, out var nb) == null && nb.Mode == null, "loader_file 없는 규칙의 --loader 거부 · multi_needs_any 없으면 무엇이든 다중");

            // ---- 빌드 폴더(파일을 주면 그 폴더, loader_file 자리의 로더면 그 위)
            string root = Path.Combine(Path.GetTempPath(), "uh_nand_build");
            ctx.Check(FwNandPlan.Root(root, true, r) == root && FwNandPlan.Root(root + Path.DirectorySeparatorChar, true, r) == root, "폴더는 그대로(끝 구분자 제거)");
            ctx.Check(FwNandPlan.Root(Path.Combine(root, "kernel.img"), false, r) == root, "이미지 파일 → 그 폴더");
            ctx.Check(FwNandPlan.Root(Path.Combine(root, "boot0", "loader.img"), false, r) == root, "loader_file 자리(boot0/)의 로더 → 빌드 폴더");
            ctx.Check(FwNandPlan.Root(Path.Combine(root, "other", "loader.img"), false, r) == Path.Combine(root, "other"), "다른 폴더의 로더 → 그 폴더");

            // ---- dest_dir 에 남은 것·여유 공간
            var left = FwNandPlan.Leftovers(new[] { "kernel.img", " notes.txt", "loader.img", "update.txt", "evb-x_fw_v1.0.pkg", "", "uhlan", null }, r);
            ctx.Check(left.SequenceEqual(new[] { "kernel.img", "loader.img", "update.txt", "evb-x_fw_v1.0.pkg" }), "남은 이미지·로더·never_files·never_re: " + string.Join(",", left));
            ctx.Check(FwNandPlan.NeedKb(0) == 8192 && FwNandPlan.NeedKb(1) == 8193 && FwNandPlan.NeedKb(1024 * 1024) == 1024 + 8192, "여유 공간 = 합계 + 8MiB");
            ctx.Check(FwNandPlan.BoardName("boot0/loader.img") == "loader.img" && FwNandPlan.BoardName("kernel.img") == "kernel.img", "보드에는 이름만");
            var leftCi = FwNandPlan.Leftovers(new[] { "KERNEL.IMG", "Loader.Img", "AUTORUN.BIN", "EVB-X_FW_V2.0.PKG", "Notes.txt" }, r);
            ctx.Check(leftCi.SequenceEqual(new[] { "KERNEL.IMG", "Loader.Img", "AUTORUN.BIN", "EVB-X_FW_V2.0.PKG" }), "SD(FAT)는 대소문자를 가리지 않음 — 남은 것도 대소문자 무시: " + string.Join(",", leftCi));
            var fwRe = new System.Text.RegularExpressions.Regex(@"^evb-x_fw_v\d+\.\d+\.bin$");
            ctx.Check(FwNandPlan.Leftovers(new[] { "EVB-X_FW_V1.2.BIN", "x" }, r, fwRe).SequenceEqual(new[] { "EVB-X_FW_V1.2.BIN" }), "같은 보드 fw.file_re(.dat 트리거)도 남은 것");
            ctx.Check(FwPlan.Leftovers(new[] { "kernel.img", "EVB-X_FW_V1.2.BIN", "a" }, fwRe, r).SequenceEqual(new[] { "kernel.img", "EVB-X_FW_V1.2.BIN" }) && FwPlan.Leftovers(new[] { "kernel.img" }, fwRe).Count == 0,
                      "FW 파일 경로 점검도 같은 dest_dir 의 fw_nand 이미지·트리거를 남은 것으로 봄(규칙을 줄 때만)");
            ctx.Check(FwNandPlan.IsReleaseFolder(new[] { "Image.bin", "evb-x_fw_v1.20.bin" }, fwRe) && !FwNandPlan.IsReleaseFolder(new[] { "kernel.img" }, fwRe) && !FwNandPlan.IsReleaseFolder(new[] { "evb-x_fw_v1.20.bin" }, null),
                      "릴리스 폴더 알아보기(fw.file_re 파일이 있음)");
            string drive = Path.GetPathRoot(Path.GetTempPath());
            ctx.Check(FwNandPlan.TrimDir(drive) == drive && FwNandPlan.TrimDir(Path.Combine(root, "x") + Path.DirectorySeparatorChar) == Path.Combine(root, "x"), "드라이브 루트는 끝 구분자를 떼지 않음(" + drive + ")");

            // ---- 프로필 검증(리뷰 반영)
            ctx.Check(Err(("never_re", "\"\\\\.img$\"")) is string n1 && n1.Contains("never_re") && n1.Contains("kernel.img"), "never_re 가 올리는 파일에 맞으면 오류");
            ctx.Check(Err(("never_files", "[\"KERNEL.IMG\"]")) is string n2 && n2.Contains("never_files"), "never_files 겹침도 대소문자 무시");
            ctx.Check(Err(("tools_check", "\"a\\tb\"")) is string n3 && n3.Contains("tools_check"), "명령에 제어문자(탭) 거부");
            ctx.Check(Err(("version_cmd", "\"" + new string('x', 701) + "\"")) is string n4 && n4.Contains("version_cmd"), "run 으로 보내는 명령은 700B 까지");
            ctx.Check(Err(("write_cmd", "\"" + new string('x', 2000) + "\"")) == null, "스크립트에 넣는 write_cmd 는 길이 제한 없음");
            string n5 = Err(("dest_dir", "\"/media\""));
            ctx.Check(n5 != null && n5.Contains("dest_dir") && !n5.Contains("single_modes") && !n5.Contains("multi_needs_any"), "다른 오류가 있어도 로더 이름 때문에 엉뚱한 오류가 붙지 않음: " + n5);
            var wr = ProductProfile.Parse("{ \"fw_nand\": [" + RuleJson(("write_check", "\"grep -q guard /proc/mounts\""), ("write_restore", "\"umount /x\"")) + "] }").FwNandFor("evb-x");
            ctx.Check(wr.WriteCheck == "grep -q guard /proc/mounts" && wr.WriteRestore == "umount /x" && r.WriteCheck == null && r.WriteRestore == null, "write_check·write_restore");
            string fwJson = "{ \"board_re\": \"^evb-x$\", \"cfg\": \"cfg_evb_x_1g\", \"cfg_file_re\": \"^buildinfo_(\\\\w+)\\\\.txt$\", \"dest_dir\": \"/media/card\", \"file_re\": \"\\\\.img$\" }";
            string cross = null;
            try { ProductProfile.Parse("{ \"fw\": [" + fwJson + "], \"fw_nand\": [" + RuleJson() + "] }"); } catch (ProductProfile.ProfileException e) { cross = e.Message; }
            ctx.Check(cross != null && cross.Contains("fw.file_re") && cross.Contains("kernel.img"), "같은 보드의 fw.file_re 가 fw_nand 이미지 이름에 맞으면 오류: " + cross);

            // ---- 쓰기 스크립트(N2)
            ctx.Check(FwNandScript.ProcName("PATH=/tmp/w:$PATH /usr/sbin/updater debug") == "updater" && FwNandScript.ProcName("updater") == "updater" && FwNandScript.ProcName("A=1 B=2") == null
                      && FwNandScript.ProcName("x=1 /bin/a;b") == null, "updater 이름 = VAR=값 이 아닌 첫 낱말의 basename");
            var rs = ProductProfile.Parse("{ \"fw_nand\": [" + RuleJson(("write_prepare", "\"mkdir -p /tmp/w\""), ("write_check", "\"grep -q guard /proc/mounts\""), ("dry_run_args", "\"nowrite\""),
                                                                        ("fail_re", "\"\\\\[ERR\\\\]|can't\""), ("write_timeout_s", "120")) + "] }").FwNandFor("evb-x");
            string multi = FwNandScript.Build(rs, null, true), single = FwNandScript.Build(rs, "kernel", false);
            ctx.Check(multi.Contains("( updater debug nowrite >$L 2>&1; rc=$?; printf '\\nUHFW_RC=%s\\n' \"$rc\" >>$L ) &") && multi.Contains("grep -qE -e '\\[done\\]' $L && { st done; exit 0; }")
                      && multi.Contains("{ mkdir -p /tmp/w; }") && multi.Contains("{ grep -q guard /proc/mounts; }") && multi.Contains("-lt 120 ]; do") && !multi.Contains("[ \"$r\" = 0 ]")
                      && multi.Contains("up(){ cut -d. -f1 /proc/uptime; }") && !multi.Contains("date +%s"),
                      "다중 모드 dry-run 스크립트: dry_run_args·done_re 완료(grep -e)·준비·확인·한도(uptime — 단조)·종료코드 줄은 printf 로 새 줄에");
            ctx.Check(multi.Contains("[ -n \"$1\" ] && [ $(up) -le \"$1\" ] || exit 33") && multi.IndexOf("exit 33", StringComparison.Ordinal) < multi.IndexOf("st prepare", StringComparison.Ordinal)
                      && multi.Contains("echo $$ >$W/pid;trap 'rm -f $W/pid' EXIT"),
                      "시작 기한(첫 인자, 보드 uptime) 이 지났으면 아무것도 하지 않고 끝남 · pid 파일");
            ctx.Check(multi.Contains("st(){ echo \"$1\" >$S.t && mv $S.t $S; }") && multi.Contains("-lt " + FwNandScript.PrepLimitS + " ] || { st prepare_timeout; exit 32; }")
                      && multi.IndexOf("st prepare_timeout", StringComparison.Ordinal) < multi.IndexOf("st writing", StringComparison.Ordinal),
                      "상태는 바꿔치기(mv)로 쓰고, 준비가 한도를 넘으면 updater 를 띄우지 않음");
            ctx.Check(single.Contains("( updater debug kernel >$L 2>&1;") && !single.Contains("nowrite") && !single.Contains("[done]") && single.Contains("[ \"$r\" = 0 ] && { st done; exit 0; }"),
                      "단일 모드 스크립트: 모드 인자·종료코드 0 = 완료(done_re 안 씀)");
            ctx.Check(multi.Contains("grep -qE -e '\\[ERR\\]|can'\\''t' $L") && multi.IndexOf("st failed", StringComparison.Ordinal) < multi.IndexOf("st done", StringComparison.Ordinal),
                      "fail_re 는 작은따옴표 이스케이프·done 보다 먼저 검사");
            ctx.Check(multi.IndexOf('\r') < 0 && multi.StartsWith("#!/bin/sh\n", StringComparison.Ordinal) && FwNandScript.Build(r, null, false).Contains("{ :; }") && FwNandScript.Build(r, null, false).Contains("{ true; }"),
                      "LF 만·기본 준비 ':'·기본 확인 'true'");
            bool threw = false;
            try { FwNandScript.Build(r, null, true); } catch (InvalidOperationException) { threw = true; }
            ctx.Check(threw, "dry_run_args 가 없는 규칙으로 dry-run 스크립트를 만들면 예외(실제로 쓰게 되므로)");
            ctx.Check(Err(("dry_run_args", "\"nowrite; rm -rf /\"")) is string d1 && d1.Contains("dry_run_args") && Err(("dry_run_args", "\"nowrite x=1\"")) == null, "dry_run_args 는 영문·숫자·공백·. _ = - 만");
            var rk = ProductProfile.Parse("{ \"fw_nand\": [" + RuleJson(("dry_run_args", "\"nowrite\""), ("dry_run_check", "\"updater help | grep -q nowrite\""), ("recovery_off", "\"recov off\"")) + "] }").FwNandFor("evb-x");
            ctx.Check(rk.DryRunCheck == "updater help | grep -q nowrite" && rk.RecoveryOff == "recov off", "dry_run_check·recovery_off");

            // ---- 상태 읽기·판정
            var p1 = FwNandScript.ParsePoll(new[] { "noise", "UHS=writing P=1 U=1 UHE", "UHL=[do_x] ++" });
            var p2 = FwNandScript.ParsePoll(new[] { "UHS=none P=0 U=0 UHE" });
            var p3 = FwNandScript.ParsePoll(new[] { "UH[  12.3] UBIFS error", "S=writing P=1 U=1 UHE" });
            var p4 = FwNandScript.ParsePoll(new[] { "UHS=exited 1 P=0 U=0 UHE" });
            ctx.Check(p1.Valid && p1.State == "writing" && p1.Scripts == 1 && p1.Updater && p1.Last == "[do_x] ++" && p2.Valid && p2.State == "none" && !p3.Valid && p4.State == "exited 1",
                      "상태 줄(UHS= … UHE): 끼어든 커널 줄로 갈라진 줄은 무효(다음 차례에), 값에 빈칸 있는 상태");
            string pc = FwNandScript.PollCmd("updater");
            ctx.Check(pc.Contains("pidof updater") && !FwNandScript.PollCmd(null).Contains("pidof") && pc.Contains("'[u]hfw_nand\\.sh'") && pc.Contains("grep -q uhfw_nand /proc/$q/cmdline")
                      && pc.IndexOf("pidof", StringComparison.Ordinal) < pc.IndexOf("cat /tmp/uhfw/state", StringComparison.Ordinal) && pc.IndexOf("ps|", StringComparison.Ordinal) < pc.IndexOf("cat /tmp/uhfw/state", StringComparison.Ordinal),
                      "상태 확인 명령: 스크립트(pid 파일·ps)·updater 를 먼저, 상태 파일을 나중에");
            FwNandScript.Poll P(string st, int sc, bool up) => new FwNandScript.Poll { Valid = true, State = st, Scripts = sc, Updater = up };
            ctx.Check(FwNandScript.Judge(P("done", 0, true), true, 5) == "done" && FwNandScript.Judge(P("exited 3", 0, false), true, 5) == "exited 3"
                      && FwNandScript.Judge(P("writing", 1, true), true, 500) == null && FwNandScript.Judge(P("prepare", 1, false), true, 5) == null,
                      "판정: 끝 상태는 그대로, 돌고 있으면 기다림");
            ctx.Check(FwNandScript.Judge(P("writing", 0, false), true, 5) == "lost" && FwNandScript.Judge(P("prepare", 0, false), true, 5) == "died_prepare",
                      "판정: 상태가 있는데 아무것도 안 돎 → writing 이면 lost(N8 쪽), prepare 면 died_prepare(NAND 그대로)");
            ctx.Check(FwNandScript.Judge(P("none", 0, false), true, 5) == "lost" && FwNandScript.Judge(P("none", 0, false), false, 5) == null && FwNandScript.Judge(P("none", 0, false), false, 11) == "not_started"
                      && FwNandScript.Judge(P("none", 1, false), false, 60) == null && FwNandScript.Judge(new FwNandScript.Poll { State = "none" }, false, 60) == null,
                      "판정: 상태 파일이 사라짐 → 봤던 적이 있으면 lost(재부팅 등), 처음부터 없고 10초 지나도 아무것도 안 돌면 not_started, 무효 줄은 기다림");
            ctx.Check(FwNandScript.IsTerminal("done") && FwNandScript.IsTerminal("exited 1") && FwNandScript.IsTerminal("prepare_timeout") && !FwNandScript.IsTerminal("writing") && !FwNandScript.IsTerminal("prepare") && !FwNandScript.IsTerminal("none"),
                      "끝난 상태");
            ctx.Check(FwNandScript.IsBeforeUpdater("not_started") && FwNandScript.IsBeforeUpdater("check_failed") && FwNandScript.IsBeforeUpdater("prepare_stuck") && FwNandScript.IsBeforeUpdater("syntax")
                      && !FwNandScript.IsBeforeUpdater("lost") && !FwNandScript.IsBeforeUpdater("exited 1") && !FwNandScript.IsBeforeUpdater("rebooted") && !FwNandScript.IsBeforeUpdater("hub_timeout"),
                      "updater 를 띄우기 전(NAND 그대로) / 돌았을 수 있음 구분");
            var bz = FwNandScript.ParseBusy(new[] { "x", "UHB U=0 P=0 S=none" });
            var bz2 = FwNandScript.ParseBusy(new[] { "UHB U=1 P=2 S=exited 1" });
            ctx.Check(bz.HasValue && !bz.Value.updater && bz.Value.scripts == 0 && bz.Value.state == "none" && bz2.Value.updater && bz2.Value.scripts == 2 && bz2.Value.state == "exited 1"
                      && FwNandScript.ParseBusy(new[] { "garbage" }) == null && FwNandScript.BusyCheckCmd("updater").Contains("pidof updater"), "앞선 쓰기 흔적 읽기");
            string kill = FwNandScript.KillCmd("updater");
            ctx.Check(kill.IndexOf("kill $(pidof updater)", StringComparison.Ordinal) < kill.IndexOf("/tmp/uhfw/pid", StringComparison.Ordinal) && kill.IndexOf("kill $(pidof updater)", StringComparison.Ordinal) < kill.IndexOf("[u]hfw_nand", StringComparison.Ordinal)
                      && kill.Contains("kill -9 $(pidof updater)") && kill.Contains("Z (zombie)") && kill.EndsWith("a&&echo UH_KILL=left||echo UH_KILL=ok", StringComparison.Ordinal)
                      && !FwNandScript.KillCmd(null).Contains("pidof") && FwNandScript.KillCmd(null).Contains("a(){ false;}") && LanPlan.FitsRun(kill),
                      "끝내기: updater 먼저(부모가 거두게), 스크립트 다음, 8초 뒤 kill -9, 좀비는 산 것으로 안 봄, 끝 표지");
            ctx.Check(FwNandScript.KillOk(new[] { "x", "UH_KILL=ok" }) && !FwNandScript.KillOk(new[] { "UH_KILL=left" }) && !FwNandScript.KillOk(null), "끝냄 확인 읽기");
            ctx.Check(FwNandScript.PollCmd("updater").Contains("Z (zombie)") && FwNandScript.BusyCheckCmd("updater").Contains("Z (zombie)"), "상태·흔적 확인도 좀비는 뺌");
            string rm = FwNandScript.RemoveCmd("/media/card/in", "/media/card", new[] { "a.img", "b.img" }, true);
            ctx.Check(rm == "cd /media/card/in && rm -f a.img.part b.img.part uhfw_nand.sh; cd /media/card && rm -f a.img b.img; sync; c=0;for n in a.img b.img;do [ -e /media/card/$n ]&&{ echo UHLEFT=$n;c=$((c+1));};done;echo UH_LEFT_N=$c"
                      && !FwNandScript.RemoveCmd("/i", "/d/x", new[] { "a" }, false).Contains("cd /d/x &&"), "지우기 명령(놓은 것은 dest 에서, 이름마다 [ -e ] 로 확인·끝 표지 수)");
            var lf1 = FwNandScript.ParseLeft(new[] { "UHLEFT=a.img", "UH_LEFT_N=1" });
            var lf2 = FwNandScript.ParseLeft(new[] { "UHLE[ 12.3] x", "FT=a.img", "UH_LEFT_N=1" });
            var lf3 = FwNandScript.ParseLeft(new[] { "UH_LEFT_N=0" });
            var lf4 = FwNandScript.ParseLeft(new[] { "UHLEFT=a.img", "UH_LEFT_[ 1.2] x" });
            ctx.Check(lf1.count == 1 && lf1.names.SequenceEqual(new[] { "a.img" }) && lf2.count == 1 && lf2.names.Count == 0 && lf3.count == 0 && lf4.count == -1,
                      "남은 것 읽기: 이름 줄이 깨져도 수로 앎, 끝 표지가 깨지면 -1(확인 못 함)");
            ctx.Check(FwNandScript.TimeoutEnd(true, "prepare", 1, false) == "prepare_stuck" && FwNandScript.TimeoutEnd(false, "prepare", 1, false) == "hub_timeout"
                      && FwNandScript.TimeoutEnd(true, "none", 0, false) == "hub_timeout" && FwNandScript.TimeoutEnd(true, "writing", 1, true) == "hub_timeout" && FwNandScript.TimeoutEnd(true, "prepare", 0, false) == "hub_timeout",
                      "시간 한도 판정: 마지막에 읽은 상태가 prepare 이고 스크립트가 돌 때만 prepare_stuck(나머지는 updater 가 돌았을 수 있음)");
            ctx.Check(FwNandPlan.PlaceCmd("/in", "/d", new[] { "a", "b" }) == "cd /in && mv a.part /d/a && mv b.part /d/b && sync"
                      && LanPlan.FitsRun(FwNandPlan.PlaceCmd("/mnt/x/uhlan/inbox", "/mnt/x", Enumerable.Range(0, 8).Select(k => "partition_image_" + k + ".bin")))
                      && !LanPlan.FitsRun(FwNandPlan.PlaceCmd("/mnt/x/uhlan/inbox", "/mnt/x", Enumerable.Range(0, 20).Select(k => "partition_image_long_name_" + k + ".bin"))),
                      "놓기 명령·run 한도 미리 계산");
            // 셸 동작 확인용으로 스크립트를 남긴다(WSL 에서 sh 로 돌려 본다)
            try
            {
                string dump = Path.Combine(Path.GetTempPath(), "uh_nand_scripts");
                Directory.CreateDirectory(dump);
                File.WriteAllText(Path.Combine(dump, "multi.sh"), multi);
                File.WriteAllText(Path.Combine(dump, "single.sh"), single);
            }
            catch (Exception) { }
        }
    }
}
