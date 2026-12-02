// 빌드 폴더 실제 굽기(설계 N3)의 끝: 정리(올린 파일을 지운 것까지 확인)가 끝난 뒤 재부팅·확인 — Cli.FwNand.cs 가 부른다.
//
//   재부팅 전 boot_id(없으면 uptime)를 읽어 둠 → LAN 통로 잠시 끔(lan down) → reboot_cmd 를 send 로(예: sync;reboot -f — 사용자 영역을 지운 뒤라
//   K 스크립트를 돌리지 않는 강제 재부팅, 사람이 치고 있으면 몇 번 다시) → boot_marker_re(없으면 loader_marker_re·boot_re) 1번 → 셸이 돌아오면 version_cmd
//   → boot_id 가 바뀌었는지(= 정말 재부팅했는지 — 같으면 reboot_pending) → dest_dir 에 남은 것 → LAN 통로 다시 켬(최선, 실패로 치지 않음).
//   NAND 를 쓴 뒤의 실패는 FwQuit 이 reboot_pending(재부팅 전)·applied(재부팅 뒤)로 바꿔 보고한다 — "아직 안 씀"으로 보이면 다시 굽게 된다.
using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace UartHub
{
    public static partial class Cli
    {
        static readonly Regex BootIdRe = new Regex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant);
        const string BootIdCmd = "cat /proc/sys/kernel/random/boot_id 2>/dev/null; cut -d. -f1 /proc/uptime";

        /// <summary>BootIdCmd 출력 → (boot_id 또는 null, uptime 또는 -1).</summary>
        static (string id, long up) ParseBootId(RunRes r)
        {
            string id = null; long up = -1;
            if (r == null || r.Status != "ok") return (null, -1);
            foreach (var l in r.Out)
            {
                string t = (l ?? "").Trim();
                if (BootIdRe.IsMatch(t)) id = t;
                else if (long.TryParse(t, out long u)) up = u;
            }
            return (id, up);
        }

        static int FwNandReboot(FwCtx c, ProductProfile prof)
        {
            var r = c.Nand;
            var sw = Stopwatch.StartNew();
            var (id0, up0) = ParseBootId(FwRunRetry(c, BootIdCmd, 30, true));
            c.LanPaused = true;                                                     // 코어는 lan down 을 받자마자 끈다 — 실패해도 되켜게 먼저 표시
            FwSay(L.T("재부팅 동안 LAN 통로를 끔", "turning the LAN path off during the reboot"));
            FwCore(c, "lan", c.P, "down", "--json");

            string marker = !string.IsNullOrEmpty(r.BootMarkerRe) ? r.BootMarkerRe : !string.IsNullOrEmpty(prof.LoaderMarkerRe) ? prof.LoaderMarkerRe : prof.BootRe;
            FwSay(L.T("재부팅(" + r.RebootCmd + ") — 셸이 돌아올 때까지 보드 전원을 끄지 마세요(최대 " + (r.UpdateTimeoutS + 120) / 60 + "분)",
                      "rebooting (" + r.RebootCmd + ") — do not power off the board until the shell is back (up to " + (r.UpdateTimeoutS + 120) / 60 + " min)"));
            JsonElement sb = default;
            for (int i = 0; i < 3; i++)
            {
                sb = FwCore(c, "send", c.P, "{NONL}" + r.RebootCmd + "{ENTER}", "--json");
                if (FwS(sb, "status") != "busy") break;
                FwSay(L.T("사람이 콘솔을 쓰는 중 — 재부팅을 다시 시도 " + (i + 1) + "/3", "a person is using the console — retrying the reboot " + (i + 1) + "/3"));
                Thread.Sleep(5000);
            }
            if (FwS(sb, "status") != "ok")
                throw FwQuit(c, ExitOf(sb), FwS(sb, "status") ?? "hub_down", "update", L.T("재부팅 명령을 보내지 못함", "Could not send the reboot command") + " (" + (FwS(sb, "error") ?? FwS(sb, "blocked_reason") ?? "") + ")");
            c.RebootSent = true;
            var b1 = FwCore(c, "wait", c.P, "--since", FwS(sb, "rx_offset"), "--pattern", marker, "--timeout", "120", "--json");
            int boots = FwS(b1, "status") == "ok" ? 1 : 0;
            if (boots == 0) FwSay(L.T("부팅 표시(" + marker + ")가 120초 안에 안 보임 — 셸을 기다려 봄", "boot marker (" + marker + ") not seen within 120 s — waiting for the shell anyway"));

            var v = FwRun(c, r.VersionCmd, r.UpdateTimeoutS);
            if (v.Status != "ok")
                throw FwQuit(c, 100, v.Status == "busy" ? "timeout" : v.Status ?? "timeout", "update",
                             L.T("재부팅 뒤 셸이 돌아오지 않음(부팅 표시 " + boots + "번" + (v.Error != null ? ", " + v.Error : "") + ") — 전원을 건드리기 전에 콘솔을 확인",
                                 "The shell did not come back after the reboot (boot markers seen: " + boots + (v.Error != null ? ", " + v.Error : "") + ") — check the console before touching power"));
            c.VersionAfter = string.Join(" ", v.Out).Trim();

            // 정말 재부팅했는지: boot_id 가 바뀌어야(없으면 uptime 이 줄어야) 한다 — 재부팅 명령이 바로 돌아온 경우 같은 셸에서 버전이 읽힌다
            var (id1, up1) = ParseBootId(FwRunRetry(c, BootIdCmd, 30, true));
            bool? rebooted = id0 != null && id1 != null ? id0 != id1 : up0 >= 0 && up1 >= 0 ? up1 < up0 : (bool?)null;
            if (rebooted == false)
            {
                c.RebootSent = false;
                throw FwQuit(c, 100, "reboot_pending", "update", L.T("재부팅 명령 뒤에도 같은 부팅(" + (id1 ?? "uptime " + up1 + "초") + ")", "Still the same boot after the reboot command (" + (id1 ?? "uptime " + up1 + " s") + ")"));
            }

            var ls = FwRunQuiet(c, FwNandScript.LeftCmd(r.DestDir, c.NFiles.Select(f => f.Name)), 60);
            var (ln, lnames) = ls.Status == "ok" ? FwNandScript.ParseLeft(ls.Out) : (-1, new System.Collections.Generic.List<string>());
            FwStep(c, "update", true, sw.ElapsedMilliseconds, "boots=" + boots + " rebooted=" + (rebooted == null ? "?" : "yes") + (ln < 0 ? " leftovers=?" : ln > 0 ? " leftovers=" + ln : ""));
            c.Boots = boots;
            if (ln != 0) c.LeftAfter = ln < 0 ? "?" : ln + (lnames.Count > 0 ? ": " + string.Join(", ", lnames) : "");

            // LAN 통로 다시 켜기 — 굽기·재부팅은 끝났다. 여기서의 허브 오류는 실패로 끝내지 않고 결과에 적는다
            sw.Restart();
            c.LanPaused = false;
            FwSay(L.T("LAN 통로를 다시 켜고 올라오기를 기다림(최대 150초)", "turning the LAN path back on and waiting for it (up to 150 s)"));
            c.Quiet++;
            try
            {
                FwCore(c, "lan", c.P, "up", "--json");
                var wait = Stopwatch.StartNew();
                string state = "?", text = null;
                while (true)
                {
                    var e = FwCore(c, "lan", c.P, "status", "--json");
                    if (FwS(e, "status") == "ok") { var l = Prop(e, "lan"); state = FwS(l, "state") ?? "?"; text = FwLanText(l); }
                    if (state == "up" || wait.Elapsed.TotalSeconds >= 150) break;
                    Thread.Sleep(3000);
                }
                c.LanAfter = state == "up" ? "up" : text ?? state;
            }
            catch (FwQuietFail) { c.LanAfter = L.T("허브 통신 실패 — LAN 상태 모름", "hub communication failed — LAN state unknown"); }
            finally { c.Quiet--; }
            FwStep(c, "lan", c.LanAfter == "up", sw.ElapsedMilliseconds, c.LanAfter);
            return boots;
        }
    }
}
