// 출력 줄이기(토큰, Cli.Out.cs) 시나리오: run·wait·log 응답의 out 을 끝 N줄·글자 예산으로 줄이기(out_lines·omitted·kernel 인덱스 맞춤·line_cut·extra 필드).
// 허브를 거친 run·wait·log(코어 → CLI)는 실보드에서 확인한다(시뮬 보드의 긴 출력은 여기서 만들지 않음).
using System;
using System.Linq;
using System.Text.Json;

namespace UartHub.Testing
{
    internal static class OutScenarios
    {
        static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

        [Scenario("out-shape", "출력 줄이기: 끝 N줄 · 글자 예산 · out_lines·omitted · kernel 인덱스 맞춤 · 긴 마지막 줄은 끝만(line_cut) · 다른 필드 원문 그대로 · extra(elapsed_s) · 줄일 것 없으면 null",
                  Order = 9, TimeoutS = 30)]
        public static void OutShapeScenario(ScenarioContext ctx)
        {
            var lines = Enumerable.Range(0, 300).Select(i => "line " + i).ToArray();
            string src = "{\"status\":\"ok\",\"exit\":0,\"rc\":0,\"out\":[" + string.Join(",", lines.Select(Json.Str)) + "],\"kernel\":[3,250,299],\"raw_offset\":\"1:2\",\"note\":\"\\uc608\"}";
            var root = J(src);

            string s1 = Cli.ShapeOut(root, 200, Cli.OutCharBudget, null, out int om1, out int tot1);
            var r1 = J(s1);
            var out1 = r1.GetProperty("out").EnumerateArray().Select(e => e.GetString()).ToList();
            ctx.Check(om1 == 100 && tot1 == 300 && out1.Count == 200 && out1[0] == "line 100" && out1[199] == "line 299"
                      && r1.GetProperty("out_lines").GetInt64() == 300 && r1.GetProperty("omitted").GetInt64() == 100, "끝 200줄 + out_lines 300 · omitted 100");
            ctx.Check(string.Join(",", r1.GetProperty("kernel").EnumerateArray().Select(e => e.GetInt64())) == "150,199", "kernel 인덱스를 새 out 에 맞춤(3 은 빠짐, 250→150, 299→199)");
            ctx.Check(r1.GetProperty("raw_offset").GetString() == "1:2" && s1.Contains("\"note\":\"\\uc608\"") && r1.GetProperty("rc").GetInt64() == 0, "다른 필드는 원문 그대로");

            ctx.Check(Cli.ShapeOut(root, 500, Cli.OutCharBudget, null, out _, out _) == null, "줄일 것이 없고 extra 도 없으면 null(응답 그대로)");

            string s2 = Cli.ShapeOut(root, 300, 50, null, out int om2, out _);
            var out2 = J(s2).GetProperty("out").EnumerateArray().Select(e => e.GetString()).ToList();
            ctx.Check(out2.Sum(x => x.Length + 1) <= 50 && out2.Last() == "line 299" && om2 == 300 - out2.Count, "글자 예산을 넘으면 앞을 더 뺌(" + out2.Count + "줄)");

            string big = "{\"status\":\"ok\",\"exit\":0,\"out\":[\"a\"," + Json.Str(new string('x', 100) + "END") + "]}";
            var r3 = J(Cli.ShapeOut(J(big), 200, 20, null, out int om3, out _));
            var out3 = r3.GetProperty("out").EnumerateArray().Select(e => e.GetString()).ToList();
            ctx.Check(out3.Count == 1 && out3[0].Length == 20 && out3[0].EndsWith("END") && om3 == 1 && r3.GetProperty("line_cut").GetBoolean(), "마지막 줄 하나가 예산보다 크면 그 줄의 끝만(line_cut)");

            string s4 = Cli.ShapeOut(J("{\"status\":\"timeout\",\"exit\":100,\"last_lines\":[\"x\"],\"elapsed_s\":1}"), 20, Cli.OutCharBudget, new[] { ("elapsed_s", "12.3") }, out int om4, out _);
            var r4 = J(s4);
            ctx.Check(om4 == 0 && r4.GetProperty("elapsed_s").GetDouble() == 12.3 && s4.IndexOf("elapsed_s", StringComparison.Ordinal) == s4.LastIndexOf("elapsed_s", StringComparison.Ordinal)
                      && r4.GetProperty("last_lines")[0].GetString() == "x" && !r4.TryGetProperty("omitted", out _), "out 없는 응답(wait 시간 초과)에도 extra 를 붙이고, 같은 이름 원래 필드는 뺌");

            // 예산은 JSON 으로 내보낸 길이: 한글 한 글자 = \uXXXX 6자, 서로게이트 쌍은 가르지 않는다
            ctx.Check(Cli.JsonLen("ab") == 2 && Cli.JsonLen("가") == 6 && Cli.JsonLen("\"\\\n") == 6, "JsonLen: ASCII 1 · 비ASCII 6 · \" \\ \\n 2");
            string ko = "{\"status\":\"ok\",\"exit\":0,\"out\":[" + Json.Str(new string('가', 10)) + "]}";
            var r6 = J(Cli.ShapeOut(J(ko), 200, 30, null, out _, out _));
            ctx.Check(r6.GetProperty("out")[0].GetString() == new string('가', 5) && r6.GetProperty("line_cut").GetBoolean(), "한글 줄은 6자씩 세어 끝 5글자(30자)만");
            string emoji = "{\"status\":\"ok\",\"exit\":0,\"out\":[" + Json.Str("x\U0001F600\U0001F600") + "]}";
            string s7 = Cli.ShapeOut(J(emoji), 200, 18, null, out _, out _);
            var o7 = J(s7).GetProperty("out")[0].GetString();
            ctx.Check(o7.Length % 2 == 0 && !char.IsLowSurrogate(o7[0]), "서로게이트 쌍을 가르지 않음(" + o7.Length + "자)");

            var r5 = J(Cli.ShapeOut(J(s1), 20, Cli.OutCharBudget, null, out int om5, out _));
            ctx.Check(om5 == 180 && r5.GetProperty("out").GetArrayLength() == 20 && r5.EnumerateObject().Count(p => p.Name == "omitted") == 1, "이미 줄인 응답을 다시 줄여도 out_lines·omitted 가 한 번만");
        }
    }
}
