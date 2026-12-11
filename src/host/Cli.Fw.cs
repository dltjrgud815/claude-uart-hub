// `uart fw <c> <file> [--check] [--json]` — 펌웨어 파일을 보드에 넣고 업데이트한다(제품 프로필 fw 규칙 + 경로 규칙 usb_lan 또는 usb_update).
//
//   보드에서 칠 명령(트리거 위치·파일 이름 규칙·버전 확인·가로채기·USB 저장장치·FTP 받는 폴더)은 전부 제품 프로필에서 온다. 이 파일은 순서만 안다.
//   공통: 대상·fw 규칙·잠금(fw_lock·에이징)·파일 이름·md5 → 구성 대조(파일과 같은 폴더에서 fw.cfg_file_re 에 맞는 파일이 꼭 하나, 그 그룹 1 이 기대값과 같아야 함 —
//         기대값 = cables.<id>.fw_cfg, 없으면 fw.cfg) → 경로 고르기 → 보드 버전·여유 공간·트리거 위치에 남은 FW 파일
//         → [확인 창(트레이) — 사람이 [업데이트]를 눌러야 진행. cables.<id>.fw_auto 면 생략]
//   LAN 경로(그 케이블에 lan 이 켜져 있으면): FTP 로 inbox/uhfw_upload.part(md5) → 보드 md5 → dest_dir 로 mv
//         → LAN 통로 잠시 끔(lan down) → 업데이트 재부팅 → LAN 통로 다시 켬(lan up)·올라오기 기다림.
//   USB 경로(lan 이 꺼져 있으면): 재부팅하며 가로채기(intercept_after_re → intercept, intercept_check rc 0 까지 intercept_tries 번)
//         → 보드 stage_dir 에 FAT 이미지 → gadget_on({image},{serial}) → PC 가 시리얼로 드라이브를 찾아 복사(md5)
//         → gadget_off → 이미지 안 md5 → stage_dir 로 복사해 다시 md5 → dest_dir 로 mv → 업데이트 재부팅.
//   업데이트 재부팅: boot_marker_re 두 번(업그레이드 부팅·끝난 뒤 재부팅) → 버전·트리거 파일 남았는지 확인.
//   --check: 확인 창·재부팅 없이 앞의 점검만(규칙·잠금·파일·md5·구성·경로·보드 버전·여유 공간).
//   보드 명령은 코어의 run·send·wait·reboot·lan 을 그대로 쓴다(사람 우선 규칙이 그대로 적용 — 사람이 치고 있으면 101 로 멈춘다).
//   빌드 폴더(또는 fw_nand 이미지 파일)를 주면 Cli.FwNand.cs 의 경로(제품 프로필 fw_nand — 파티션 이미지를 보드 updater 로 굽기)로 간다.
//   종료코드: 0 성공 · 100 시간 초과/업데이트 안 됨(not_applied)/LAN 안 올라옴·전송 실패 · 101 사람 사용 중 · 102 케이블 · 103 허브 · 104 md5 불일치 · 106 거부·취소(구성 불일치 포함).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace UartHub
{
    /// <summary>`uart fw` 의 순수 계산(시험에서 직접 부른다).</summary>
    public static class FwPlan
    {
        /// <summary>보드 쪽 셸에 그대로 넣어도 되는 파일 이름.</summary>
        public static readonly Regex SafeName = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}$", RegexOptions.CultureInvariant);
        static readonly Regex Md5Line = new Regex(@"^([0-9a-fA-F]{32})\s+\*?(\S+)\s*$", RegexOptions.CultureInvariant);
        /// <summary>LAN 경로에서 FTP 로 받는 임시 이름(트리거처럼 보이지 않는 이름).</summary>
        public const string LanPart = "uhfw_upload.part";

        /// <summary>이 케이블 전용 USB 시리얼(영문·숫자 — PC 가 이 값으로 드라이브를 찾는다. 포트마다 고정이라 Windows 장치 기록이 늘지 않는다).</summary>
        public static string Serial(int port) => "UHFW" + port.ToString(CultureInfo.InvariantCulture);
        /// <summary>FAT 이미지 크기(MiB): 파일 + 16MiB 여유.</summary>
        public static long ImageMb(long size) => (size + (1L << 20) - 1) / (1L << 20) + 16;
        /// <summary>USB 경로 보드 여유 공간 요구(KiB): 이미지 + 옮겨 담을 사본 + 8MiB.</summary>
        public static long NeedKb(long size) => ImageMb(size) * 1024 + (size + 1023) / 1024 + 8 * 1024;
        /// <summary>LAN 경로 보드 여유 공간 요구(KiB): 파일 + 8MiB.</summary>
        public static long LanNeedKb(long size) => (size + 1023) / 1024 + 8 * 1024;
        public static string Fill(string tpl, string image, string serial) => (tpl ?? "").Replace("{image}", image).Replace("{serial}", serial);
        public static string Parent(string dir) { int i = dir.LastIndexOf('/'); return i > 0 ? dir.Substring(0, i) : "/"; }
        /// <summary>USB 작업 폴더가 트리거 위치와 같거나 그 위인가(작업 폴더를 지우면 트리거 위치도 사라짐).</summary>
        public static bool StageConflict(string stage, string dest)
            => stage == dest || (dest ?? "").StartsWith(stage + "/", StringComparison.Ordinal);

        /// <summary>
        /// 파일 이름 목록(펌웨어 파일과 같은 폴더)에서 빌드 구성 이름: cfgFile 에 맞는 이름의 그룹 1. 구성이 꼭 하나여야 한다 — 없거나 여럿이면 null 과 이유.
        /// </summary>
        public static string ReleaseCfg(IEnumerable<string> names, Regex cfgFile, out string why, string key = "fw.cfg_file_re")
        {
            var cfgs = new List<string>();
            foreach (var n in names ?? Enumerable.Empty<string>())
            {
                Match m;
                try { m = cfgFile.Match(n ?? ""); } catch (RegexMatchTimeoutException) { continue; }
                if (m.Success && m.Groups.Count > 1 && m.Groups[1].Success && m.Groups[1].Value.Length > 0 && !cfgs.Contains(m.Groups[1].Value)) cfgs.Add(m.Groups[1].Value);
            }
            why = null;
            if (cfgs.Count == 1) return cfgs[0];
            why = cfgs.Count == 0
                ? L.T("파일 옆에 빌드 구성 파일(" + key + " " + cfgFile + ")이 없음 — 어떤 구성의 빌드인지 알 수 없어 굽지 않음(빌드 결과 폴더 그대로에서 고를 것)",
                      "No build configuration file (" + key + " " + cfgFile + ") next to the file — the build configuration is unknown, so it is not written (pick the file inside its build output folder)")
                : L.T("파일 옆에 구성이 여럿(" + string.Join(", ", cfgs) + ") — 어느 구성의 빌드인지 정할 수 없음", "Several configurations next to the file (" + string.Join(", ", cfgs) + ") — cannot tell which build it is");
            return null;
        }

        /// <summary>
        /// ls -1 출력에서 file_re 에 맞는 이름(트리거 위치에 남은 FW 파일 — 다음 부팅이 그것을 굽는다). SD(FAT)는 대소문자를 가리지 않으므로 대소문자 무시로도 맞춰 본다.
        /// nand(같은 보드의 fw_nand 규칙, dest_dir 이 같을 때)가 있으면 그 이미지·트리거 이름(빌드 폴더 굽기가 남긴 것)도 남은 것으로 본다.
        /// </summary>
        public static List<string> Leftovers(IEnumerable<string> lines, Regex file, ProductProfile.FwNandRule nand = null)
        {
            Regex ci = null;
            try { ci = new Regex(file.ToString(), file.Options | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); } catch (ArgumentException) { }
            return (lines ?? Enumerable.Empty<string>()).Select(x => (x ?? "").Trim())
                   .Where(x => x.Length > 0 && (SafeMatch(file, x) || (ci != null && SafeMatch(ci, x)) || (nand != null && (nand.IsImage(x) || nand.IsNever(x))))).Distinct().ToList();
        }

        static bool SafeMatch(Regex r, string s) { try { return r.IsMatch(s); } catch (RegexMatchTimeoutException) { return false; } }

        /// <summary>md5sum 출력에서 그 경로의 해시(소문자). 없으면 null.</summary>
        public static string Md5Of(IEnumerable<string> lines, string path)
        {
            foreach (var l in lines ?? Enumerable.Empty<string>())
            {
                var m = Md5Line.Match(l ?? "");
                if (m.Success && m.Groups[2].Value == path) return m.Groups[1].Value.ToLowerInvariant();
            }
            return null;
        }

        /// <summary>`df -k` 마지막 줄의 Available(KiB). 못 읽으면 -1.</summary>
        public static long DfAvailKb(IEnumerable<string> lines)
        {
            var l = (lines ?? Enumerable.Empty<string>()).LastOrDefault(x => !string.IsNullOrWhiteSpace(x));
            var f = l == null ? new string[0] : l.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return f.Length >= 4 && long.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : -1;
        }
    }

    public static partial class Cli
    {
        static readonly string[] FwFlags = { "--check", "--loader", "--dry-run" };
        /// <summary>fw 만 받는 값 옵션(빌드 폴더 굽기의 부분 고르기 — Cli.FwNand.cs).</summary>
        static readonly string[] FwValued = { "--parts" };
        const string FwMnt = "/tmp/uhfw_mnt";

        sealed class FwCtx
        {
            public int Port;
            public byte[] Key;
            public string Board, Com, Cable, File, Name, Md5, Serial, Dest, VersionBefore, VersionAfter;
            public string Cfg, CfgFrom, Route, Ip, Src, LanAfter, Park;   // Src = 보드에 닿는 PC 어댑터 주소(lan.pc_iface.ip — FTP 바인딩)
            public bool Auto, LanPaused;
            public long Size;
            public double XferS;
            public char? Drive;
            public ProductProfile.FwRule Fw;
            public ProductProfile.UsbUpdateRule Usb;
            public ProductProfile.UsbLanRule Lan;
            // 빌드 폴더 굽기(Cli.FwNand.cs)
            public ProductProfile.FwNandRule Nand;
            public List<NandFile> NFiles;
            public string Mode, Root;
            public bool DryRun, LoaderOn, Writing, Placed;
            public int Quiet;
            public long FreeKb, NeedKb;
            public double WriteS;
            public int Boots;
            public bool NandWritten, RebootSent;
            public string LeftAfter;
            public List<string> LogTail;
            public readonly Stopwatch Sw = Stopwatch.StartNew();
            public readonly List<JObj> Steps = new List<JObj>();
            public string P => Port.ToString(CultureInfo.InvariantCulture);
            public string Stage => Usb?.StageDir;
            public string Img => Stage + "/uhfw.img";
        }

        sealed class RunRes
        {
            public string Status, Error;
            public int Exit;
            public long Rc = -1;
            public bool Rebooted;                       // 보낸 뒤 보드가 재부팅함(run 응답 rebooted)
            public List<string> Out = new List<string>();
            public bool Ok => Status == "ok" && Rc == 0;
        }

        /// <summary>최선 노력 경로(FwRunQuiet)에서 허브와 통신이 끊겼을 때 — FwQuit 처럼 결과 JSON 을 찍지 않고 빠져나온다.</summary>
        sealed class FwQuietFail : Exception { }

        /// <summary>최선 노력 run: 허브 통신 실패도 결과(hub_down)로 돌려준다(끝내지 않고, 출력도 하지 않음).</summary>
        static RunRes FwRunQuiet(FwCtx c, string cmd, int timeoutS)
        {
            c.Quiet++;
            try { return FwRun(c, cmd, timeoutS); }
            catch (FwQuietFail) { return new RunRes { Status = "hub_down", Exit = 103 }; }
            finally { c.Quiet--; }
        }

        static void FwSay(string msg) => ErrLine("uart fw: " + msg);

        static void FwStep(FwCtx c, string step, bool ok, long ms, string detail = null)
        {
            var o = new JObj().Set("step", step).Set("ok", ok).Set("ms", ms);
            if (detail != null) o.Set("detail", detail);
            c.Steps.Add(o);
        }

        /// <summary>실패로 끝낸다: --json 이면 status·exit·error·failed_step·steps, 아니면 stderr 한 줄. LAN 통로를 잠시 꺼 두었으면 다시 켠다.</summary>
        static Exception FwQuit(FwCtx c, int code, string status, string step, string msg)
        {
            // 빌드 폴더 실제 굽기에서 NAND 를 이미 쓴 뒤의 실패: "아직 안 씀"처럼 보이면 다시 굽거나 일반 reboot 를 치게 된다 — 상태·안내를 바꾼다
            bool written = c != null && c.Nand != null && !c.DryRun && c.NandWritten;
            if (written)
            {
                if (!c.RebootSent)
                {
                    code = 100; status = "reboot_pending";
                    msg += L.T(" — NAND 는 이미 썼고(다중 모드면 사용자 영역도 지워짐) 아직 재부팅하지 않았습니다. 다시 굽지 말고 콘솔에서 '" + c.Nand.RebootCmd + "' 로 재부팅하세요",
                               " — NAND is already written (multi mode also erased the user area) and the board was not rebooted. Do not write again; reboot with '" + c.Nand.RebootCmd + "' on the console");
                }
                else
                {
                    if (code == 101) code = 100;
                    msg += L.T(" — NAND 는 이미 썼고 재부팅을 보냈습니다. 다시 굽지 말고 콘솔을 확인하세요", " — NAND is already written and the reboot was sent. Do not write again; check the console");
                }
            }
            if (c != null && step != null) FwStep(c, step, false, 0, msg);
            bool resumed = FwLanResume(c);
            if (jsonMode)
            {
                var o = new JObj().Set("status", status).Set("exit", (long)code).Set("error", msg);
                if (step != null) o.Set("failed_step", step);
                if (c != null)
                {
                    o.Set("port", (long)c.Port);
                    if (c.Board != null) o.Set("board", c.Board);
                    if (c.Name != null) o.Set("file", c.Name);
                    if (c.Cfg != null) o.Set("cfg", c.Cfg);
                    if (c.Route != null) o.Set("route", c.Route);
                    if (resumed) o.Set("lan_resumed", true);
                    if (c.Nand != null) o.Set("method", "nand").Set("dry_run", c.DryRun);
                    if (c.LogTail != null) o.Set("log_tail", c.LogTail.ToArray());
                    if (c.Writing && !written) o.Set("writing", true);
                    if (written) o.Set("applied", true).Set("reboot_sent", c.RebootSent).Set("reboot_cmd", c.Nand.RebootCmd);
                    if (c.Placed && c.NFiles != null && c.Nand != null) o.Set("placed_files", c.NFiles.Select(f => c.Nand.DestDir + "/" + f.Name).ToArray());
                    o.Set("elapsed_s", Math.Round(c.Sw.Elapsed.TotalSeconds, 1)).Set("steps", c.Steps.ToArray());
                }
                OutLine(o.ToString());
            }
            else
            {
                ErrLine("uart: E" + code + " " + status + (step != null ? " [" + step + "]" : "") + " " + msg + (resumed ? L.T(" (LAN 통로는 다시 켬)", " (LAN path turned back on)") : ""));
                if (c != null && c.Placed && c.NFiles != null && c.Nand != null)
                    ErrLine(L.T("uart: 보드에 남아 있을 수 있는 파일: ", "uart: files that may still be on the board: ") + string.Join(" ", c.NFiles.Select(f => c.Nand.DestDir + "/" + f.Name)));
            }
            return new Quit(code);
        }

        // ------------------------------------------------------------------ 코어 호출
        static JsonElement FwCore(FwCtx c, params string[] argv)
        {
            string req = "{\"argv\":[" + string.Join(",", argv.Select(Json.Str)) + "]}";
            var res = ControlClient.Call(fwControlPort, c.Key, req, 3000, 2000, 10000, -1, out string reply, out string err);
            if ((res != ControlClient.Result.Ok || string.IsNullOrEmpty(reply)) && c.Quiet > 0) throw new FwQuietFail();
            if (res != ControlClient.Result.Ok || string.IsNullOrEmpty(reply))
                throw FwQuit(c, 103, "hub_down", null, L.T("허브 코어와 통신 실패(" + res + (err != null ? ": " + err : "") + ")", "Hub core communication failed (" + res + (err != null ? ": " + err : "") + ")"));
            try { using var d = JsonDocument.Parse(reply); return d.RootElement.Clone(); }
            catch (JsonException) { if (c.Quiet > 0) throw new FwQuietFail(); throw FwQuit(c, 103, "hub_down", null, L.T("허브 응답을 해석할 수 없음", "Cannot parse the hub reply")); }
        }
        static int fwControlPort;

        static string FwS(JsonElement e, string k) { var v = Prop(e, k); return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null; }
        static int ExitOf(JsonElement e) => ExitCode(Prop(e, "exit"), out int x) ? x : 103;

        /// <summary>코어 응답이 ok 가 아니면 그 코드·status 로 끝낸다.</summary>
        static JsonElement FwRequire(FwCtx c, JsonElement e, string step)
        {
            if (FwS(e, "status") == "ok") return e;
            string reason = FwS(e, "blocked_reason");
            throw FwQuit(c, ExitOf(e), FwS(e, "status") ?? "hub_down", step, (FwS(e, "error") ?? "") + (reason != null ? " (blocked_reason=" + reason + ")" : ""));
        }

        static RunRes FwRun(FwCtx c, string cmd, int timeoutS)
        {
            var e = FwCore(c, "run", c.P, cmd, "--timeout", timeoutS.ToString(CultureInfo.InvariantCulture), "--json");
            var r = new RunRes { Status = FwS(e, "status"), Error = FwS(e, "error"), Exit = ExitOf(e) };
            if (Prop(e, "rc").ValueKind == JsonValueKind.Number) r.Rc = Prop(e, "rc").GetInt64();
            r.Rebooted = Prop(e, "rebooted").ValueKind == JsonValueKind.True;
            var kern = new HashSet<int>(Items(Prop(e, "kernel")).Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt32()));
            int i = 0;
            foreach (var l in Items(Prop(e, "out")))
            {
                if (!kern.Contains(i) && l.ValueKind == JsonValueKind.String) r.Out.Add(l.GetString());
                i++;
            }
            return r;
        }

        /// <summary>run 이 도구 오류(ok 아님)면 그 코드로 끝낸다. rcMustBeZero 면 보드 rc 가 0 이 아닐 때 106 으로 끝낸다.</summary>
        static RunRes FwRunReq(FwCtx c, string step, string cmd, int timeoutS, bool rcMustBeZero = true)
        {
            var r = FwRun(c, cmd, timeoutS);
            if (r.Status != "ok") throw FwQuit(c, r.Exit, r.Status ?? "hub_down", step, r.Error ?? "");
            if (rcMustBeZero && r.Rc != 0)
                throw FwQuit(c, 106, "rejected", step, L.T("보드 명령 실패(rc " + r.Rc + "): ", "Board command failed (rc " + r.Rc + "): ") + string.Join(" | ", r.Out.TakeLast(6)));
            return r;
        }

        // ------------------------------------------------------------------ LAN 통로(코어 lan 명령)
        /// <summary>lan &lt;c&gt; status 의 lan 객체.</summary>
        static JsonElement FwLanStatus(FwCtx c)
        {
            var e = FwCore(c, "lan", c.P, "status", "--json");
            if (FwS(e, "status") != "ok") throw FwQuit(c, ExitOf(e), FwS(e, "status") ?? "hub_down", "route", FwS(e, "error") ?? "");
            return Prop(e, "lan");
        }

        /// <summary>state 가 up 이 될 때까지(최대 timeoutS) 3초마다 본다. 마지막 lan 객체.</summary>
        static JsonElement FwLanWaitUp(FwCtx c, int timeoutS)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                var l = FwLanStatus(c);
                if (FwS(l, "state") == "up" && FwS(l, "ip") != null) return l;
                if (sw.Elapsed.TotalSeconds >= timeoutS) return l;
                Thread.Sleep(3000);
            }
        }

        static string FwLanText(JsonElement l) => (FwS(l, "state") ?? "?") + (FwS(l, "error_text") != null ? " — " + FwS(l, "error_text") : "");

        /// <summary>업데이트 동안 꺼 둔 LAN 통로를 다시 켠다(최선 — 실패해도 던지지 않음). 켰으면 true.</summary>
        static bool FwLanResume(FwCtx c)
        {
            if (c == null || !c.LanPaused) return false;
            c.LanPaused = false;
            try { ControlClient.Call(fwControlPort, c.Key, "{\"argv\":[\"lan\"," + Json.Str(c.P) + ",\"up\",\"--json\"]}", 3000, 2000, 10000, -1, out _, out _); }
            catch (Exception) { }
            return true;
        }

        // ------------------------------------------------------------------ 본체
        static int FwCmd(ControlServer.ParsedArgs pa, int port, byte[] key)
        {
            fwControlPort = port;
            var other = pa.Flags.Where(f => f != "--json" && !FwFlags.Contains(f)).Concat(pa.Values.Keys.Where(k => !FwValued.Contains(k))).ToList();
            if (other.Count > 0 || pa.Pos.Count != 2)
                throw QuitTool(106, L.T("사용: fw <포트> <파일|빌드 폴더> [--check] [--parts a,b] [--loader] [--dry-run] [--json]", "Usage: fw <port> <file|build folder> [--check] [--parts a,b] [--loader] [--dry-run] [--json]"));
            bool check = pa.Flags.Contains("--check");
            var c = new FwCtx { Key = key };

            // ---- 대상
            var st = FwCore(c, "status", pa.Pos[0], "--json");
            if (FwS(st, "status") != "ok") throw FwQuit(c, ExitOf(st), FwS(st, "status") ?? "hub_down", "target", FwS(st, "error") ?? "");
            c.Port = (int)HubFiles.Long(st, "port");
            c.Board = FwS(st, "board"); c.Com = FwS(st, "com"); c.Cable = FwS(st, "cable");
            if (c.Port <= 0) throw FwQuit(c, 102, "no_cable", "target", L.T("대상 포트를 알 수 없음", "Unknown target port"));

            // ---- 규칙
            var prof = ProductProfile.Current;
            if (prof.Error != null) throw FwQuit(c, 106, "rejected", "rule", L.T("제품 프로필 오류(" + prof.Path + "): " + prof.Error, "Product profile error (" + prof.Path + "): " + prof.Error));
            // 넣는 것으로 방식을 고른다: 빌드 폴더·fw_nand 이미지 파일 = 보드 updater 로 굽기(Cli.FwNand.cs), 그 밖 = 이 파일의 FW 파일 업데이트
            if (!File.Exists(pa.Pos[1]) && !Directory.Exists(pa.Pos[1]))
                throw FwQuit(c, 106, "rejected", "file", L.T("폴더·파일이 없음: ", "No such folder or file: ") + pa.Pos[1]);
            if (FwIsNand(prof, c.Board, pa.Pos[1])) return FwNandCmd(pa, c, prof, check);
            if (pa.Flags.Contains("--loader") || pa.Flags.Contains("--dry-run") || pa.Values.ContainsKey("--parts"))
                throw FwQuit(c, 106, "rejected", "rule", L.T("--parts·--loader·--dry-run 은 빌드 폴더 굽기(fw_nand)에만 씀", "--parts, --loader and --dry-run apply only to writing a build folder (fw_nand)"));
            c.Fw = prof.FwFor(c.Board);
            if (c.Fw == null)
                throw FwQuit(c, 106, "rejected", "rule", L.T("보드 '" + (c.Board ?? "?") + "' 에 맞는 fw 규칙이 없음(제품 프로필 " + ProductProfile.FileName + ") — 이 보드는 FW 업데이트를 지원하지 않음",
                                                           "No fw rule matches board '" + (c.Board ?? "?") + "' (product profile " + ProductProfile.FileName + ") — firmware update is not supported for this board"));
            c.Dest = c.Fw.DestDir; c.Serial = FwPlan.Serial(c.Port);

            var cc = FwLock(c);

            // ---- 파일
            c.File = pa.Pos[1];
            c.Name = Path.GetFileName(c.File);
            if (!FwPlan.SafeName.IsMatch(c.Name ?? "") || !c.Fw.File.IsMatch(c.Name))
                throw FwQuit(c, 106, "rejected", "file", L.T("파일 이름 '" + c.Name + "' 이 규칙(" + c.Fw.FileRe + ")에 맞지 않음", "File name '" + c.Name + "' does not match the rule (" + c.Fw.FileRe + ")"));
            var fi = new FileInfo(c.File);
            if (!fi.Exists || fi.Length <= 0) throw FwQuit(c, 106, "rejected", "file", L.T("파일이 없거나 비어 있음: ", "File missing or empty: ") + c.File);
            c.Size = fi.Length;
            var sw = Stopwatch.StartNew();
            using (var fs = new FileStream(c.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
                c.Md5 = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
            FwStep(c, "file", true, sw.ElapsedMilliseconds, c.Name + " " + c.Size + " md5=" + c.Md5);
            FwSay(L.T("파일 " + c.Name + " (" + Mb(c.Size) + "MB, md5 " + c.Md5 + ")", "file " + c.Name + " (" + Mb(c.Size) + " MB, md5 " + c.Md5 + ")"));

            // ---- 구성 대조(다른 구성의 FW 는 로더 단계에서 멈춰 콘솔로도 되살릴 수 없다)
            FwCfgCheck(c, cc, fi.DirectoryName ?? ".", c.Fw.CfgFile, c.Fw.Cfg);

            // ---- 경로: 그 케이블에 lan 이 켜져 있으면 LAN(FTP), 아니면 USB 케이블
            var lan = FwLanStatus(c);
            if (Prop(lan, "enabled").ValueKind == JsonValueKind.True)
            {
                c.Route = "lan";
                c.Lan = prof.UsbLanFor(c.Board);
                if (c.Lan == null) throw FwQuit(c, 106, "rejected", "route", L.T("lan 이 켜져 있지만 보드에 맞는 usb_lan 규칙이 없음", "lan is on but no usb_lan rule matches the board"));
                lan = FwLanEnsure(c, lan);
                c.Ip = FwS(lan, "ip");
                c.Src = FwS(Prop(lan, "pc_iface"), "ip");
                c.Park = c.Lan.Inbox;
            }
            else
            {
                c.Route = "usb";
                c.Usb = prof.UsbUpdateFor(c.Board);
                if (c.Usb == null)
                    throw FwQuit(c, 106, "rejected", "route", L.T("lan 이 꺼져 있고 보드에 맞는 usb_update 규칙도 없음 — LAN 통로를 켜거나(/connect-board COMx) USB 규칙을 추가",
                                                                "lan is off and no usb_update rule matches the board — turn on the LAN path (/connect-board COMx) or add a USB rule"));
                if (FwPlan.StageConflict(c.Stage, c.Dest))
                    throw FwQuit(c, 106, "rejected", "route", L.T("usb_update.stage_dir(" + c.Stage + ")가 fw.dest_dir(" + c.Dest + ")와 같거나 그 위 — 프로필 수정 필요", "usb_update.stage_dir (" + c.Stage + ") equals or contains fw.dest_dir (" + c.Dest + ") — fix the profile"));
                c.Park = c.Stage;
            }
            FwStep(c, "route", true, 0, c.Route + (c.Ip != null ? " " + c.Ip : ""));

            // ---- 보드: 버전·여유 공간·트리거 위치에 남은 FW 파일(보드에 쓰지 않음)
            sw.Restart();
            var v = FwRunReq(c, "board", c.Fw.VersionCmd, 60, false);
            c.VersionBefore = string.Join(" ", v.Out).Trim();
            string dfDir = c.Route == "lan" ? c.Lan.Inbox : FwPlan.Parent(c.Stage);
            var df = FwRunReq(c, "board", "df -k " + dfDir + " | tail -1", 60);
            long avail = FwPlan.DfAvailKb(df.Out), need = c.Route == "lan" ? FwPlan.LanNeedKb(c.Size) : FwPlan.NeedKb(c.Size);
            if (avail < 0) throw FwQuit(c, 106, "rejected", "board", L.T("보드 여유 공간을 읽지 못함: ", "Cannot read board free space: ") + string.Join(" | ", df.Out));
            if (avail < need) throw FwQuit(c, 106, "rejected", "board", L.T("보드 여유 공간 부족: " + avail / 1024 + "MB < 필요 " + need / 1024 + "MB(" + dfDir + ")", "Not enough board space: " + avail / 1024 + " MB < needed " + need / 1024 + " MB (" + dfDir + ")"));
            var ls = FwRunReq(c, "board", "ls -1 " + c.Dest, 60);
            var fn = prof.FwNandFor(c.Board);
            var left = FwPlan.Leftovers(ls.Out, c.Fw.File, fn != null && fn.DestDir == c.Dest ? fn : null);
            if (left.Count > 0)
                throw FwQuit(c, 106, "rejected", "board", L.T(c.Dest + " 에 FW 파일이 이미 있음(" + string.Join(", ", left) + ") — 다음 부팅이 그것을 굽는다. 무엇인지 확인하고 사람이 지운 뒤에",
                                                            "A firmware file is already in " + c.Dest + " (" + string.Join(", ", left) + ") — the next boot would write it. Check it and have a person remove it first"));
            FwStep(c, "board", true, sw.ElapsedMilliseconds, "free_kb=" + avail + " need_kb=" + need);
            FwSay(L.T("보드 " + c.Board + "(" + c.P + ") 지금 버전: " + c.VersionBefore, "board " + c.Board + " (" + c.P + ") current version: " + c.VersionBefore));
            FwSay(L.T("구성 " + c.Cfg + " 일치 · 경로 " + c.Route + (c.Ip != null ? " (" + c.Ip + ")" : ""), "configuration " + c.Cfg + " matches · route " + c.Route + (c.Ip != null ? " (" + c.Ip + ")" : "")));

            if (check) return FwDone(c, true, 0, false);

            // ---- 확인 창(사람) — fw_auto 케이블은 생략
            sw.Restart();
            if (c.Auto)
            {
                FwSay(L.T("fw_auto 케이블 — 확인 창 없이 진행", "fw_auto cable — proceeding without the confirmation window"));
                FwStep(c, "confirm", true, 0, "fw_auto");
            }
            else
            {
                if (!FwConfirm(c)) throw FwQuit(c, 106, "cancelled", "confirm", L.T("확인 창에서 취소됨 — 아무것도 바꾸지 않음", "Cancelled in the confirmation window — nothing was changed"));
                FwStep(c, "confirm", true, sw.ElapsedMilliseconds);
            }

            if (c.Route == "lan") FwLanTransfer(c); else FwUsbTransfer(c);

            // ---- 업데이트 재부팅·감시
            sw.Restart();
            if (c.Route == "lan")
            {
                c.LanPaused = true;                                                 // 코어는 lan down 을 받자마자 끈다 — 실패해도 되켜게 먼저 표시
                FwSay(L.T("업데이트 재부팅 동안 LAN 통로를 끔", "turning the LAN path off during the update reboot"));
                FwCore(c, "lan", c.P, "down", "--json");
            }
            string marker = !string.IsNullOrEmpty(c.Fw.BootMarkerRe) ? c.Fw.BootMarkerRe : !string.IsNullOrEmpty(prof.LoaderMarkerRe) ? prof.LoaderMarkerRe : prof.BootRe;
            FwSay(L.T("재부팅해 업데이트 — 끝날 때까지 보드 전원을 끄지 마세요(최대 " + (c.Fw.UpdateTimeoutS + 360) / 60 + "분)", "rebooting to update — do not power off the board until it finishes (up to " + (c.Fw.UpdateTimeoutS + 360) / 60 + " min)"));
            var ub = FwRequire(c, FwCore(c, "reboot", c.P, "--json"), "update");
            var b1 = FwCore(c, "wait", c.P, "--since", FwS(ub, "rx_offset"), "--pattern", marker, "--timeout", "120", "--json");
            int boots = 0;
            if (FwS(b1, "status") == "ok")
            {
                boots = 1;
                var b2 = FwCore(c, "wait", c.P, "--since", FwS(b1, "rx_offset"), "--pattern", marker, "--timeout", c.Fw.UpdateTimeoutS.ToString(CultureInfo.InvariantCulture), "--json");
                if (FwS(b2, "status") == "ok") boots = 2;
            }
            string probe = c.Fw.VersionCmd + "; if [ -e " + c.Dest + "/" + c.Name + " ]; then echo UHFW_LEFT; else echo UHFW_GONE; fi";
            var after = FwRun(c, probe, 240);
            if (after.Status != "ok")
                throw FwQuit(c, after.Status == "busy" ? 101 : 100, after.Status ?? "timeout", "update",
                             L.T("업데이트 재부팅 뒤 셸이 돌아오지 않음(부팅 표시 " + boots + "번) — 전원을 건드리기 전에 콘솔을 확인", "The shell did not come back after the update reboot (boot markers seen: " + boots + ") — check the console before touching power"));
            bool stayed = after.Out.Any(x => x.Trim() == "UHFW_LEFT");
            c.VersionAfter = string.Join(" ", after.Out.Where(x => x.Trim() != "UHFW_LEFT" && x.Trim() != "UHFW_GONE")).Trim();
            FwStep(c, "update", !stayed, sw.ElapsedMilliseconds, "boots=" + boots + (stayed ? " file_left" : ""));
            if (stayed)
            {
                // 업데이트되지 않은 트리거 파일을 그대로 두면 다음 부팅이 바뀐다 — 트리거가 아닌 이름으로 옮겨 둔다
                FwRun(c, "mkdir -p " + c.Park + " && mv " + c.Dest + "/" + c.Name + " " + c.Park + "/notapplied.bin && sync", 120);
                throw FwQuit(c, 100, "not_applied", "update", L.T("재부팅 뒤에도 파일이 남아 있음 — 업데이트되지 않음(파일은 " + c.Park + "/notapplied.bin 으로 옮김)", "The file is still there after the reboot — not updated (moved to " + c.Park + "/notapplied.bin)"));
            }

            // ---- LAN 통로 다시 켜기(업데이트는 끝났다 — 안 올라와도 실패로 치지 않고 결과에 적는다)
            if (c.Route == "lan")
            {
                sw.Restart();
                c.LanPaused = false;
                FwSay(L.T("LAN 통로를 다시 켜고 올라오기를 기다림(최대 150초)", "turning the LAN path back on and waiting for it (up to 150 s)"));
                FwCore(c, "lan", c.P, "up", "--json");
                var la = FwLanWaitUp(c, 150);
                c.LanAfter = FwS(la, "state") == "up" ? "up" : FwLanText(la);
                FwStep(c, "lan", c.LanAfter == "up", sw.ElapsedMilliseconds, c.LanAfter);
            }
            return FwDone(c, false, boots, true);
        }

        /// <summary>잠금·케이블 설정: config cables.&lt;id&gt;.fw_lock·fw_auto·fw_cfg, 에이징 세션. 그 케이블 설정(없으면 null).</summary>
        static CableConfig FwLock(FwCtx c)
        {
            CableConfig cc = null;
            string cfgPath = HubFiles.ConfigPath(hubDir);
            if (File.Exists(cfgPath))
            {
                Config cfg;
                try { cfg = Config.Load(cfgPath); }
                catch (Exception e) { throw FwQuit(c, 106, "rejected", "lock", L.T("config.json 을 읽지 못해 FW 잠금을 확인할 수 없음: ", "Cannot read config.json to check the FW lock: ") + e.Message); }
                if (c.Cable != null) cfg.Cables.TryGetValue(c.Cable, out cc);
            }
            if (cc != null && cc.FwLock)
                throw FwQuit(c, 106, "rejected", "lock", L.T("이 케이블은 FW 잠금(config.json cables." + c.Cable + ".fw_lock: true) — 펌웨어를 넣지 않음", "This cable is FW-locked (config.json cables." + c.Cable + ".fw_lock: true) — firmware is not written"));
            c.Auto = cc != null && cc.FwAuto;
            var ss = FwCore(c, "session", "status", "--json");
            if (FwS(ss, "status") == "ok" && Items(Prop(ss, "sessions")).Any(x => HubFiles.Long(x, "port") == c.Port))
                throw FwQuit(c, 106, "rejected", "lock", L.T("포트 " + c.P + " 는 에이징 세션 중 — 세션을 끝낸 뒤에", "Port " + c.P + " has an aging session — stop the session first"));
            return cc;
        }

        /// <summary>구성 대조: dir 의 파일 이름에서 cfgFile 로 구성 이름 → 케이블 fw_cfg(없으면 규칙 cfg)와 같아야 한다. 다르면 106 cfg_mismatch.</summary>
        static void FwCfgCheck(FwCtx c, CableConfig cc, string dir, Regex cfgFile, string ruleCfg)
        {
            string expect = cc?.FwCfg ?? ruleCfg;
            c.CfgFrom = cc?.FwCfg != null ? "cables." + c.Cable + ".fw_cfg" : (c.Nand != null ? "fw_nand.cfg" : "fw.cfg");
            string[] names;
            try { names = Directory.GetFiles(dir).Select(Path.GetFileName).ToArray(); }
            catch (Exception e) { throw FwQuit(c, 106, "rejected", "cfg", L.T("파일 폴더를 읽지 못함: ", "Cannot list the file's folder: ") + e.Message); }
            c.Cfg = FwPlan.ReleaseCfg(names, cfgFile, out string cfgWhy, c.Nand != null ? "fw_nand.cfg_file_re" : "fw.cfg_file_re");
            if (c.Cfg == null) throw FwQuit(c, 106, "rejected", "cfg", cfgWhy);
            if (c.Cfg != expect)
                throw FwQuit(c, 106, "cfg_mismatch", "cfg", L.T("빌드 구성이 다름: 파일 " + c.Cfg + " ≠ 이 보드 " + expect + "(" + c.CfgFrom + ") — 굽지 않음",
                                                               "Build configuration differs: file " + c.Cfg + " ≠ this board " + expect + " (" + c.CfgFrom + ") — not written"));
            FwStep(c, "cfg", true, 0, c.Cfg + " (" + c.CfgFrom + ")");
        }

        /// <summary>LAN 통로가 up 이 아니면 올리고 90초까지 기다린다. 안 올라오면 100 lan_down. 마지막 lan 객체.</summary>
        static JsonElement FwLanEnsure(FwCtx c, JsonElement lan)
        {
            if (FwS(lan, "state") == "up") return lan;
            FwSay(L.T("LAN 통로가 아직 안 올라옴(" + FwLanText(lan) + ") — 올리고 90초까지 기다림", "LAN path not up yet (" + FwLanText(lan) + ") — bringing it up, waiting up to 90 s"));
            FwRequire(c, FwCore(c, "lan", c.P, "up", "--json"), "route");
            lan = FwLanWaitUp(c, 90);
            if (FwS(lan, "state") != "up")
                throw FwQuit(c, 100, "lan_down", "route", L.T("LAN 통로가 올라오지 않음: " + FwLanText(lan), "The LAN path did not come up: " + FwLanText(lan)));
            return lan;
        }

        static string Mb(long b) => (b / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        static string MbS(FwCtx c) => Math.Round(c.Size / 1048576.0 / Math.Max(c.XferS, 0.001), 1).ToString(CultureInfo.InvariantCulture);

        /// <summary>LAN 경로: FTP 로 inbox/uhfw_upload.part → 보드 md5 → dest_dir 로 mv(여기부터 다음 부팅이 업데이트한다).</summary>
        static void FwLanTransfer(FwCtx c)
        {
            string part = c.Lan.Inbox + "/" + FwPlan.LanPart;
            var sw = Stopwatch.StartNew();
            FwRunReq(c, "upload", "rm -f " + part, 60);
            FwSay(L.T("FTP 로 올림(" + c.Ip + ")", "uploading over FTP (" + c.Ip + ")"));
            string sent;
            var tw = Stopwatch.StartNew();
            try { sent = FtpPut.Upload(c.Ip, c.File, FwPlan.LanPart, c.Size, p => FwSay(p + "%"), c.Src); }
            catch (Exception e) when (e is IOException || e is SocketException || e is UnauthorizedAccessException)
            {
                FwRun(c, "rm -f " + part, 60);
                throw FwQuit(c, 100, "transfer_failed", "upload", L.T("FTP 전송 실패: ", "FTP transfer failed: ") + e.Message);
            }
            c.XferS = tw.Elapsed.TotalSeconds;
            if (sent != c.Md5) { FwRun(c, "rm -f " + part, 60); throw FwQuit(c, 104, "md5_mismatch", "upload", L.T("전송 중 원본이 바뀜(md5 " + sent + " ≠ " + c.Md5 + ")", "The source changed during the transfer (md5 " + sent + " ≠ " + c.Md5 + ")")); }
            FwStep(c, "upload", true, sw.ElapsedMilliseconds, "ip=" + c.Ip + (c.Src != null ? " via " + c.Src : "") + " " + MbS(c) + "MB/s");

            sw.Restart();
            FwSay(L.T("보드에서 md5 대조", "verifying md5 on the board"));
            var vr = FwRunReq(c, "verify", "sync && echo 3 > /proc/sys/vm/drop_caches && md5sum " + part, 600, false);
            string m = FwPlan.Md5Of(vr.Out, part);
            if (vr.Rc != 0 || m != c.Md5)
            {
                FwRun(c, "rm -f " + part, 60);
                bool md5Bad = (m != null && m != c.Md5) || (vr.Rc == 0 && m == null);
                throw FwQuit(c, md5Bad ? 104 : 106, md5Bad ? "md5_mismatch" : "rejected", "verify",
                             L.T("보드 대조 실패(rc " + vr.Rc + ", 보드 " + (m ?? "-") + ", PC " + c.Md5 + "): ", "Board verification failed (rc " + vr.Rc + ", board " + (m ?? "-") + ", PC " + c.Md5 + "): ") + string.Join(" | ", vr.Out.TakeLast(4)));
            }
            FwStep(c, "verify", true, sw.ElapsedMilliseconds, "md5=" + m);

            sw.Restart();
            FwRunReq(c, "place", "mv " + part + " " + c.Dest + "/" + c.Name + " && sync", 120);
            FwStep(c, "place", true, sw.ElapsedMilliseconds, c.Dest + "/" + c.Name);
        }

        /// <summary>USB 경로: 가로채기 → 이미지·USB 저장장치 → PC 복사 → 보드 md5 → dest_dir 로 mv.</summary>
        static void FwUsbTransfer(FwCtx c)
        {
            // ---- 가로채기
            var sw = Stopwatch.StartNew();
            int tries = 0;
            bool hooked = false;
            while (!hooked && tries < c.Usb.InterceptTries)
            {
                tries++;
                FwSay(L.T("재부팅하며 가로채기(" + tries + "/" + c.Usb.InterceptTries + ")", "rebooting with intercept (" + tries + "/" + c.Usb.InterceptTries + ")"));
                var rb = FwRequire(c, FwCore(c, "reboot", c.P, "--json"), "intercept");
                var w = FwCore(c, "wait", c.P, "--since", FwS(rb, "rx_offset"), "--pattern", c.Usb.InterceptAfterRe, "--timeout", "120", "--json");
                if (FwS(w, "status") != "ok") { FwSay(L.T("가로챌 줄이 120초 안에 안 보임", "intercept line not seen within 120 s")); FwRun(c, "true", 120); continue; }
                FwRequire(c, FwCore(c, "send", c.P, "{NONL}" + c.Usb.Intercept + "{ENTER}", "--json"), "intercept");
                var chk = FwRun(c, c.Usb.InterceptCheck, 120);
                if (chk.Status != "ok") throw FwQuit(c, chk.Exit, chk.Status ?? "hub_down", "intercept", chk.Error ?? "");
                hooked = chk.Rc == 0;
                if (!hooked) FwSay(L.T("가로채기 실패(intercept_check rc " + chk.Rc + ")", "intercept failed (intercept_check rc " + chk.Rc + ")"));
            }
            if (!hooked) throw FwQuit(c, 100, "timeout", "intercept", L.T(tries + "번 재부팅했지만 가로채지 못함 — 보드는 일반 부팅 상태", "Could not intercept after " + tries + " reboots — the board is in a normal boot"));
            FwStep(c, "intercept", true, sw.ElapsedMilliseconds, "tries=" + tries);

            // ---- 이미지·USB 저장장치
            sw.Restart();
            long mb = FwPlan.ImageMb(c.Size);
            FwSay(L.T("보드에 " + mb + "MB 이미지를 만들고 USB 저장장치를 켬(시리얼 " + c.Serial + ")", "creating a " + mb + " MB image and starting USB storage (serial " + c.Serial + ")"));
            FwRunReq(c, "stage", "rm -rf " + c.Stage + " && mkdir -p " + c.Stage + " && dd if=/dev/zero of=" + c.Img + " bs=1M count=" + mb + " 2>/dev/null && mkfs.vfat -n UHFW " + c.Img + " >/dev/null 2>&1", 600);
            var on = FwRun(c, FwPlan.Fill(c.Usb.GadgetOn, c.Img, c.Serial), 120);
            if (!on.Ok) { FwCleanup(c); throw FwQuit(c, on.Status == "ok" ? 106 : on.Exit, on.Status == "ok" ? "rejected" : on.Status, "stage", L.T("USB 저장장치를 켜지 못함(rc " + on.Rc + "): ", "Could not start USB storage (rc " + on.Rc + "): ") + string.Join(" | ", on.Out.TakeLast(6))); }
            FwStep(c, "stage", true, sw.ElapsedMilliseconds, "image_mb=" + mb);

            // ---- PC: 드라이브 찾기·복사
            sw.Restart();
            char? letter = null;
            var find = Stopwatch.StartNew();
            while (find.ElapsedMilliseconds < 60000)
            {
                letter = UsbVolumes.FindBySerial(c.Serial);
                if (letter != null && new DriveInfo(letter.Value + ":\\").IsReady) break;
                letter = null;
                Thread.Sleep(500);
            }
            if (letter == null) { FwCleanup(c); throw FwQuit(c, 100, "timeout", "copy", L.T("60초 안에 시리얼 " + c.Serial + " 드라이브가 Windows 에 나타나지 않음", "No drive with serial " + c.Serial + " appeared in Windows within 60 s")); }
            c.Drive = letter;
            string dst = letter.Value + ":\\" + c.Name;
            FwSay(L.T("PC 드라이브 " + letter + ": 로 복사", "copying to PC drive " + letter + ":"));
            string copied;
            var cw = Stopwatch.StartNew();
            try { copied = FwCopy(c.File, dst, c.Size); }
            catch (Exception e) { FwCleanup(c); throw FwQuit(c, 106, "rejected", "copy", L.T("복사 실패: ", "Copy failed: ") + e.Message); }
            c.XferS = cw.Elapsed.TotalSeconds;
            if (copied != c.Md5) { FwCleanup(c); throw FwQuit(c, 104, "md5_mismatch", "copy", L.T("복사 중 원본이 바뀜(md5 " + copied + " ≠ " + c.Md5 + ")", "The source changed during the copy (md5 " + copied + " ≠ " + c.Md5 + ")")); }
            Thread.Sleep(500);
            FwStep(c, "copy", true, sw.ElapsedMilliseconds, "drive=" + letter + ": " + MbS(c) + "MB/s");

            // ---- 보드: USB 끄기·이미지 안 md5·작업 폴더로 복사·다시 md5
            sw.Restart();
            FwSay(L.T("보드에서 md5 대조", "verifying md5 on the board"));
            string tmp = c.Stage + "/upload.tmp", inImg = FwMnt + "/" + c.Name;
            var vr = FwRunReq(c, "verify", c.Usb.GadgetOff + " >/dev/null 2>&1; mkdir -p " + FwMnt + " && mount -o loop,ro " + c.Img + " " + FwMnt + " && md5sum " + inImg
                                       + " && cp " + inImg + " " + tmp + " && umount " + FwMnt + " && rmdir " + FwMnt + " && rm -f " + c.Img
                                       + " && sync && echo 3 > /proc/sys/vm/drop_caches && md5sum " + tmp, 900, false);
            string m1 = FwPlan.Md5Of(vr.Out, inImg), m2 = FwPlan.Md5Of(vr.Out, tmp);
            if (vr.Rc != 0 || m1 != c.Md5 || m2 != c.Md5)
            {
                FwCleanup(c);
                bool md5Bad = (m1 != null && m1 != c.Md5) || (m2 != null && m2 != c.Md5) || (vr.Rc == 0 && (m1 == null || m2 == null));   // 해시가 다름 = 104, 명령 실패(마운트·복사·공간) = 106
                throw FwQuit(c, md5Bad ? 104 : 106, md5Bad ? "md5_mismatch" : "rejected", "verify",
                             L.T("보드 대조 실패(rc " + vr.Rc + ", 이미지 안 " + (m1 ?? "-") + ", 사본 " + (m2 ?? "-") + ", PC " + c.Md5 + "): ", "Board verification failed (rc " + vr.Rc + ", in image " + (m1 ?? "-") + ", copy " + (m2 ?? "-") + ", PC " + c.Md5 + "): ") + string.Join(" | ", vr.Out.TakeLast(4)));
            }
            FwStep(c, "verify", true, sw.ElapsedMilliseconds, "md5=" + m2);

            // ---- 트리거 위치로(여기부터 다음 부팅이 업데이트한다)
            sw.Restart();
            FwRunReq(c, "place", "mv " + tmp + " " + c.Dest + "/" + c.Name + " && rmdir " + c.Stage + " && sync", 120);
            FwStep(c, "place", true, sw.ElapsedMilliseconds, c.Dest + "/" + c.Name);
        }

        /// <summary>실패 정리(최선): USB 저장장치 끄기·loop 마운트 풀기·작업 폴더 지우기. 결과는 보지 않는다.</summary>
        static void FwCleanup(FwCtx c)
        {
            try { FwRun(c, c.Usb.GadgetOff + " >/dev/null 2>&1; umount " + FwMnt + " 2>/dev/null; rm -rf " + FwMnt + " " + c.Stage, 120); }
            catch (Quit) { }
        }

        static int FwDone(FwCtx c, bool checkOnly, int boots, bool applied)
        {
            if (jsonMode)
            {
                var o = new JObj().Set("status", "ok").Set("exit", 0L).Set("port", (long)c.Port).Set("board", c.Board ?? "").Set("com", c.Com ?? "")
                    .Set("file", c.Name).Set("size", c.Size).Set("md5", c.Md5).Set("cfg", c.Cfg).Set("cfg_from", c.CfgFrom).Set("route", c.Route).Set("auto", c.Auto)
                    .Set("version_before", c.VersionBefore ?? "");
                if (c.Ip != null) o.Set("ip", c.Ip);
                if (c.Src != null) o.Set("pc_ip", c.Src);
                if (c.Route == "usb") o.Set("serial", c.Serial);
                if (checkOnly) o.Set("check", true);
                else
                {
                    o.Set("applied", applied).Set("version_after", c.VersionAfter ?? "").Set("version_changed", c.VersionAfter != c.VersionBefore)
                     .Set("boots", (long)boots).Set("transfer_s", Math.Round(c.XferS, 1)).Set("transfer_mbps", Math.Round(c.Size / 1048576.0 / Math.Max(c.XferS, 0.001), 1));
                    if (c.Drive != null) o.Set("drive", c.Drive.Value + ":");
                    if (c.LanAfter != null) o.Set("lan_after", c.LanAfter);
                }
                o.Set("elapsed_s", Math.Round(c.Sw.Elapsed.TotalSeconds, 1)).Set("steps", c.Steps.ToArray());
                OutLine(o.ToString());
            }
            else if (checkOnly)
                OutLine(L.T("점검 통과: " + c.Board + "(" + c.P + ") ← " + c.Name + " (" + Mb(c.Size) + "MB, md5 " + c.Md5 + ") · 구성 " + c.Cfg + " · 경로 " + c.Route + (c.Auto ? " · fw_auto" : ""),
                            "check passed: " + c.Board + " (" + c.P + ") ← " + c.Name + " (" + Mb(c.Size) + " MB, md5 " + c.Md5 + ") · configuration " + c.Cfg + " · route " + c.Route + (c.Auto ? " · fw_auto" : "")));
            else
            {
                OutLine(L.T("업데이트 완료: " + c.Board + "(" + c.P + ") ← " + c.Name + " · 구성 " + c.Cfg + " · 경로 " + c.Route, "update done: " + c.Board + " (" + c.P + ") ← " + c.Name + " · configuration " + c.Cfg + " · route " + c.Route));
                OutLine(L.T("  전: ", "  before: ") + c.VersionBefore);
                OutLine(L.T("  후: ", "  after:  ") + c.VersionAfter + (c.VersionAfter == c.VersionBefore ? L.T("  (같음 — 같은 빌드?)", "  (unchanged — same build?)") : ""));
                OutLine(L.T("  전송 " + Mb(c.Size) + "MB " + Math.Round(c.XferS, 1) + "초, 부팅 표시 " + boots + "번, 전체 " + Math.Round(c.Sw.Elapsed.TotalSeconds) + "초",
                            "  transfer " + Mb(c.Size) + " MB in " + Math.Round(c.XferS, 1) + " s, boot markers " + boots + ", total " + Math.Round(c.Sw.Elapsed.TotalSeconds) + " s"));
                if (c.LanAfter != null) OutLine(L.T("  LAN 통로: ", "  LAN path: ") + c.LanAfter);
            }
            return 0;
        }

        /// <summary>복사하며 원본 md5 를 다시 잰다(복사 중 원본이 바뀌었는지). 25%마다 진행을 알린다. 대상 파일은 새로 만든다.</summary>
        static string FwCopy(string src, string dst, long size)
        {
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using (var i = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
            using (var o = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buf = new byte[1 << 20];
                long done = 0;
                int next = 25;
                int n;
                while ((n = i.Read(buf, 0, buf.Length)) > 0)
                {
                    o.Write(buf, 0, n);
                    md5.AppendData(buf, 0, n);
                    done += n;
                    if (size > 0 && done * 100 / size >= next) { FwSay(next + "%"); next += 25; }
                }
                o.Flush(true);
            }
            return Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        }

        /// <summary>트레이(감독)의 확인 창. [업데이트] = true. 창을 띄울 수 없거나 취소·시간 초과면 false·103.</summary>
        static bool FwConfirm(FwCtx c)
        {
            var spec = c.Nand != null ? FwNandConfirmSpec(c) : new JObj()
                .Set("title", L.T("UART 허브 · " + c.Board + " (" + c.P + ") 펌웨어 업데이트", "UART Hub · " + c.Board + " (" + c.P + ") firmware update"))
                .Set("head", L.T(c.Board + " (" + c.P + ")에 펌웨어를 씁니다", "Write firmware to " + c.Board + " (" + c.P + ")"))
                .Set("body", c.Route == "lan"
                    ? L.T("LAN(FTP)으로 파일을 넣고 보드를 재부팅해 업데이트합니다. 끝날 때까지 보드 전원을 끄지 마세요.\n직접 요청한 작업이 아니면 취소하세요.",
                          "The file goes over LAN (FTP), then the board reboots and updates. Do not power off the board until it finishes.\nCancel if you did not ask for this.")
                    : L.T("보드를 재부팅해 USB로 파일을 넣고 업데이트합니다. 끝날 때까지 보드 전원을 끄지 마세요.\n직접 요청한 작업이 아니면 취소하세요.",
                          "The board reboots, receives the file over USB and updates. Do not power off the board until it finishes.\nCancel if you did not ask for this."))
                .Set("bullets", new[]
                {
                    L.T("파일: ", "File: ") + c.Name + " (" + Mb(c.Size) + " MB)",
                    L.T("구성: ", "Configuration: ") + c.Cfg,
                    "md5: " + c.Md5,
                    L.T("지금: ", "Now: ") + (c.VersionBefore.Length > 110 ? c.VersionBefore.Substring(0, 110) + "…" : c.VersionBefore),
                    "COM: " + (c.Com ?? "?"),
                })
                .Set("ok", L.T("업데이트", "Update"))
                .Set("timeout_ms", 120000L);
            string okLabel = c.Nand == null ? L.T("업데이트", "Update") : c.DryRun ? L.T("시험", "Test") : L.T("굽기", "Write");
            FwSay(L.T("확인 창을 띄웠습니다 — 화면에서 [" + okLabel + "]를 눌러야 진행합니다(2분)", "confirmation window shown — press [" + okLabel + "] on screen to proceed (2 min)"));
            EnsureSupervisor();
            string reqDir = HubFiles.ReqDir(hubDir), respDir = HubFiles.RespDir(hubDir);
            int pid = Environment.ProcessId;
            string id = "cli-" + pid + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string req = Path.Combine(reqDir, id + ".json"), tmp = req + ".tmp" + pid, resp = Path.Combine(respDir, id + ".json");
            var body = new JObj().Set("id", id).Set("verb", "confirm").Set("from", "cli").Set("pid", (long)pid).Set("args", new[] { spec.ToString() });
            File.WriteAllText(tmp, body.ToString(), Utf8);
            connectCancel = Path.Combine(reqDir, id + ".cancel");                  // --parent-pipe EOF 면 창을 닫게(CancelConnect)
            File.Move(tmp, req, true);
            var sw = Stopwatch.StartNew();
            bool taken = false;
            while (true)
            {
                Thread.Sleep(100);
                string t = HubFiles.ReadShared(resp);
                if (!string.IsNullOrEmpty(t))
                {
                    JsonElement r;
                    try { using var d = JsonDocument.Parse(t); r = d.RootElement.Clone(); }
                    catch (JsonException) { continue; }
                    HubFiles.TryDelete(resp);
                    connectCancel = null;
                    if (FwS(r, "status") != "ok") throw FwQuit(c, ExitOf(r), FwS(r, "status") ?? "hub_down", "confirm", FwS(r, "error") ?? "");
                    return FwS(r, "answer") == "yes";
                }
                if (!taken && !File.Exists(req)) taken = true;
                if (!taken && sw.ElapsedMilliseconds >= ConnectPickupMs)
                {
                    HubFiles.TryDelete(req);
                    throw FwQuit(c, 103, "hub_down", "confirm", L.T("감독(트레이)이 확인 요청을 가져가지 않음", "The supervisor (tray) did not pick up the confirmation request"));
                }
                if (sw.ElapsedMilliseconds >= 140000) { CancelConnect(); connectCancel = null; return false; }
            }
        }
    }

    /// <summary>Windows: USB 시리얼 번호로 드라이브 문자 찾기(관리자 권한 없이 — 접근 권한 0 으로 열어 IOCTL 만).</summary>
    static class UsbVolumes
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

        const uint IoctlStorageGetDeviceNumber = 0x002D1080, IoctlStorageQueryProperty = 0x002D1400;
        const uint ShareReadWrite = 3, OpenExisting = 3;

        static SafeFileHandle Open(string path)
        {
            var h = CreateFileW(path, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (h.IsInvalid) { h.Dispose(); return null; }
            return h;
        }

        /// <summary>\\.\X: 가 올라앉은 디스크 번호(PhysicalDriveN). 모르면 -1.</summary>
        public static int DiskOf(char letter)
        {
            using var h = Open(@"\\.\" + letter + ":");
            if (h == null) return -1;
            var o = new byte[12];
            if (!DeviceIoControl(h, IoctlStorageGetDeviceNumber, null, 0, o, o.Length, out int n, IntPtr.Zero) || n < 8) return -1;
            return BitConverter.ToInt32(o, 4);
        }

        /// <summary>PhysicalDriveN 의 시리얼(STORAGE_DEVICE_DESCRIPTOR.SerialNumberOffset). 없으면 null.</summary>
        public static string SerialOf(int disk)
        {
            using var h = Open(@"\\.\PhysicalDrive" + disk.ToString(CultureInfo.InvariantCulture));
            if (h == null) return null;
            var q = new byte[12];                                                   // StorageDeviceProperty(0) · PropertyStandardQuery(0)
            var o = new byte[1024];
            if (!DeviceIoControl(h, IoctlStorageQueryProperty, q, q.Length, o, o.Length, out int n, IntPtr.Zero) || n < 28) return null;
            int off = BitConverter.ToInt32(o, 24);
            if (off <= 0 || off >= n) return null;
            int end = off;
            while (end < n && o[end] != 0) end++;
            return Encoding.ASCII.GetString(o, off, end - off).Trim();
        }

        /// <summary>시리얼이 serial 인 디스크의 드라이브 문자(이동식·고정 모두 본다). 없으면 null.</summary>
        public static char? FindBySerial(string serial)
        {
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); } catch (Exception) { return null; }
            foreach (var d in drives)
            {
                if (d.DriveType != DriveType.Removable && d.DriveType != DriveType.Fixed) continue;
                char l = char.ToUpperInvariant(d.Name[0]);
                int disk = DiskOf(l);
                if (disk < 0) continue;
                if (string.Equals(SerialOf(disk), serial, StringComparison.OrdinalIgnoreCase)) return l;
            }
            return null;
        }
    }
}
