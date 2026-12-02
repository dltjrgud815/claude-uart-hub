// run·wait·log 출력 줄이기(토큰 — Claude 가 읽는 응답을 작게). 코어 응답은 그대로 두고 CLI 가 내보내기 직전에만 줄인다
// (fw 같은 CLI 안의 코어 호출은 코어를 직접 불러 전체를 받는다).
//   기본: run 끝 200줄 · wait(성공) 끝 20줄 · log 는 --tail 그대로. 셋 다 JSON 으로 내보낸 길이 합 2만 자 안으로(비ASCII 는 \uXXXX 6자로 셈 —
//   넘으면 앞을 더 뺌, 마지막 줄 하나가 넘으면 그 줄의 끝만). --full 은 CLI 만 쓰고 코어로 보내지 않는다.
//   --tail N = 끝 N줄(run·wait), --full = 줄이지 않음. 뺀 게 있으면 out_lines(전체 줄 수)·omitted(앞에서 뺀 줄 수)를 붙이고 kernel 인덱스를 새 out 에 맞춘다.
//   wait 는 걸린 시간 elapsed_s 도 붙인다.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace UartHub
{
    public static partial class Cli
    {
        public const int RunKeepLines = 200, WaitKeepLines = 20, OutCharBudget = 20000;
        static readonly string[] OutFlags = { "--full" };

        /// <summary>argv 에서 옵션 플래그 f 를 뺀다("--" 뒤의 인자는 그대로 — 명령 문자열일 수 있다).</summary>
        static List<string> WithoutFlag(List<string> argv, string f)
        {
            var r = new List<string>(argv.Count);
            bool rest = false;
            foreach (var x in argv)
            {
                if (!rest && x == "--") rest = true;
                if (!rest && x == f) continue;
                r.Add(x);
            }
            return r;
        }

        /// <summary>Json.Str 로 내보낼 때의 글자 수(비ASCII·제어문자는 \uXXXX 6자, " \ \n 등은 2자) — 예산은 Claude 가 실제로 읽는 길이로 센다.</summary>
        public static int JsonLen(string s)
        {
            int n = 0;
            foreach (char c in s) n += c == '"' || c == '\\' || c == '\n' || c == '\r' || c == '\t' ? 2 : c < 0x20 || c > 0x7e ? 6 : 1;
            return n;
        }

        /// <summary>
        /// 응답 JSON 의 out 을 줄인 새 JSON(바뀐 것이 없고 extra 도 없으면 null). keep = 끝에서 남길 줄 수(1 이상), budget = 남긴 줄 글자 합 상한.
        /// out·kernel 밖의 필드는 코어 응답 원문(GetRawText) 그대로, extra 는 끝에 붙인다(같은 이름의 원래 필드는 뺀다).
        /// </summary>
        public static string ShapeOut(JsonElement resp, int keep, int budget, IList<(string Key, string Raw)> extra, out int omitted, out int total)
        {
            omitted = 0; total = 0;
            if (resp.ValueKind != JsonValueKind.Object) return null;
            List<string> lines = null;
            bool cut = false;
            if (resp.TryGetProperty("out", out var outEl) && outEl.ValueKind == JsonValueKind.Array)
            {
                lines = outEl.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()).ToList();
                int n = lines.Count, s = Math.Max(0, n - Math.Max(1, keep));
                long sum = 0;
                int i = n - 1;
                for (; i >= s; i--) { sum += JsonLen(lines[i]) + 3; if (sum > budget) break; }   // 줄마다 따옴표 2·쉼표 1
                if (i >= s) s = i + 1;                               // i 번째 줄에서 예산을 넘음 → 그 뒤부터
                if (n > 0 && s >= n)                                 // 마지막 줄 하나가 예산보다 큼 → 그 줄의 끝만
                {
                    s = n - 1;
                    lines[s] = TailWithin(lines[s], budget);
                    cut = true;
                }
                omitted = s; total = n;
            }
            if (omitted == 0 && !cut && (extra == null || extra.Count == 0)) return null;
            var skipKeys = new HashSet<string>((extra ?? Array.Empty<(string, string)>()).Select(x => x.Key), StringComparer.Ordinal);
            var sb = new StringBuilder("{");
            bool first = true;
            void Add(string k, string raw) { if (!first) sb.Append(','); first = false; sb.Append(Json.Str(k)).Append(':').Append(raw); }
            int om = omitted;
            foreach (var p in resp.EnumerateObject())
            {
                if (skipKeys.Contains(p.Name) || ((p.Name == "out_lines" || p.Name == "omitted" || p.Name == "line_cut") && lines != null)) continue;
                if (p.Name == "out" && lines != null) Add("out", "[" + string.Join(",", lines.Skip(om).Select(Json.Str)) + "]");
                else if (p.Name == "kernel" && lines != null && p.Value.ValueKind == JsonValueKind.Array)
                    Add("kernel", "[" + string.Join(",", p.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out long k) && k >= om)
                                                                .Select(e => (e.GetInt64() - om).ToString(CultureInfo.InvariantCulture))) + "]");
                else Add(p.Name, p.Value.GetRawText());
            }
            if (omitted > 0) { Add("out_lines", total.ToString(CultureInfo.InvariantCulture)); Add("omitted", omitted.ToString(CultureInfo.InvariantCulture)); }
            if (cut) Add("line_cut", "true");
            if (extra != null) foreach (var (k, raw) in extra) Add(k, raw);
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>s 의 끝에서 JsonLen 합이 budget 안인 부분(서로게이트 쌍을 가르지 않는다).</summary>
        static string TailWithin(string s, int budget)
        {
            int n = 0, i = s.Length;
            while (i > 0)
            {
                int k = char.IsLowSurrogate(s[i - 1]) && i >= 2 && char.IsHighSurrogate(s[i - 2]) ? 2 : 1;
                int c = JsonLen(s.Substring(i - k, k));
                if (n + c > budget) break;
                n += c; i -= k;
            }
            return s.Substring(i);
        }

        /// <summary>run·wait·log 에서 남길 줄 수: --full 이면 줄이지 않음(-1), --tail N(run·wait), 기본(run 200 · wait 20 · log 는 코어가 --tail 로 이미 자름).</summary>
        static int KeepLines(string cmd, ControlServer.ParsedArgs pa)
        {
            if (pa == null || pa.Flags.Contains("--full")) return -1;
            if (Eq(cmd, "log")) return int.MaxValue;
            if (pa.Values.TryGetValue("--tail", out var tv) && int.TryParse(tv, NumberStyles.None, CultureInfo.InvariantCulture, out int t) && t >= 1) return t;
            return Eq(cmd, "wait") ? WaitKeepLines : RunKeepLines;
        }
    }
}
