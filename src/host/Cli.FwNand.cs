// `uart fw <c> <빌드 폴더|그 안의 파일> [--parts a,b] [--loader] [--dry-run] [--check] [--json]` — 빌드 결과의 파티션 이미지를 보드 updater 로 굽기(제품 프로필 fw_nand).
//
//   `uart fw` 입구는 하나다. 폴더를 주거나 fw_nand.files·loader_file 이름의 파일을 주면 이 경로, fw.file_re 에 맞는 파일(.dat 등)은 Cli.Fw.cs 의 기존 경로.
//   보드에서 칠 명령·파일 이름·트리거 이름은 전부 제품 프로필에서 온다. 이 파일은 순서만 안다.
//   점검(--check): 대상·규칙·잠금 → 고를 파일(폴더 = --parts 또는 files 전부(+ --loader 면 loader_file), 파일 = 그 하나)·PC md5
//         → 구성 대조(빌드 폴더의 cfg_file_re) → 경로(LAN 통로만) → 보드 점검(tools_check·idle_check·inbox 여유·dest_dir 에 남은 이미지/트리거·버전).
//   --dry-run(N2): 점검 → 확인 창 → 전송·대조·놓기 → updater 를 dry_run_args 로(NAND 안 씀) → 정리·write_restore(Cli.FwNandWrite.cs). 재부팅 없음.
//   실제 굽기(N3, 옵션 없이): 점검 → 확인 창 → 전송·대조·놓기 → updater 로 NAND 쓰기 → 정리(올린 파일 지움 확인) → reboot_cmd → 부팅·버전 → LAN 복구
//         (Cli.FwNandReboot.cs). 쓰기 실패·시간 초과는 설계 N8 — 지우지도 재부팅하지도 않는다.
//   릴리스 폴더(fw.file_re 에 맞는 FW 파일이 든 폴더)는 받지 않는다 — 그 폴더는 FW 파일을 주는 기존 경로로.
//   모드: 파일 하나 + single_modes 에 있으면 그 단일 모드(updater 가 돌아옴), 그 밖은 다중 모드(updater 가 돌아오지 않고 사용자 영역도 지울 수 있음 — 규칙 주석).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace UartHub
{
    /// <summary>fw_nand 의 순수 계산(시험에서 직접 부른다).</summary>
    public static class FwNandPlan
    {
        /// <summary>고른 결과: Rel = 빌드 폴더 기준 상대 경로('/' 구분, 보드에는 마지막 이름으로 놓음) · Mode = 단일 모드 인자(null = 다중 모드).</summary>
        public sealed class Pick
        {
            public List<string> Rel = new List<string>();
            public string Mode;
            public bool Loader;
        }

        /// <summary>보드에 놓는 이름(상대 경로의 마지막 부분).</summary>
        public static string BoardName(string rel) => rel.Substring(rel.LastIndexOf('/') + 1);

        /// <summary>--parts 값("kernel,rootfs") → 이름 목록. 빈 항목이 있으면 null.</summary>
        public static List<string> SplitParts(string v)
        {
            if (v == null) return new List<string>();
            var l = v.Split(',').Select(x => x.Trim()).ToList();
            return l.Any(x => x.Length == 0) ? null : l.Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// 올릴 파일 고르기. singleName = 파일 하나를 줬을 때 그 이름(폴더면 null). 못 고르면 null 과 이유.
        ///   폴더: --parts 이름(parts) → 파일, 없으면 files 전부. --loader 면 loader_file 을 더한다.
        ///   파일: files 의 이름이면 그것만(--parts·--loader 와 함께 쓰지 않음), loader_file 이름이면 --loader 가 있어야 한다.
        ///   모드: 하나뿐이고 single_modes 에 있으면 그 모드, 아니면 다중 모드(multi_needs_any 가 있으면 그중 하나는 있어야 함).
        /// </summary>
        public static Pick Select(ProductProfile.FwNandRule r, string singleName, IList<string> parts, bool loader, out string why)
        {
            why = null;
            var p = new Pick();
            if (singleName != null)
            {
                if (parts != null && parts.Count > 0)
                { why = L.T("파일 하나를 줄 때는 --parts 를 쓰지 않음(빌드 폴더를 주고 --parts 로 고를 것)", "Do not use --parts with a single file (give the build folder and pick with --parts)"); return null; }
                if (r.LoaderName != null && singleName == r.LoaderName)
                {
                    if (!loader) { why = L.T("로더 파일은 --loader 를 함께 줘야 굽는다(잘못된 로더는 콘솔로 되살릴 수 없음)", "A loader file is written only with --loader (a wrong loader cannot be recovered from the console)"); return null; }
                    p.Rel.Add(r.LoaderFile);
                }
                else if (r.Files.Contains(singleName))
                {
                    if (loader) { why = L.T("--loader 는 빌드 폴더나 로더 파일 하나와만 씀", "--loader goes only with the build folder or the loader file alone"); return null; }
                    p.Rel.Add(singleName);
                }
                else { why = L.T("'" + singleName + "' 은 fw_nand.files·loader_file 에 없는 파일", "'" + singleName + "' is not in fw_nand.files or loader_file"); return null; }
            }
            else
            {
                if (parts != null && parts.Count > 0)
                {
                    foreach (var n in parts)
                    {
                        if (!r.Parts.TryGetValue(n, out var f))
                        { why = L.T("모르는 --parts 이름 '" + n + "'(" + string.Join(",", r.Parts.Keys) + ")", "Unknown --parts name '" + n + "' (" + string.Join(",", r.Parts.Keys) + ")"); return null; }
                        if (!p.Rel.Contains(f)) p.Rel.Add(f);
                    }
                }
                else p.Rel.AddRange(r.Files);
                if (loader)
                {
                    if (r.LoaderFile == null) { why = L.T("이 보드 규칙에는 loader_file 이 없음 — --loader 를 쓸 수 없음", "This board rule has no loader_file — --loader cannot be used"); return null; }
                    p.Rel.Add(r.LoaderFile);
                }
            }
            p.Loader = r.LoaderFile != null && p.Rel.Contains(r.LoaderFile);
            if (p.Rel.Count == 1) r.SingleModes.TryGetValue(BoardName(p.Rel[0]), out p.Mode);
            if (p.Mode == null && r.MultiNeedsAny.Count > 0 && !p.Rel.Any(x => r.MultiNeedsAny.Contains(BoardName(x))))
            {
                why = L.T("다중 모드는 " + string.Join(", ", r.MultiNeedsAny) + " 중 하나가 있어야 updater 가 굽는다(고른 것: " + string.Join(", ", p.Rel.Select(BoardName)) + ")",
                          "Multi mode needs one of " + string.Join(", ", r.MultiNeedsAny) + " for the updater to write anything (picked: " + string.Join(", ", p.Rel.Select(BoardName)) + ")");
                return null;
            }
            return p;
        }

        /// <summary>끝 구분자를 뗀 경로(드라이브 루트 "C:\" 는 그대로 — 떼면 드라이브 상대 경로가 된다).</summary>
        public static string TrimDir(string path)
        {
            string p = path ?? "";
            string root = null;
            try { root = Path.GetPathRoot(p); } catch (ArgumentException) { }
            return !string.IsNullOrEmpty(root) && root.Length >= p.Length ? p : p.TrimEnd('\\', '/');
        }

        /// <summary>빌드 폴더: 폴더를 줬으면 그것, 파일이면 그 폴더 — loader_file 이 하위 폴더에 있고(예 boot0/) 그 자리의 로더 파일이면 그 위.</summary>
        public static string Root(string path, bool isDir, ProductProfile.FwNandRule r)
        {
            string p = TrimDir(path);
            if (isDir) return p;
            string dir = Path.GetDirectoryName(p) ?? ".";
            if (r.LoaderFile == null || Path.GetFileName(p) != r.LoaderName) return dir;
            var segs = r.LoaderFile.Split('/');
            for (int i = segs.Length - 2; i >= 0; i--)
            {
                if (Path.GetFileName(dir) != segs[i]) return Path.GetDirectoryName(p) ?? ".";
                dir = Path.GetDirectoryName(dir) ?? ".";
            }
            return dir;
        }

        /// <summary>ls -1 출력에서 dest_dir 에 있으면 안 되는 이름: 올리는 이미지 이름(files·loader)과 never_files·never_re(대소문자 무시 — SD 는 FAT). fwFile = 같은 보드 fw.file_re(.dat 트리거).</summary>
        public static List<string> Leftovers(IEnumerable<string> lines, ProductProfile.FwNandRule r, System.Text.RegularExpressions.Regex fwFile = null)
            => FwPlan.Leftovers(lines, fwFile ?? NoMatch, r);

        static readonly System.Text.RegularExpressions.Regex NoMatch = new System.Text.RegularExpressions.Regex("(?!)");

        /// <summary>릴리스 폴더인가(fw.file_re 에 맞는 FW 파일이 있음 — 그 폴더는 FW 파일로 넣는다).</summary>
        public static bool IsReleaseFolder(IEnumerable<string> names, System.Text.RegularExpressions.Regex fwFile)
        {
            if (fwFile == null) return false;
            foreach (var n in names ?? Enumerable.Empty<string>())
            {
                try { if (fwFile.IsMatch(n ?? "")) return true; } catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return true; }
            }
            return false;
        }

        /// <summary>놓기 명령: inbox/&lt;이름&gt;.part → dest/&lt;이름&gt; 전부 + sync.</summary>
        public static string PlaceCmd(string inbox, string dest, IEnumerable<string> names)
            => "cd " + inbox + " && " + string.Join(" && ", names.Select(n => "mv " + n + ".part " + dest + "/" + n)) + " && sync";

        /// <summary>inbox 여유 공간 요구(KiB): 파일 합계 + 8MiB.</summary>
        public static long NeedKb(long total) => (total + 1023) / 1024 + 8 * 1024;
    }

    public static partial class Cli
    {
        sealed class NandFile
        {
            public string Rel, Local, Md5;
            public long Size;
            public string Name => FwNandPlan.BoardName(Rel);
        }

        /// <summary>폴더·이미지 파일을 주면 fw_nand 경로인가. 폴더는 늘 그렇다(규칙이 없으면 거기서 거절). 파일은 fw.file_re 가 아니고 fw_nand 의 이름일 때.</summary>
        static bool FwIsNand(ProductProfile prof, string board, string path)
        {
            if (Directory.Exists(path)) return true;
            string n = Path.GetFileName(FwNandPlan.TrimDir(path));
            var fw = prof.FwFor(board);
            try { if (fw != null && fw.File.IsMatch(n)) return false; } catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { }
            var r = prof.FwNandFor(board);
            return r != null && (r.Files.Contains(n) || (r.LoaderName != null && n == r.LoaderName));
        }

        static int FwNandCmd(ControlServer.ParsedArgs pa, FwCtx c, ProductProfile prof, bool check)
        {
            var r = c.Nand = prof.FwNandFor(c.Board);
            if (r == null)
                throw FwQuit(c, 106, "rejected", "rule", L.T("보드 '" + (c.Board ?? "?") + "' 에 맞는 fw_nand 규칙이 없음(제품 프로필 " + ProductProfile.FileName + ") — 이 보드는 빌드 폴더 굽기를 지원하지 않음",
                                                           "No fw_nand rule matches board '" + (c.Board ?? "?") + "' (product profile " + ProductProfile.FileName + ") — writing a build folder is not supported for this board"));
            c.Dest = r.DestDir;
            c.DryRun = pa.Flags.Contains("--dry-run");
            if (c.DryRun && string.IsNullOrWhiteSpace(r.DryRunArgs))
                throw FwQuit(c, 106, "rejected", "rule", L.T("이 보드 규칙에 dry_run_args 가 없어 --dry-run 을 할 수 없음(인자가 빠지면 updater 가 실제로 쓴다). 보드에는 아무것도 보내지 않았습니다",
                                                           "This board rule has no dry_run_args, so --dry-run is refused (without it the updater would really write). Nothing was sent to the board"));

            // ---- 파일(보드에 보내기 전에 인자부터)
            string path = pa.Pos[1];
            bool isDir = Directory.Exists(path);
            c.Name = Path.GetFileName(FwNandPlan.TrimDir(path));
            pa.Values.TryGetValue("--parts", out string pv);
            var parts = FwNandPlan.SplitParts(pv);
            if (parts == null) throw FwQuit(c, 106, "rejected", "file", L.T("--parts 에 빈 이름이 있음: '" + pv + "'", "--parts has an empty name: '" + pv + "'"));
            var pick = FwNandPlan.Select(r, isDir ? null : c.Name, parts, pa.Flags.Contains("--loader"), out string why);
            if (pick == null) throw FwQuit(c, 106, "rejected", "file", why);
            c.Root = FwNandPlan.Root(path, isDir, r);
            string[] rootNames;
            try { rootNames = Directory.GetFiles(c.Root).Select(Path.GetFileName).ToArray(); }
            catch (Exception e) { throw FwQuit(c, 106, "rejected", "file", L.T("빌드 폴더를 읽지 못함: ", "Cannot list the build folder: ") + e.Message); }
            var fw = prof.FwFor(c.Board);
            if (FwNandPlan.IsReleaseFolder(rootNames, fw?.File))
                throw FwQuit(c, 106, "rejected", "file", L.T("릴리스 폴더(FW 파일 " + fw.FileRe + " 이 있음) — 빌드 폴더 굽기는 빌드 결과 폴더만. 릴리스는 그 FW 파일을 주세요",
                                                           "A release folder (it holds a firmware file " + fw.FileRe + ") — writing a build folder takes only a build output folder. For a release, give its firmware file"));
            c.Mode = pick.Mode;
            c.LoaderOn = pick.Loader;
            var cc = FwLock(c);
            var sw = Stopwatch.StartNew();
            c.NFiles = new List<NandFile>();
            foreach (var rel in pick.Rel)
            {
                // 파일 하나를 줬으면 그 파일 그대로(로더가 loader_file 자리에 없어도 준 것을 쓴다), 폴더면 빌드 폴더 기준
                string local = isDir ? Path.Combine(c.Root, rel.Replace('/', Path.DirectorySeparatorChar)) : Path.GetFullPath(path);
                var fi = new FileInfo(local);
                if (!fi.Exists || fi.Length <= 0) throw FwQuit(c, 106, "rejected", "file", L.T("빌드 폴더에 없거나 빈 파일: ", "Missing or empty in the build folder: ") + rel + " (" + local + ")");
                string md5;
                using (var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
                    md5 = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
                c.NFiles.Add(new NandFile { Rel = rel, Local = local, Size = fi.Length, Md5 = md5 });
            }
            c.Size = c.NFiles.Sum(x => x.Size);
            FwStep(c, "file", true, sw.ElapsedMilliseconds, c.NFiles.Count + " files " + c.Size + " mode=" + (c.Mode ?? "multi") + (c.LoaderOn ? " loader" : ""));
            FwSay(L.T("빌드 " + c.Root + " — 파일 " + c.NFiles.Count + "개 " + Mb(c.Size) + "MB · 모드 " + (c.Mode ?? "다중") + (c.LoaderOn ? " · 로더 포함" : ""),
                      "build " + c.Root + " — " + c.NFiles.Count + " files " + Mb(c.Size) + " MB · mode " + (c.Mode ?? "multi") + (c.LoaderOn ? " · loader included" : "")));

            // ---- 구성 대조
            FwCfgCheck(c, cc, c.Root, r.CfgFile, r.Cfg);

            // ---- 경로: v1 은 LAN 통로만(파일 여러 개를 USB 저장장치 하나로 묶는 경로는 없음)
            var lan = FwLanStatus(c);
            if (Prop(lan, "enabled").ValueKind != System.Text.Json.JsonValueKind.True)
                throw FwQuit(c, 106, "rejected", "route", L.T("빌드 폴더 굽기는 LAN 통로로만 — 이 케이블은 LAN 이 꺼져 있음(/connect-board COMx 로 켬)", "Writing a build folder needs the LAN path — LAN is off for this cable (turn it on with /connect-board COMx)"));
            c.Route = "lan";
            c.Lan = prof.UsbLanFor(c.Board);
            if (c.Lan == null) throw FwQuit(c, 106, "rejected", "route", L.T("lan 이 켜져 있지만 보드에 맞는 usb_lan 규칙이 없음", "lan is on but no usb_lan rule matches the board"));
            if (FwPlan.StageConflict(c.Lan.Inbox, r.DestDir))
                throw FwQuit(c, 106, "rejected", "route", L.T("fw_nand.dest_dir(" + r.DestDir + ")가 usb_lan.inbox(" + c.Lan.Inbox + ")와 같거나 그 안 — 받는 중인 파일이 updater 에 보임, 프로필 수정 필요", "fw_nand.dest_dir (" + r.DestDir + ") equals or is inside usb_lan.inbox (" + c.Lan.Inbox + ") — the updater would see partial uploads; fix the profile"));
            lan = FwLanEnsure(c, lan);
            c.Ip = FwS(lan, "ip");
            c.Src = FwS(Prop(lan, "pc_iface"), "ip");
            c.Park = c.Lan.Inbox;
            var nm = c.NFiles.Select(f => f.Name).ToList();
            string proc = FwNandScript.ProcName(r.WriteCmd);
            if (!new[] { FwNandPlan.PlaceCmd(c.Lan.Inbox, r.DestDir, nm), FwNandScript.RemoveCmd(c.Lan.Inbox, r.DestDir, nm, true), FwNandScript.KillCmd(proc), FwNandScript.PollCmd(proc) }.All(LanPlan.FitsRun))
                throw FwQuit(c, 106, "rejected", "route", L.T("파일이 많거나 이름이 길어 놓기·지우기 명령이 run 한도를 넘음 — --parts 로 나눠서", "Too many or too long file names: the place/remove command exceeds the run limit — split it with --parts"));
            FwStep(c, "route", true, 0, "lan " + c.Ip + (c.Src != null ? " via " + c.Src : ""));

            // ---- 보드: 도구·쉬는 중·버전·inbox 여유·dest_dir 에 남은 이미지/트리거(보드에 쓰지 않음)
            sw.Restart();
            var tc = FwRunReq(c, "board", r.ToolsCheck, 60, false);
            if (tc.Rc != 0) throw FwQuit(c, 106, "rejected", "board", L.T("보드에 굽기 도구가 없음(tools_check rc " + tc.Rc + ") — 이 이미지에서는 빌드 폴더를 굽지 못함", "The board lacks the write tools (tools_check rc " + tc.Rc + ") — this image cannot write a build folder"));
            var ic = FwRunReq(c, "board", r.IdleCheck, 60, false);
            if (ic.Rc != 0) throw FwQuit(c, 106, "rejected", "board", L.T("보드가 쉬는 상태가 아님(idle_check rc " + ic.Rc + ") — 녹화 앱 등을 멈춘 뒤에", "The board is not idle (idle_check rc " + ic.Rc + ") — stop the recording app first"));
            // 앞선 실행이 남긴 updater·쓰기 스크립트·끝나지 않은 상태 파일(같은 작업 폴더·로그를 쓰므로 섞인다)
            var bz = FwNandScript.ParseBusy(FwRunReq(c, "board", FwNandScript.BusyCheckCmd(FwNandScript.ProcName(r.WriteCmd)), 60, false).Out);
            if (bz == null) throw FwQuit(c, 106, "rejected", "board", L.T("앞선 쓰기 흔적을 확인하지 못함(출력 해석 실패)", "Could not check for an earlier write (unreadable output)"));
            if (bz.Value.updater || bz.Value.scripts > 0 || (bz.Value.state != "none" && !FwNandScript.IsTerminal(bz.Value.state)))
                throw FwQuit(c, 106, "rejected", "board", L.T("앞선 쓰기가 아직 돌고 있음(updater " + (bz.Value.updater ? "있음" : "없음") + " · 스크립트 " + bz.Value.scripts + "개 · 상태 " + bz.Value.state + ") — 끝난 뒤 사람이 확인하고",
                                                            "An earlier write is still running (updater " + (bz.Value.updater ? "running" : "none") + " · scripts " + bz.Value.scripts + " · state " + bz.Value.state + ") — wait for it and have a person check"));
            var v = FwRunReq(c, "board", r.VersionCmd, 60, false);
            c.VersionBefore = string.Join(" ", v.Out).Trim();
            var df = FwRunReq(c, "board", "df -k " + c.Lan.Inbox + " | tail -1", 60);
            long avail = FwPlan.DfAvailKb(df.Out), need = FwNandPlan.NeedKb(c.Size);
            if (avail < 0) throw FwQuit(c, 106, "rejected", "board", L.T("보드 여유 공간을 읽지 못함: ", "Cannot read board free space: ") + string.Join(" | ", df.Out));
            if (avail < need) throw FwQuit(c, 106, "rejected", "board", L.T("보드 여유 공간 부족: " + avail / 1024 + "MB < 필요 " + need / 1024 + "MB(" + c.Lan.Inbox + ")", "Not enough board space: " + avail / 1024 + " MB < needed " + need / 1024 + " MB (" + c.Lan.Inbox + ")"));
            var ls = FwRunReq(c, "board", "ls -1 " + r.DestDir, 60);
            var left = FwNandPlan.Leftovers(ls.Out, r, fw != null && fw.DestDir == r.DestDir ? fw.File : null);
            if (left.Count > 0)
                throw FwQuit(c, 106, "rejected", "board", L.T(r.DestDir + " 에 이미지·트리거 파일이 이미 있음(" + string.Join(", ", left) + ") — 다음 부팅이나 updater 가 그것을 쓴다. 무엇인지 확인하고 사람이 지운 뒤에",
                                                            "Image or trigger files are already in " + r.DestDir + " (" + string.Join(", ", left) + ") — the next boot or the updater would use them. Check them and have a person remove them first"));
            // dry-run 인자를 아는지 — dest_dir 이 비어 있음을 본 뒤에(인자를 무시하는 옛 updater 가 남은 이미지를 굽지 않게)
            if (c.DryRun && !string.IsNullOrWhiteSpace(r.DryRunCheck))
            {
                var dc = FwRunReq(c, "board", r.DryRunCheck, 60, false);
                if (dc.Rc != 0) throw FwQuit(c, 106, "rejected", "board", L.T("보드 updater 가 dry-run 인자(" + r.DryRunArgs + ")를 모름(dry_run_check rc " + dc.Rc + ") — 실제로 쓸 수 있어 시작하지 않음", "The board updater does not know the dry-run argument (" + r.DryRunArgs + ") (dry_run_check rc " + dc.Rc + ") — not started, it could really write"));
            }
            c.FreeKb = avail; c.NeedKb = need;
            FwStep(c, "board", true, sw.ElapsedMilliseconds, "free_kb=" + avail + " need_kb=" + need);
            FwSay(L.T("보드 " + c.Board + "(" + c.P + ") 지금 버전: " + c.VersionBefore, "board " + c.Board + " (" + c.P + ") current version: " + c.VersionBefore));
            FwSay(L.T("구성 " + c.Cfg + " 일치 · 경로 lan (" + c.Ip + ")", "configuration " + c.Cfg + " matches · route lan (" + c.Ip + ")"));

            if (check) return FwNandDone(c, true);

            // ---- 확인 창(사람) — 실제 굽기만 묻는다(fw_auto 케이블은 생략). dry-run 은 NAND 파티션을 쓰지 않고 실패해도 끝까지 정리하므로 묻지 않는다
            //      (2026-12-01 사용자 결정 — Claude 가 시험할 때 창 없이). 실제 굽기의 창을 건너뛰는 인자는 두지 않는다(부르는 쪽이 스스로 켤 수 있으면 안전장치가 아님)
            sw.Restart();
            if (c.DryRun)
            {
                FwSay(L.T("dry-run — 확인 창 없이 진행(NAND 파티션은 쓰지 않음)", "dry-run — proceeding without the confirmation window (NAND partitions are not written)"));
                FwStep(c, "confirm", true, 0, "dry-run");
            }
            else if (c.Auto)
            {
                FwSay(L.T("fw_auto 케이블 — 확인 창 없이 진행", "fw_auto cable — proceeding without the confirmation window"));
                FwStep(c, "confirm", true, 0, "fw_auto");
            }
            else
            {
                if (!FwConfirm(c)) throw FwQuit(c, 106, "cancelled", "confirm", L.T("확인 창에서 취소됨 — 아무것도 바꾸지 않음", "Cancelled in the confirmation window — nothing was changed"));
                FwStep(c, "confirm", true, sw.ElapsedMilliseconds);
            }

            FwNandTransfer(c);
            FwNandWrite(c);
            FwNandCleanup(c);                                                       // 올린 파일을 지운 것까지 확인한 뒤에만 재부팅(트리거 잔류 방지)
            if (c.DryRun) FwNandRestoreOrQuit(c);
            else FwNandReboot(c, prof);                                             // 실제 굽기(N3): 재부팅·버전·LAN 복구
            return FwNandDone(c, false);
        }

        /// <summary>빌드 폴더 굽기의 확인 창 내용.</summary>
        static JObj FwNandConfirmSpec(FwCtx c)
        {
            var bullets = new List<string>
            {
                L.T("빌드: ", "Build: ") + c.Name + " · " + L.T("구성 ", "configuration ") + c.Cfg,
                L.T("파일 " + c.NFiles.Count + "개(" + Mb(c.Size) + " MB): ", c.NFiles.Count + " files (" + Mb(c.Size) + " MB): ") + string.Join(", ", c.NFiles.Select(f => f.Name)),
                L.T("모드: ", "Mode: ") + (c.Mode ?? L.T("다중 — updater 가 사용자 영역도 지울 수 있음", "multi — the updater may also erase the user area")),
                L.T("지금: ", "Now: ") + (c.VersionBefore.Length > 110 ? c.VersionBefore.Substring(0, 110) + "…" : c.VersionBefore),
                "COM: " + (c.Com ?? "?"),
            };
            if (c.LoaderOn) bullets.Insert(2, L.T("로더 포함 — 잘못된 로더는 콘솔로 되살릴 수 없음", "Loader included — a wrong loader cannot be recovered from the console"));
            return new JObj()
                .Set("title", L.T("UART 허브 · " + c.Board + " (" + c.P + ") 빌드 폴더 " + (c.DryRun ? "dry-run" : "굽기"), "UART Hub · " + c.Board + " (" + c.P + ") build folder " + (c.DryRun ? "dry-run" : "write")))
                .Set("head", c.DryRun ? L.T(c.Board + " (" + c.P + ")에서 굽기 시험(dry-run)", "Write test (dry-run) on " + c.Board + " (" + c.P + ")")
                                      : L.T(c.Board + " (" + c.P + ")의 NAND 에 빌드 이미지를 굽습니다", "Write the build images to the NAND of " + c.Board + " (" + c.P + ")"))
                .Set("body", c.DryRun
                    ? L.T("LAN(FTP)으로 파일을 SD 에 놓고 보드 updater 를 쓰지 않는 모드로 돌린 뒤 지웁니다. NAND 파티션은 쓰지 않습니다(updater 의 복구 표시는 기록될 수 있음). 재부팅하지 않습니다.\n직접 요청한 작업이 아니면 취소하세요.",
                          "The files go to the SD card over LAN (FTP), the board updater runs in its no-write mode, then the files are removed. NAND partitions are not written (the updater may still record its recovery mark). No reboot.\nCancel if you did not ask for this.")
                    : L.T("LAN(FTP)으로 파일을 넣고 보드 updater 로 NAND 에 쓴 뒤 재부팅합니다. 끝날 때까지 보드 전원을 끄지 마세요.\n직접 요청한 작업이 아니면 취소하세요.",
                          "The files go over LAN (FTP), the board updater writes them to NAND, then the board reboots. Do not power off the board until it finishes.\nCancel if you did not ask for this."))
                .Set("bullets", bullets.ToArray())
                .Set("ok", c.DryRun ? L.T("시험", "Test") : L.T("굽기", "Write"))
                .Set("timeout_ms", 120000L);
        }

        static int FwNandDone(FwCtx c, bool checkOnly)
        {
            if (jsonMode)
            {
                var files = c.NFiles.Select(f => new JObj().Set("name", f.Rel).Set("size", f.Size).Set("md5", f.Md5)).ToArray();
                var o = new JObj().Set("status", "ok").Set("exit", 0L).Set("port", (long)c.Port).Set("board", c.Board ?? "").Set("com", c.Com ?? "")
                    .Set("method", "nand").Set("root", c.Root).Set("files", files).Set("size", c.Size).Set("mode", c.Mode ?? "multi").Set("loader", c.LoaderOn).Set("dry_run", c.DryRun)
                    .Set("cfg", c.Cfg).Set("cfg_from", c.CfgFrom).Set("route", c.Route).Set("ip", c.Ip).Set("pc_ip", c.Src).Set("auto", c.Auto)
                    .Set("version_before", c.VersionBefore ?? "").Set("free_kb", c.FreeKb).Set("need_kb", c.NeedKb);
                if (checkOnly) o.Set("check", true);
                else
                {
                    o.Set("applied", !c.DryRun).Set("transfer_s", Math.Round(c.XferS, 1)).Set("transfer_mbps", Math.Round(c.Size / 1048576.0 / Math.Max(c.XferS, 0.001), 1))
                     .Set("write_s", Math.Round(c.WriteS, 1));
                    if (!c.DryRun)
                    {
                        o.Set("version_after", c.VersionAfter ?? "").Set("version_changed", c.VersionAfter != c.VersionBefore).Set("boots", (long)c.Boots);
                        if (c.LanAfter != null) o.Set("lan_after", c.LanAfter);
                        if (c.LeftAfter != null) o.Set("left_after", c.LeftAfter);
                    }
                    if (c.LogTail != null) o.Set("log_tail", c.LogTail.ToArray());
                }
                o.Set("elapsed_s", Math.Round(c.Sw.Elapsed.TotalSeconds, 1)).Set("steps", c.Steps.ToArray());
                OutLine(o.ToString());
            }
            else if (!checkOnly && !c.DryRun)
            {
                OutLine(L.T("굽기 완료: " + c.Board + "(" + c.P + ") ← " + c.Name + " 파일 " + c.NFiles.Count + "개(" + Mb(c.Size) + "MB) · 모드 " + (c.Mode ?? "다중") + (c.LoaderOn ? " · 로더 포함" : "") + " · 구성 " + c.Cfg,
                            "write done: " + c.Board + " (" + c.P + ") ← " + c.Name + " " + c.NFiles.Count + " files (" + Mb(c.Size) + " MB) · mode " + (c.Mode ?? "multi") + (c.LoaderOn ? " · loader included" : "") + " · configuration " + c.Cfg));
                OutLine(L.T("  전: ", "  before: ") + c.VersionBefore);
                OutLine(L.T("  후: ", "  after:  ") + c.VersionAfter + (c.VersionAfter == c.VersionBefore ? L.T("  (같음 — 같은 빌드?)", "  (unchanged — same build?)") : ""));
                OutLine(L.T("  전송 " + Math.Round(c.XferS, 1) + "초, 쓰기 " + Math.Round(c.WriteS, 1) + "초, 부팅 표시 " + c.Boots + "번, 전체 " + Math.Round(c.Sw.Elapsed.TotalSeconds) + "초",
                            "  transfer " + Math.Round(c.XferS, 1) + " s, write " + Math.Round(c.WriteS, 1) + " s, boot markers " + c.Boots + ", total " + Math.Round(c.Sw.Elapsed.TotalSeconds) + " s"));
                if (c.LanAfter != null) OutLine(L.T("  LAN 통로: ", "  LAN path: ") + c.LanAfter);
                if (c.LeftAfter != null) OutLine(L.T("  dest_dir 에 남은 것: ", "  left in dest_dir: ") + c.LeftAfter);
            }
            else if (!checkOnly)
            {
                OutLine(L.T("dry-run 완료: " + c.Board + "(" + c.P + ") ← " + c.Name + " 파일 " + c.NFiles.Count + "개(" + Mb(c.Size) + "MB) · 모드 " + (c.Mode ?? "다중") + " · NAND 파티션 쓰지 않음(복구 표시만 updater 가 켰다 끔) · 놓은 파일 정리됨",
                            "dry-run done: " + c.Board + " (" + c.P + ") ← " + c.Name + " " + c.NFiles.Count + " files (" + Mb(c.Size) + " MB) · mode " + (c.Mode ?? "multi") + " · NAND partitions not written (only the recovery mark set and cleared by the updater) · placed files removed"));
                OutLine(L.T("  전송 " + Math.Round(c.XferS, 1) + "초, updater " + Math.Round(c.WriteS, 1) + "초, 전체 " + Math.Round(c.Sw.Elapsed.TotalSeconds) + "초",
                            "  transfer " + Math.Round(c.XferS, 1) + " s, updater " + Math.Round(c.WriteS, 1) + " s, total " + Math.Round(c.Sw.Elapsed.TotalSeconds) + " s"));
            }
            else
                OutLine(L.T("점검 통과: " + c.Board + "(" + c.P + ") ← " + c.Name + " 파일 " + c.NFiles.Count + "개(" + Mb(c.Size) + "MB) · 모드 " + (c.Mode ?? "다중") + (c.LoaderOn ? " · 로더 포함" : "") + " · 구성 " + c.Cfg + " · 경로 lan" + (c.Auto ? " · fw_auto" : ""),
                            "check passed: " + c.Board + " (" + c.P + ") ← " + c.Name + " " + c.NFiles.Count + " files (" + Mb(c.Size) + " MB) · mode " + (c.Mode ?? "multi") + (c.LoaderOn ? " · loader included" : "") + " · configuration " + c.Cfg + " · route lan" + (c.Auto ? " · fw_auto" : "")));
            return 0;
        }
    }
}
