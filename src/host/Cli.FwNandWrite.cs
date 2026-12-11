// 빌드 폴더 굽기(fw_nand)의 전송·쓰기·정리 — Cli.FwNand.cs 의 점검(--check 까지) 뒤에 이어진다(설계 N2, §7).
//
//   upload  파일마다 FTP 로 inbox/<이름>.part(보내며 원본 md5 다시 잼)
//   verify  한 번의 md5sum 으로 전부 대조(busybox md5sum 에 -c 가 없어 출력을 읽는다)
//   place   inbox/<이름>.part → dest_dir/<이름> 전부 + sync (실패하면 놓은 것·.part 를 지우고 지워졌는지 본다)
//   write   프로필 값으로 만든 스크립트(FwNandScript.Build)를 FTP 로 inbox 에 올려 `sh -n` 으로 문법을 보고 백그라운드로 띄운 뒤,
//           3초마다 상태 파일·스크립트/updater 프로세스·로그 끝 줄을 run 으로 본다(run 한 줄 한도·사람 우선 규칙 때문에 한 run 으로 붙잡지 않음).
//   cleanup updater 끝내기 → dest_dir 의 올린 파일 지움 → sync → ls 로 남은 것 없음 확인
//   restore (dry-run) write_restore 로 write_prepare 되돌림 → write_check 가 이제 실패하는지(= 풀렸는지) 확인·스크립트 지움
//
//   끝 상태별 처리(FwNandScript.Judge 가 정한다):
//     updater 를 띄우기 전(prepare_failed·check_failed·prepare_timeout·not_started·died_prepare·prepare_stuck·syntax)
//         = NAND 그대로 → 놓은 파일 지움·restore → 106
//     updater 가 돌았을 수 있음(failed·exited·timeout·lost·rebooted·hub_timeout)
//         dry-run   = 쓰지 않는 모드라 NAND 파티션은 그대로 → updater 끝내기·놓은 파일 지움·restore·recovery_off(복구 표시 끄기) → 100
//                     (그대로 두면 켜진 복구 표시 + SD 의 이미지로 다음 부팅이 실제로 구울 수 있다)
//         실제 굽기 = 설계 N8: 지우지도 재부팅하지도 않음(반쯤 쓰인 NAND 의 복구 재료) → 100 — 실제 굽기는 아직 연결 전(N3)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace UartHub
{
    /// <summary>쓰기 스크립트·상태 읽기·끝 판정의 순수 계산(시험에서 직접 부른다).</summary>
    public static class FwNandScript
    {
        public const string WorkDir = "/tmp/uhfw";
        public const string StateFile = WorkDir + "/state", LogFile = WorkDir + "/log";
        /// <summary>inbox 에 올리는 스크립트 이름 · ps 에서 그 스크립트를 찾는 grep 무늬(자기 자신에 안 걸리게 [u]).</summary>
        public const string ScriptName = "uhfw_nand.sh", ScriptGrep = "[u]hfw_nand\\.sh";
        /// <summary>write_prepare·write_check 에 주는 시간(초) — 넘으면 updater 를 띄우지 않고 끝낸다.</summary>
        public const int PrepLimitS = 120;
        /// <summary>스크립트가 끝나며 남기는 상태(그 밖 = 진행 중: prepare·writing).</summary>
        public static readonly string[] Terminal = { "done", "failed", "exited", "timeout", "prepare_failed", "check_failed", "prepare_timeout" };
        /// <summary>updater 를 띄우기 전에 끝난 상태(NAND 그대로).</summary>
        public static readonly string[] BeforeUpdater = { "prepare_failed", "check_failed", "prepare_timeout", "not_started", "died_prepare", "prepare_stuck", "syntax", "no_uptime", "not_sent" };

        static readonly Regex Assign = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.CultureInvariant);
        static readonly Regex ProcOk = new Regex(@"^[A-Za-z0-9._+-]{1,64}$", RegexOptions.CultureInvariant);
        static readonly Regex PollLine = new Regex(@"^UHS=(.*) P=(\d+) U=([01]) UHE$", RegexOptions.CultureInvariant);
        static readonly Regex BusyLine = new Regex(@"^UHB U=([01]) P=(\d+) S=(.*)$", RegexOptions.CultureInvariant);

        /// <summary>write_cmd 의 실행 파일 이름(VAR=값 이 아닌 첫 낱말의 basename — pidof·kill 대상). 못 찾으면 null.</summary>
        public static string ProcName(string writeCmd)
        {
            foreach (var t in (writeCmd ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Assign.IsMatch(t)) continue;
                string b = t.Substring(t.LastIndexOf('/') + 1);
                return ProcOk.IsMatch(b) ? b : null;
            }
            return null;
        }

        /// <summary>셸 작은따옴표 인용.</summary>
        public static string Q(string s) => "'" + (s ?? "").Replace("'", "'\\''") + "'";

        /// <summary>
        /// 보드 쓰기 스크립트(LF). mode = 단일 모드 인자(null = 다중 모드). 완료: 다중 = done_re, 단일 = updater 종료코드 0. fail_re 가 먼저 보이면 실패.
        /// 상태 파일은 바꿔치기(mv)로 써서 읽는 쪽이 빈 값을 보지 않게 한다. 시간은 /proc/uptime(단조 — 시계가 바뀌어도 그대로)으로 잰다.
        /// 첫 인자 = 시작 기한(보드 uptime 초): 띄우는 줄이 콘솔에 남았다가 늦게 실행되면 아무것도 하지 않고 끝난다(33, 상태 안 씀).
        /// 자기 pid 를 $W/pid 에 남긴다(ps 출력 폭에 기대지 않고 살아 있는지 본다).
        /// 종료코드·상태: 0 done · 30 prepare_failed · 31 check_failed · 32 prepare_timeout · 33 늦은 시작 · 40 failed · 41 exited &lt;rc&gt; · 42 timeout.
        /// dry-run 인데 dry_run_args 가 없으면 InvalidOperationException(실제로 쓰게 되므로 — 호출 전에 거절해야 한다).
        /// </summary>
        public static string Build(ProductProfile.FwNandRule r, string mode, bool dryRun)
        {
            if (dryRun && string.IsNullOrWhiteSpace(r.DryRunArgs)) throw new InvalidOperationException("dry-run needs fw_nand.dry_run_args");
            var args = new List<string>();
            if (mode != null) args.Add(mode);
            if (dryRun) args.Add(r.DryRunArgs);
            string cmd = r.WriteCmd + (args.Count > 0 ? " " + string.Join(" ", args) : "");
            var b = new StringBuilder();
            b.Append("#!/bin/sh\n# uart hub fw_nand writer (generated, ").Append(dryRun ? "dry-run" : "write").Append(", ").Append(mode ?? "multi").Append(")\n");
            b.Append("up(){ cut -d. -f1 /proc/uptime; }\n");
            b.Append("[ -n \"$1\" ] && [ $(up) -le \"$1\" ] || exit 33\n");
            b.Append("W=").Append(WorkDir).Append(";S=$W/state;L=$W/log;mkdir -p $W;rm -f $L;echo $$ >$W/pid;trap 'rm -f $W/pid' EXIT\n");
            b.Append("st(){ echo \"$1\" >$S.t && mv $S.t $S; }\n");
            b.Append("T0=$(up)\nst prepare\n");
            b.Append("{ ").Append(string.IsNullOrWhiteSpace(r.WritePrepare) ? ":" : r.WritePrepare).Append("; } >/dev/null 2>&1 || { st prepare_failed; exit 30; }\n");
            b.Append("{ ").Append(string.IsNullOrWhiteSpace(r.WriteCheck) ? "true" : r.WriteCheck).Append("; } >/dev/null 2>&1 || { st check_failed; exit 31; }\n");
            b.Append("[ $(( $(up) - T0 )) -lt ").Append(PrepLimitS).Append(" ] || { st prepare_timeout; exit 32; }\n");
            b.Append("st writing\n");
            b.Append("( ").Append(cmd).Append(" >$L 2>&1; rc=$?; printf '\\nUHFW_RC=%s\\n' \"$rc\" >>$L ) &\n");
            b.Append("T1=$(up)\nwhile [ $(( $(up) - T1 )) -lt ").Append(r.WriteTimeoutS).Append(" ]; do\n");
            if (!string.IsNullOrEmpty(r.FailRe)) b.Append("  grep -qE -e ").Append(Q(r.FailRe)).Append(" $L && { st failed; exit 40; }\n");
            if (mode == null) b.Append("  grep -qE -e ").Append(Q(r.DoneRe)).Append(" $L && { st done; exit 0; }\n");
            b.Append("  r=$(sed -n 's/^UHFW_RC=//p' $L)\n");
            b.Append("  [ -n \"$r\" ] && { ").Append(mode != null ? "[ \"$r\" = 0 ] && { st done; exit 0; }; " : "").Append("st \"exited $r\"; exit 41; }\n");
            b.Append("  sleep 2\ndone\nst timeout\nexit 42\n");
            return b.ToString();
        }

        /// <summary>updater 가 살아 있으면 u=1 — 좀비(죽었는데 init 이 아직 거두지 않음 — busybox pidof 는 이름으로 잡는다)는 빼고(2026-12-01 실보드: 끝낸 뒤 1초 안에 좀비로 보임).</summary>
        static string ProcTest(string proc) => proc != null ? "for x in $(pidof " + proc + ");do grep -q 'Z (zombie)' /proc/$x/status 2>/dev/null||u=1;done;" : "";
        /// <summary>쓰기 스크립트가 살아 있는 수(p): pid 파일의 프로세스 + ps 에서 찾은 수(둘 중 하나만 맞아도 돈다고 본다).</summary>
        // pid 파일의 프로세스가 정말 그 스크립트인지(/proc/<pid>/cmdline) 본다 — 남은 pid 파일의 번호가 다른 프로세스에 다시 쓰였을 수 있다
        const string PidOk = "q=$(cat " + WorkDir + "/pid 2>/dev/null)&&[ -n \"$q\" ]&&grep -q uhfw_nand /proc/$q/cmdline 2>/dev/null";
        const string ScriptAlive = "p=$(ps|grep -c '" + ScriptGrep + "');" + PidOk + "&&p=$((p+1));";

        /// <summary>상태 확인 run 명령: "UHS=&lt;상태|none&gt; P=&lt;스크립트 수&gt; U=&lt;updater 0|1&gt; UHE" 한 줄 + "UHL=&lt;로그 끝 줄&gt;"(있으면).</summary>
        public static string PollCmd(string proc)
            => ScriptAlive + "u=0;" + ProcTest(proc) + "s=$(cat " + StateFile + " 2>/dev/null);"   // 프로세스를 먼저, 상태를 나중에(그 사이에 끝나도 끝 상태를 읽게)
               + "echo \"UHS=${s:-none} P=$p U=$u UHE\";tail -n 1 " + LogFile + " 2>/dev/null|sed 's/^/UHL=/'";

        public struct Poll
        {
            public bool Valid, Updater;
            public string State, Last;
            public int Scripts;
        }

        /// <summary>PollCmd 출력 읽기. 표지 줄(UHS= … UHE)이 온전히 없으면 Valid=false(콘솔에 커널 줄이 끼어 줄이 갈라진 경우 등 — 다음 차례에 다시).</summary>
        public static Poll ParsePoll(IEnumerable<string> lines)
        {
            var p = new Poll { State = "none" };
            foreach (var l in lines ?? Enumerable.Empty<string>())
            {
                if (l == null) continue;
                var m = PollLine.Match(l.TrimEnd());
                if (!p.Valid && m.Success)
                {
                    p.Valid = true;
                    p.State = m.Groups[1].Value.Trim().Length > 0 ? m.Groups[1].Value.Trim() : "none";
                    p.Scripts = int.Parse(m.Groups[2].Value);
                    p.Updater = m.Groups[3].Value == "1";
                }
                else if (l.StartsWith("UHL=", StringComparison.Ordinal)) p.Last = l.Substring(4);
            }
            return p;
        }

        /// <summary>끝난 상태인가("exited 1" 처럼 뒤에 값이 붙은 것 포함).</summary>
        public static bool IsTerminal(string state) => Terminal.Contains((state ?? "").Split(' ')[0]);

        /// <summary>updater 를 띄우기 전에 끝난 상태인가(NAND 그대로).</summary>
        public static bool IsBeforeUpdater(string end) => BeforeUpdater.Contains((end ?? "").Split(' ')[0]);

        /// <summary>
        /// 폴링 한 번의 판정: 끝 상태 또는 null(계속 기다림).
        ///   스크립트가 남긴 끝 상태 → 그것 · 상태가 있는데 스크립트·updater 가 둘 다 없음 → prepare 였으면 died_prepare, 아니면 lost
        ///   상태 파일 없음 + 아무것도 안 돎 → 한 번이라도 상태를 봤으면 lost(재부팅 등으로 사라짐), 아니면 10초 뒤 not_started
        /// </summary>
        public static string Judge(Poll p, bool seenState, double elapsedS)
        {
            if (!p.Valid) return null;
            bool running = p.Scripts > 0 || p.Updater;
            if (p.State != "none")
            {
                if (IsTerminal(p.State)) return p.State;
                if (running) return null;
                return p.State == "prepare" ? "died_prepare" : "lost";
            }
            if (running) return null;
            if (seenState) return "lost";
            return elapsedS >= 10 ? "not_started" : null;
        }

        /// <summary>앞선 쓰기 흔적 확인 명령(읽기만): "UHB U=&lt;updater&gt; P=&lt;스크립트 수&gt; S=&lt;상태|none&gt;".</summary>
        public static string BusyCheckCmd(string proc)
            => ScriptAlive + "u=0;" + ProcTest(proc) + "s=$(cat " + StateFile + " 2>/dev/null);echo \"UHB U=$u P=$p S=${s:-none}\"";

        /// <summary>BusyCheckCmd 출력. 못 읽으면 null.</summary>
        public static (bool updater, int scripts, string state)? ParseBusy(IEnumerable<string> lines)
        {
            foreach (var l in lines ?? Enumerable.Empty<string>())
            {
                var m = BusyLine.Match((l ?? "").TrimEnd());
                if (m.Success) return (m.Groups[1].Value == "1", int.Parse(m.Groups[2].Value), m.Groups[3].Value.Trim().Length > 0 ? m.Groups[3].Value.Trim() : "none");
            }
            return null;
        }

        /// <summary>
        /// updater 와 쓰기 스크립트 끝내기 + 확인: updater 를 먼저(부모 서브셸이 바로 거두게 — 부모를 먼저 죽이면 init 이 거둘 때까지 좀비로 남는다),
        /// 그다음 스크립트·서브셸. updater 가 8초 안에 안 죽으면 kill -9. 끝 표지 "UH_KILL=ok|left"(left = 아직 살아 있음 — 전원 막기를 풀면 안 됨).
        /// </summary>
        public static string KillCmd(string proc)
            => (proc != null ? "a(){ u=0;" + ProcTest(proc) + "[ $u = 1 ];};kill $(pidof " + proc + ") 2>/dev/null;" : "a(){ false;};")
               + PidOk + "&&kill $q 2>/dev/null;for p in $(ps|grep '" + ScriptGrep + "'|sed 's/^ *\\([0-9]*\\).*/\\1/');do kill $p 2>/dev/null;done;"
               + "i=0;while a&&[ $i -lt 8 ];do sleep 1;i=$((i+1));done;"
               + (proc != null ? "a&&{ kill -9 $(pidof " + proc + ") 2>/dev/null;sleep 1;};" : "")
               + "a&&echo UH_KILL=left||echo UH_KILL=ok";

        /// <summary>KillCmd 출력이 "끝냄 확인"인가.</summary>
        public static bool KillOk(IEnumerable<string> lines) => (lines ?? Enumerable.Empty<string>()).Any(l => (l ?? "").Trim() == "UH_KILL=ok");

        /// <summary>
        /// 지우기(+ 확인) 명령: inbox 의 .part·스크립트, placed 면 dest_dir 의 올린 이름 → sync → 이름마다 [ -e ] 로 남았는지(FAT 는 대소문자 무시로 찾는다)
        /// → "UHLEFT=&lt;이름&gt;" 줄들 + 끝 표지 "UH_LEFT_N=&lt;남은 수&gt;"(이름 줄이 커널 줄에 깨져도 수로 안다).
        /// </summary>
        public static string RemoveCmd(string inbox, string dest, IEnumerable<string> names, bool placed)
        {
            var n = names.ToList();
            return "cd " + inbox + " && rm -f " + string.Join(" ", n.Select(x => x + ".part")) + " " + ScriptName
                   + (placed ? "; cd " + dest + " && rm -f " + string.Join(" ", n) : "") + "; sync; " + LeftCmd(dest, n);
        }

        /// <summary>남았는지 확인 명령(읽기만): 이름마다 [ -e dest/이름 ] → UHLEFT= 줄 + UH_LEFT_N=&lt;수&gt;.</summary>
        public static string LeftCmd(string dest, IEnumerable<string> names)
            => "c=0;for n in " + string.Join(" ", names) + ";do [ -e " + dest + "/$n ]&&{ echo UHLEFT=$n;c=$((c+1));};done;echo UH_LEFT_N=$c";

        static readonly Regex LeftN = new Regex(@"^UH_LEFT_N=(\d+)$", RegexOptions.CultureInvariant);

        /// <summary>LeftCmd 출력 → 남은 수(못 읽으면 -1)와 이름들.</summary>
        public static (int count, List<string> names) ParseLeft(IEnumerable<string> lines)
        {
            int n = -1;
            var names = new List<string>();
            foreach (var l in lines ?? Enumerable.Empty<string>())
            {
                string t = (l ?? "").Trim();
                var m = LeftN.Match(t);
                if (m.Success) n = int.Parse(m.Groups[1].Value);
                else if (t.StartsWith("UHLEFT=", StringComparison.Ordinal)) names.Add(t.Substring(7));
            }
            return (n, names);
        }

        /// <summary>
        /// 시간 한도에서의 끝 판정(A): 마지막으로 읽은 상태가 prepare 이고 그때 스크립트가 돌고 있었을 때만 prepare_stuck(updater 를 띄우기 전),
        /// 그 밖(상태를 못 봤음 — 계속 busy·표지 깨짐 — 이나 writing)은 hub_timeout(updater 가 돌았을 수 있음).
        /// </summary>
        public static string TimeoutEnd(bool lastValid, string lastState, int lastScripts, bool lastUpdater)
            => lastValid && lastState == "prepare" && lastScripts > 0 && !lastUpdater ? "prepare_stuck" : "hub_timeout";
    }

    public static partial class Cli
    {
        /// <summary>run 을 사람 입력(busy) 동안 몇 번 다시 해 본다(보내지 않았으므로 안전). quiet 면 허브 통신 실패도 결과로.</summary>
        static RunRes FwRunRetry(FwCtx c, string cmd, int timeoutS, bool quiet, int tries = 3)
        {
            RunRes r = null;
            for (int i = 0; i < tries; i++)
            {
                r = quiet ? FwRunQuiet(c, cmd, timeoutS) : FwRun(c, cmd, timeoutS);
                if (r.Status != "busy") break;
                FwSay(L.T("사람이 콘솔을 쓰는 중(" + (r.Error ?? "busy") + ") — 다시 시도 " + (i + 1) + "/" + tries, "a person is using the console (" + (r.Error ?? "busy") + ") — retrying " + (i + 1) + "/" + tries));
                Thread.Sleep(5000);
            }
            return r;
        }

        /// <summary>updater·쓰기 스크립트 끝내기(확인까지, 최선 — 던지지 않음). 끝났음을 확인했으면 true.</summary>
        static bool FwNandKill(FwCtx c)
        {
            var k = FwRunRetry(c, FwNandScript.KillCmd(FwNandScript.ProcName(c.Nand.WriteCmd)), 40, true);
            return k.Status == "ok" && FwNandScript.KillOk(k.Out);
        }

        /// <summary>
        /// 올린 .part·스크립트와(placed 면) dest_dir 에 놓은 파일을 지우고 ls 로 확인한다(최선 — 던지지 않음).
        /// 지워졌으면 true(c.Placed = false), 아니면 false 와 남은 것/확인 못 한 이유.
        /// </summary>
        static bool FwNandRemove(FwCtx c, bool placed, out string left)
        {
            var names = c.NFiles.Select(f => f.Name).ToList();
            var rr = FwRunRetry(c, FwNandScript.RemoveCmd(c.Lan.Inbox, c.Nand.DestDir, names, placed), 120, true);
            var (n, l) = rr.Status == "ok" ? FwNandScript.ParseLeft(rr.Out) : (-1, new List<string>());
            if (n < 0 && rr.Status == "ok")
            {
                var again = FwRunRetry(c, FwNandScript.LeftCmd(c.Nand.DestDir, names), 60, true);   // 끝 표지가 커널 줄에 깨졌을 수 있다 — 확인만 한 번 더
                if (again.Status == "ok") (n, l) = FwNandScript.ParseLeft(again.Out);
            }
            if (n < 0)
            {
                left = L.T("확인 못 함(" + rr.Status + (rr.Rc >= 0 ? " rc " + rr.Rc : "") + ")", "not verified (" + rr.Status + (rr.Rc >= 0 ? " rc " + rr.Rc : "") + ")");
                return false;
            }
            if (n > 0) { left = n + L.T("개 남음", " left") + (l.Count > 0 ? ": " + string.Join(", ", l) : ""); return false; }
            c.Placed = false;
            left = null;
            return true;
        }

        static string RemovedText(bool ok, string left)
            => ok ? L.T("놓은 파일 지움(확인됨)", "placed files removed (verified)")
                  : L.T("놓은 파일이 남았을 수 있음 — " + left + " — 사람이 확인", "placed files may remain — " + left + " — have a person check");

        /// <summary>upload → verify → place.</summary>
        static void FwNandTransfer(FwCtx c)
        {
            string inbox = c.Lan.Inbox;
            var sw = Stopwatch.StartNew();
            FwRunReq(c, "upload", "cd " + inbox + " && rm -f " + string.Join(" ", c.NFiles.Select(f => f.Name + ".part")) + " " + FwNandScript.ScriptName, 60);
            var tw = Stopwatch.StartNew();
            int i = 0;
            foreach (var f in c.NFiles)
            {
                i++;
                FwSay(L.T("FTP 로 올림 " + i + "/" + c.NFiles.Count + " " + f.Name + " (" + Mb(f.Size) + "MB)", "uploading over FTP " + i + "/" + c.NFiles.Count + " " + f.Name + " (" + Mb(f.Size) + " MB)"));
                string sent;
                try { sent = FtpPut.Upload(c.Ip, f.Local, f.Name + ".part", f.Size, f.Size >= (32L << 20) ? p => FwSay(f.Name + " " + p + "%") : (Action<int>)null, c.Src); }
                catch (Exception e) when (e is IOException || e is SocketException || e is UnauthorizedAccessException)
                {
                    FwNandRemove(c, false, out _);
                    throw FwQuit(c, 100, "transfer_failed", "upload", L.T("FTP 전송 실패(" + f.Name + "): ", "FTP transfer failed (" + f.Name + "): ") + e.Message);
                }
                if (sent != f.Md5)
                {
                    FwNandRemove(c, false, out _);
                    throw FwQuit(c, 104, "md5_mismatch", "upload", L.T("전송 중 원본이 바뀜(" + f.Name + " md5 " + sent + " ≠ " + f.Md5 + ")", "The source changed during the transfer (" + f.Name + " md5 " + sent + " ≠ " + f.Md5 + ")"));
                }
            }
            c.XferS = tw.Elapsed.TotalSeconds;
            FwStep(c, "upload", true, sw.ElapsedMilliseconds, c.NFiles.Count + " files ip=" + c.Ip + " " + MbS(c) + "MB/s");

            sw.Restart();
            FwSay(L.T("보드에서 md5 대조(" + c.NFiles.Count + "개)", "verifying md5 on the board (" + c.NFiles.Count + " files)"));
            var vr = FwRunReq(c, "verify", "cd " + inbox + " && sync && echo 3 > /proc/sys/vm/drop_caches && md5sum " + string.Join(" ", c.NFiles.Select(f => f.Name + ".part")), 600, false);
            var bad = new List<string>();
            bool hashDiff = false;
            foreach (var f in c.NFiles)
            {
                string m = FwPlan.Md5Of(vr.Out, f.Name + ".part");
                if (m == f.Md5) continue;
                bad.Add(f.Name + "=" + (m ?? "-"));
                if (m != null || vr.Rc == 0) hashDiff = true;
            }
            if (vr.Rc != 0 || bad.Count > 0)
            {
                FwNandRemove(c, false, out _);
                throw FwQuit(c, hashDiff ? 104 : 106, hashDiff ? "md5_mismatch" : "rejected", "verify",
                             L.T("보드 대조 실패(rc " + vr.Rc + "): " + string.Join(", ", bad) + " — " + string.Join(" | ", vr.Out.TakeLast(3)),
                                 "Board verification failed (rc " + vr.Rc + "): " + string.Join(", ", bad) + " — " + string.Join(" | ", vr.Out.TakeLast(3))));
            }
            FwStep(c, "verify", true, sw.ElapsedMilliseconds, c.NFiles.Count + " md5 ok");

            sw.Restart();
            c.Placed = true;                                                        // 여기부터 dest_dir 에 놓였을 수 있다(실패 결과에 목록을 싣는다)
            var pr = FwRunRetry(c, FwNandPlan.PlaceCmd(inbox, c.Nand.DestDir, c.NFiles.Select(f => f.Name)), 120, false);
            if (!pr.Ok)
            {
                bool gone = FwNandRemove(c, true, out string left);
                throw FwQuit(c, pr.Status == "ok" ? 106 : pr.Exit, pr.Status == "ok" ? "rejected" : pr.Status ?? "hub_down", "place",
                             L.T("놓기 실패(" + pr.Status + " rc " + pr.Rc + ") — ", "Placing failed (" + pr.Status + " rc " + pr.Rc + ") — ") + RemovedText(gone, left) + " | " + string.Join(" | ", pr.Out.TakeLast(3)));
            }
            FwStep(c, "place", true, sw.ElapsedMilliseconds, c.Nand.DestDir + " " + string.Join(",", c.NFiles.Select(f => f.Name)));
        }

        /// <summary>write: 스크립트 올리기·문법 확인·띄우기·상태 폴링. done 이 아니면 끝 상태별로 정리하고 끝낸다(머리 주석).</summary>
        static void FwNandWrite(FwCtx c)
        {
            var r = c.Nand;
            string proc = FwNandScript.ProcName(r.WriteCmd);
            string sp = c.Lan.Inbox + "/" + FwNandScript.ScriptName;
            var sw = Stopwatch.StartNew();
            string script = FwNandScript.Build(r, c.Mode, c.DryRun);
            string tmp = Path.Combine(Path.GetTempPath(), "uhfw_nand_" + Environment.ProcessId + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".sh");
            try
            {
                File.WriteAllText(tmp, script, new UTF8Encoding(false));
                FtpPut.Upload(c.Ip, tmp, FwNandScript.ScriptName, new FileInfo(tmp).Length, null, c.Src);
            }
            catch (Exception e) when (e is IOException || e is SocketException || e is UnauthorizedAccessException)
            {
                bool gone = FwNandRemove(c, true, out string left);
                throw FwQuit(c, 100, "transfer_failed", "write", L.T("쓰기 스크립트 전송 실패 — ", "Uploading the write script failed — ") + RemovedText(gone, left) + ": " + e.Message);
            }
            finally { try { File.Delete(tmp); } catch (Exception) { } }

            // 문법(프로필 명령의 따옴표 등) — 깨진 스크립트는 prepare 에서 멈춰 시간 초과로 잘못 보인다. 같은 run 으로 보드 uptime(시작 기한의 기준)
            var sx = FwRunRetry(c, "sh -n " + sp + " && cut -d. -f1 /proc/uptime", 60, false);
            long upNow = -1;
            if (sx.Status == "ok" && sx.Rc == 0)
                foreach (var l in sx.Out) if (long.TryParse(l.Trim(), out long u)) upNow = u;
            if (sx.Status != "ok" || sx.Rc != 0 || upNow < 0)
                FwNandEndBeforeUpdater(c, sx.Status == "ok" ? (sx.Rc != 0 ? "syntax" : "no_uptime") : "not_sent", sx.Status != "ok" ? sx.Exit : 106, sx.Status != "ok" ? sx.Status : "rejected", string.Join(" | ", sx.Out.TakeLast(3)));
            var upSw = Stopwatch.StartNew();                                        // 시작 기한 = 그 시도 때의 보드 uptime + 45초(B) — 띄우는 줄이 콘솔에 남았다가 늦게 실행되면 스크립트가 그냥 끝난다

            FwSay(L.T((c.DryRun ? "dry-run(" + r.DryRunArgs + ")" : "NAND 쓰기") + " 시작 — 모드 " + (c.Mode ?? "다중") + ", 최대 " + r.WriteTimeoutS + "초",
                      (c.DryRun ? "dry-run (" + r.DryRunArgs + ")" : "NAND write") + " started — mode " + (c.Mode ?? "multi") + ", up to " + r.WriteTimeoutS + " s"));
            c.Writing = true;                                                       // 여기부터 떴을 수 있다(허브가 끊겨 끝나도 결과에 writing 을 싣는다)
            RunRes ln = null;
            for (int i = 0; i < 3; i++)
            {
                long deadline = upNow + (long)upSw.Elapsed.TotalSeconds + 45;
                ln = FwRun(c, "rm -f " + FwNandScript.StateFile + " " + FwNandScript.LogFile + " " + FwNandScript.WorkDir + "/pid; (sh " + sp + " " + deadline + " >/dev/null 2>&1 &)", 30);
                if (ln.Status != "busy") break;
                FwSay(L.T("사람이 콘솔을 쓰는 중 — 다시 시도 " + (i + 1) + "/3", "a person is using the console — retrying " + (i + 1) + "/3"));
                System.Threading.Thread.Sleep(5000);
            }
            bool notSent = ln.Status == "busy" || ln.Status == "rejected" || ln.Status == "no_cable" || (ln.Status == "ok" && ln.Rc != 0);
            if (notSent)
                FwNandEndBeforeUpdater(c, "not_sent", ln.Status == "ok" ? 106 : ln.Exit, ln.Status == "ok" ? "rejected" : ln.Status, ln.Error ?? string.Join(" | ", ln.Out.TakeLast(3)));
            // ok 또는 stranded·interrupted·timeout(떴을 수 있음) — 폴링이 판정

            sw.Restart();
            string end = null, lastState = "none", last = null;
            bool seen = false, lastValid = false, lastUpdater = false;
            int lastScripts = 0;
            int hubDown = 0;
            long lastSay = 0;
            int limitS = FwNandScript.PrepLimitS + r.WriteTimeoutS + 30;
            while (end == null)
            {
                Thread.Sleep(3000);
                var pr = FwRunQuiet(c, FwNandScript.PollCmd(proc), 30);
                if (pr.Rebooted) { end = "rebooted"; break; }
                if (pr.Status == "hub_down") { if (++hubDown >= 10) { end = "hub_lost"; break; } }
                else hubDown = 0;
                if (pr.Status != "ok") lastValid = false;
                if (pr.Status == "ok")
                {
                    var p = FwNandScript.ParsePoll(pr.Out);
                    lastValid = p.Valid;
                    if (p.Valid)
                    {
                        lastScripts = p.Scripts; lastUpdater = p.Updater;
                        if (p.Last != null) last = p.Last;
                        if (p.State != "none") { seen = true; lastState = p.State; }
                        end = FwNandScript.Judge(p, seen, sw.Elapsed.TotalSeconds);
                        if (end != null) break;
                    }
                }
                // busy(사람 입력)·timeout·표지 줄이 깨진 출력은 다음 차례에 다시 본다
                if (sw.Elapsed.TotalSeconds >= limitS) { end = FwNandScript.TimeoutEnd(lastValid, lastState, lastScripts, lastUpdater); break; }
                if (sw.ElapsedMilliseconds - lastSay >= 30000)
                {
                    lastSay = sw.ElapsedMilliseconds;
                    FwSay(L.T("쓰는 중 " + (int)sw.Elapsed.TotalSeconds + "초(" + lastState + ")" + (last != null ? " — " + last : ""),
                              "writing " + (int)sw.Elapsed.TotalSeconds + " s (" + lastState + ")" + (last != null ? " — " + last : "")));
                }
            }
            c.WriteS = sw.Elapsed.TotalSeconds;
            if (end == "hub_lost")
                throw FwQuit(c, 103, "hub_down", "write", L.T("쓰는 중 허브와 30초 넘게 통신이 끊김 — 보드 상태를 모름. 전원을 건드리기 전에 콘솔과 " + FwNandScript.LogFile + " 를 사람이 확인",
                                                            "Lost the hub for over 30 s while writing — the board state is unknown. Have a person check the console and " + FwNandScript.LogFile + " before touching power"));
            if (end == "prepare_stuck") FwNandKill(c);                              // prepare 에서 멈춘 스크립트 — updater 를 띄우기 전에 끝낸다
            var lt = FwRunQuiet(c, "tail -n 20 " + FwNandScript.LogFile + " 2>/dev/null", 30);
            if (lt.Status == "ok") c.LogTail = lt.Out;
            string head = end.Split(' ')[0];
            if (head == "done")
            {
                if (!c.DryRun) c.NandWritten = true;                                // 여기부터의 실패는 "썼고 재부팅 전/후" 로 보고(FwQuit)
                FwStep(c, "write", true, sw.ElapsedMilliseconds, (c.DryRun ? "dry-run " : "") + "done " + Math.Round(c.WriteS, 1) + "s");
                return;
            }
            string tail = c.LogTail != null && c.LogTail.Count > 0 ? " | " + string.Join(" | ", c.LogTail.TakeLast(3)) : "";
            if (FwNandScript.IsBeforeUpdater(end)) FwNandEndBeforeUpdater(c, end, 106, "rejected", tail);

            bool timedOut = head == "timeout" || head == "hub_timeout";
            string status = timedOut ? "write_timeout" : "write_failed";
            string rebootNote = head == "rebooted"
                ? L.T(" 보드가 쓰는 중 재부팅됨 — 복구 표시가 켜진 채 SD 에 이미지가 있었으면 부트로더가 그것을 구웠을 수 있음(버전 확인).", " The board rebooted while writing — with the recovery mark on and images on the SD card the boot loader may have written them (check the version).")
                : "";
            if (c.DryRun)
            {
                // 쓰지 않는 모드 — NAND 파티션은 그대로. 켜진 복구 표시 + 남은 이미지로 다음 부팅이 실제로 굽지 않게 모두 되돌린다
                bool killed = FwNandKill(c);
                bool gone = FwNandRemove(c, true, out string left);
                string rwhy = L.T("updater 가 끝나지 않아 되돌리지 않음(전원 끄기 막기 유지)", "the updater did not stop, so it was not undone (power-off guard kept)");
                bool released = killed && FwNandRestore(c, false, out rwhy);
                string rec = "";
                if (!string.IsNullOrWhiteSpace(r.RecoveryOff))
                {
                    var ro = FwRunRetry(c, r.RecoveryOff, 60, true);
                    rec = ro.Ok ? L.T(" 복구 표시 끔(recovery_off).", " Recovery mark cleared (recovery_off).") : L.T(" 복구 표시를 끄지 못함(recovery_off " + ro.Status + " rc " + ro.Rc + ") — 켜져 있을 수 있음.", " Could not clear the recovery mark (recovery_off " + ro.Status + " rc " + ro.Rc + ") — it may be on.");
                }
                else rec = L.T(" 복구 표시가 켜져 있을 수 있음(프로필 recovery_off 없음).", " The recovery mark may be on (no recovery_off in the profile).");
                c.Writing = false;
                throw FwQuit(c, 100, status, "write",
                             L.T("dry-run " + (timedOut ? "시간 초과" : "실패") + "(" + end + ", " + (int)c.WriteS + "초) — 쓰지 않는 모드라 NAND 파티션은 그대로. " + RemovedText(gone, left) + ". " + (released ? "write_prepare 되돌림." : "write_prepare 를 되돌리지 못함(" + rwhy + ").") + rec + rebootNote + tail,
                                 "dry-run " + (timedOut ? "timed out" : "failed") + " (" + end + ", " + (int)c.WriteS + " s) — no-write mode, NAND partitions unchanged. " + RemovedText(gone, left) + ". " + (released ? "write_prepare undone." : "Could not undo write_prepare (" + rwhy + ").") + rec + rebootNote + tail));
            }
            // 실제 굽기(N8): 반쯤 쓰였을 수 있는 NAND — 복구 재료인 SD 파일을 남기고 재부팅하지 않는다
            throw FwQuit(c, 100, status, "write",
                         L.T("쓰기 " + (timedOut ? "시간 초과" : "실패") + "(" + end + ", " + (int)c.WriteS + "초) — NAND 가 반쯤 쓰였을 수 있음. " + c.Nand.DestDir + " 의 파일을 남기고 재부팅하지 않았습니다 — 전원을 건드리기 전에 콘솔과 로그(" + FwNandScript.LogFile + ")를 사람이 확인." + rebootNote + tail,
                             "Write " + (timedOut ? "timed out" : "failed") + " (" + end + ", " + (int)c.WriteS + " s) — NAND may be half written. The files in " + c.Nand.DestDir + " were left and the board was not rebooted — have a person check the console and the log (" + FwNandScript.LogFile + ") before touching power." + rebootNote + tail));
        }

        /// <summary>updater 를 띄우기 전에 끝남(NAND 그대로): 스크립트·updater 끝내기(혹시) → 놓은 파일 지움 → write_prepare 되돌림 → 끝낸다.</summary>
        static void FwNandEndBeforeUpdater(FwCtx c, string why, int code, string status, string detail)
        {
            bool killed = FwNandKill(c);
            bool gone = FwNandRemove(c, true, out string left);
            string rwhy = L.T("updater 가 끝나지 않아 되돌리지 않음(전원 끄기 막기 유지)", "the updater did not stop, so it was not undone (power-off guard kept)");
            bool released = killed && FwNandRestore(c, false, out rwhy);
            c.Writing = false;
            throw FwQuit(c, code, status ?? "rejected", "write",
                         L.T("updater 를 띄우기 전에 끝남(" + why + ") — NAND 그대로. " + RemovedText(gone, left) + ". " + (released ? "write_prepare 되돌림." : "write_prepare 를 되돌리지 못함(" + rwhy + ").") + (string.IsNullOrEmpty(detail) ? "" : " " + detail),
                             "Ended before the updater started (" + why + ") — NAND unchanged. " + RemovedText(gone, left) + ". " + (released ? "write_prepare undone." : "Could not undo write_prepare (" + rwhy + ").") + (string.IsNullOrEmpty(detail) ? "" : " " + detail)));
        }

        /// <summary>cleanup: updater 끝내기 → dest_dir 의 올린 파일 지움 → sync → ls 로 확인. 남거나 확인 못 하면 100 cleanup_failed(재부팅하지 않음).</summary>
        static void FwNandCleanup(FwCtx c)
        {
            var sw = Stopwatch.StartNew();
            bool killed = FwNandKill(c);
            if (!killed)
                throw FwQuit(c, 100, "cleanup_failed", "cleanup", L.T("updater 가 끝나지 않음(kill -9 뒤에도) — 놓은 파일·전원 끄기 막기를 그대로 두고 재부팅하지 않음, 사람이 확인", "The updater did not stop (even after kill -9) — placed files and the power-off guard were left, not rebooted; have a person check"));
            bool gone = FwNandRemove(c, true, out string left);
            if (!gone)
                throw FwQuit(c, 100, "cleanup_failed", "cleanup", L.T("정리 확인 실패 — " + left + " — 재부팅하지 않음, 사람이 확인", "Cleanup not verified — " + left + " — not rebooted, have a person check"));
            c.Writing = false;
            FwStep(c, "cleanup", true, sw.ElapsedMilliseconds, c.Nand.DestDir + " clean");
        }

        /// <summary>
        /// restore: write_restore(있으면)·스크립트 지움 → write_check 가 이제 실패하는지(= write_prepare 가 풀렸는지) 확인. 풀렸으면 true.
        /// record 면 단계로 남긴다. write_check 가 없으면 write_restore 의 rc 로만 본다.
        /// </summary>
        static bool FwNandRestore(FwCtx c, bool record, out string why)
        {
            var sw = Stopwatch.StartNew();
            var r = c.Nand;
            string cmd = (string.IsNullOrWhiteSpace(r.WriteRestore) ? ":" : r.WriteRestore) + "; rm -f " + c.Lan.Inbox + "/" + FwNandScript.ScriptName + "; sync";
            var rr = FwRunRetry(c, cmd, 60, true);
            bool ok;
            if (rr.Status != "ok") { ok = false; why = "write_restore " + rr.Status; }
            else if (!string.IsNullOrWhiteSpace(r.WriteCheck))
            {
                var ck = FwRunRetry(c, r.WriteCheck, 60, true);
                ok = ck.Status == "ok" && ck.Rc != 0;
                why = ok ? null : ck.Status != "ok" ? "write_check " + ck.Status : L.T("write_check 가 아직 통과(되돌려지지 않음)", "write_check still passes (not undone)");
            }
            else { ok = rr.Rc == 0; why = ok ? null : "write_restore rc " + rr.Rc; }
            if (record) FwStep(c, "restore", ok, sw.ElapsedMilliseconds, why);
            return ok;
        }

        /// <summary>dry-run 끝 restore — 풀리지 않으면 100 restore_failed(재부팅 전까지 write_prepare 가 남는다).</summary>
        static void FwNandRestoreOrQuit(FwCtx c)
        {
            if (FwNandRestore(c, true, out string why)) return;
            throw FwQuit(c, 100, "restore_failed", "restore", L.T("dry-run 은 끝났지만 write_prepare 를 되돌리지 못함(" + why + ") — 재부팅 전까지 남음(예: 전원 끄기 막기). 사람이 확인",
                                                               "The dry-run finished but write_prepare could not be undone (" + why + ") — it stays until reboot (e.g. the power-off guard). Have a person check"));
        }
    }
}
