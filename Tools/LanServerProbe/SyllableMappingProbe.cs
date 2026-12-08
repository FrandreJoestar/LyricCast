using LyricCast.Server;

namespace LanServerProbe
{
    /// <summary>Step 6/7：SyllableMapping 的最小回归测试（纯函数，无宿主依赖）。</summary>
    internal static class SyllableMappingProbe
    {
        public static void Run(Action<string> log)
        {
            log("");
            log("--- Step6 SyllableMapping 回归");

            Check(log, "中间音节缺 EndMs → 下一音节开始",
                SyllableMapping.Map([
                    new SyllableInput(0, null, "a"),
                    new SyllableInput(100, null, "b")
                ], 250),
                [(0, 100, "a"), (100, 250, "b")]);

            Check(log, "最后音节缺 EndMs → 行结束",
                SyllableMapping.Map([new SyllableInput(0, null, "a")], 900),
                [(0, 900, "a")]);

            Check(log, "最后音节缺 EndMs 且无行结束 → 零时长",
                SyllableMapping.Map([new SyllableInput(300, null, "a")], null),
                [(300, 300, "a")]);

            Check(log, "时间重叠 → 截断到下一音节开始",
                SyllableMapping.Map([
                    new SyllableInput(0, 220, "a"),
                    new SyllableInput(100, 300, "b")
                ], 400),
                [(0, 100, "a"), (100, 300, "b")]);

            Check(log, "EndMs 小于 StartMs → 收敛为零时长",
                SyllableMapping.Map([new SyllableInput(500, 400, "a")], 900),
                [(500, 500, "a")]);

            Check(log, "行结束小于起始时间 → 收敛为零时长",
                SyllableMapping.Map([new SyllableInput(500, null, "a")], 100),
                [(500, 500, "a")]);

            Check(log, "空文本保留、不影响时间",
                SyllableMapping.Map([
                    new SyllableInput(0, null, ""),
                    new SyllableInput(120, 200, "x")
                ], 300),
                [(0, 120, ""), (120, 200, "x")]);

            var empty = SyllableMapping.Map([], 100);
            log(empty == null ? "[PASS] 空音节列表 → null" : "[FAIL] 空音节列表应返回 null");

            var nullSource = SyllableMapping.Map(null, 100);
            log(nullSource == null ? "[PASS] null 输入 → null" : "[FAIL] null 输入应返回 null");
        }

        private static void Check(Action<string> log, string label,
            IReadOnlyList<SyllableDto>? actual, (double Start, double End, string Text)[] expected)
        {
            var ok = actual != null && actual.Count == expected.Length;

            if (ok)
            {
                for (var i = 0; i < expected.Length; i++)
                {
                    var e = expected[i];
                    var a = actual![i];
                    if (Math.Abs(a.StartMs - e.Start) > 0.001 ||
                        Math.Abs(a.EndMs - e.End) > 0.001 ||
                        !string.Equals(a.Text, e.Text, StringComparison.Ordinal))
                    {
                        ok = false;
                        break;
                    }
                }
            }

            if (ok)
            {
                log($"[PASS] {label}");
            }
            else
            {
                var text = actual == null
                    ? "<null>"
                    : string.Join(", ", actual.Select(s => $"({s.StartMs},{s.EndMs},\"{s.Text}\")"));
                log($"[FAIL] {label} → {text}");
            }
        }
    }
}
