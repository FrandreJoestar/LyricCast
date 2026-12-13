// 歌词数据准备（纯函数，不碰 DOM）：
//   LyricLineDto[]  →  渲染层需要的行/音节/token 结构
//
// 服务端已经做好了时间戳归一化（见 LyricCast.Server/SyllableMapping.cs），
// 这里只做「空值兜底 + 换行切词 + 间奏区间识别」，**不重新解析 QRC/LRC**。

/** 相邻两行的空档超过这个长度就认为是一段间奏 */
export const INTERLUDE_MIN_MS = 3500;

/**
 * 把音节文本按空白切词。
 *
 * `gap` 表示该词后面是空格（' '）、强制换行点（'wbr'）还是不换行（''）。
 * 注意：空格必须是 span 之外的文本节点，否则 inline-block 之间无法断行——
 * 所以这里只返回「词 + 间隙类型」，DOM 的拼装留在渲染层。
 *
 * 单个词超过 16 个字符时切块，避免一整句（CJK 常见）撑破屏幕。
 */
export function tokenize(text) {
  const parts = text.match(/\s+|\S+/gu);
  if (!parts) return [];

  const out = [];

  for (let i = 0; i < parts.length; i++) {
    const part = parts[i];
    if (/^\s+$/.test(part)) continue;      // 空白作为前一个词的 gap 处理

    const next = parts[i + 1];
    const gap = next && /^\s+$/.test(next) ? ' ' : '';

    const chars = Array.from(part);
    const chunks = [];
    if (chars.length <= 16) {
      chunks.push(part);
    } else {
      for (let j = 0; j < chars.length; j += 16) chunks.push(chars.slice(j, j + 16).join(''));
    }

    for (let j = 0; j < chunks.length; j++) {
      const last = j === chunks.length - 1;
      out.push({ t: chunks[j], gap: last ? gap : 'wbr' });
    }
  }

  return out;
}

/**
 * 把服务端下发的歌词行数组整理成渲染层的输入。
 *
 * @param {Array} list `LyricsDto.lines`
 * @returns {{ lines: Array, hasTertiary: boolean }}
 *
 * 每行结构：
 *   { index, start, end, primary, secondary, tertiary,
 *     wordByWord, syllables: [{ start, end, tokens }], gap: { start, end } | null }
 *
 * `end` 允许为 null（服务端未给出）；`syllable.end` 可能是 NaN（沿用服务端原值），
 * 由渲染层在扫描时按「瞬时」处理。
 */
export function prepareLines(list) {
  const lines = [];
  let hasTertiary = false;

  const source = Array.isArray(list) ? list : [];

  for (let i = 0; i < source.length; i++) {
    const l = source[i] || {};

    const start = Number(l.startMs) || 0;
    const end = (l.endMs === null || l.endMs === undefined) ? null : Number(l.endMs);

    let syllables = [];
    if (l.hasWordByWord === true && Array.isArray(l.primarySyllables) && l.primarySyllables.length) {
      for (const s of l.primarySyllables) {
        const text = typeof s.text === 'string' ? s.text : '';
        if (!text) continue;                       // 跳过空片段，避免不可见 span

        const tokens = tokenize(text);
        if (!tokens.length) continue;

        syllables.push({
          start: Number(s.startMs) || 0,
          end: Number(s.endMs),
          text,
          tokens
        });
      }
    }

    // 长空档 → 一段间奏（渲染层会在这里放三颗呼吸点）
    const prev = lines[lines.length - 1];
    const prevEnd = prev ? (prev.end === null ? prev.start : prev.end) : 0;
    const gap = (start - prevEnd >= INTERLUDE_MIN_MS) ? { start: prevEnd, end: start } : null;

    if (l.tertiary) hasTertiary = true;

    lines.push({
      index: i,
      start,
      end,
      primary: typeof l.primary === 'string' ? l.primary : '',
      secondary: l.secondary || null,
      tertiary: l.tertiary || null,
      wordByWord: syllables.length > 0,
      syllables,
      gap
    });
  }

  return { lines, hasTertiary };
}
