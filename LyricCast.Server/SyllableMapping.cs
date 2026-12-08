using System.Collections.ObjectModel;

namespace LyricCast.Server
{
    /// <summary>宿主音节时间的输入（网络层不引用宿主的 BaseLyrics）。</summary>
    public readonly record struct SyllableInput(double StartMs, double? EndMs, string Text);

    /// <summary>
    /// 把宿主提供的音节时间规范化为客户端可直接使用的区间：
    /// - EndMs 缺失时回退到下一音节的 StartMs；
    /// - 最后一个音节回退到行结束时间；
    /// - 仍不可用时回退到自身 StartMs（零时长，客户端按“已唱完”处理）；
    /// - 保证 end &gt;= start，且不与下一音节重叠（异常/重叠时间）。
    /// </summary>
    public static class SyllableMapping
    {
        public static IReadOnlyList<SyllableDto>? Map(IReadOnlyList<SyllableInput>? source, double? lineEndMs)
        {
            if (source == null || source.Count == 0) return null;

            var result = new List<SyllableDto>(source.Count);

            for (var i = 0; i < source.Count; i++)
            {
                var current = source[i];
                var start = current.StartMs;

                var fallbackEnd = i + 1 < source.Count ? source[i + 1].StartMs : lineEndMs;
                var end = current.EndMs ?? fallbackEnd ?? start;

                // 与下一音节重叠时截断，避免同一个字被高亮两次
                if (i + 1 < source.Count)
                {
                    var nextStart = source[i + 1].StartMs;
                    if (nextStart > start && end > nextStart) end = nextStart;
                }

                if (end < start) end = start;

                result.Add(new SyllableDto(start, end, current.Text ?? ""));
            }

            return new ReadOnlyCollection<SyllableDto>(result);
        }
    }
}
