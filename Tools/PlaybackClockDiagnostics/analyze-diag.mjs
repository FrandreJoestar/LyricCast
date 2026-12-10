// Summarize a LyricCast ?diag=1 CSV dump (e.g. produced on a real phone).
//
// Usage:
//   node analyze-diag.mjs lyriccast-diag-XXXX.csv
//
// Prints: RTT / one-way delay, clock offset, compensation effectiveness,
// measured lyric lag distribution, and any backward-pull events.

import fs from 'node:fs';

const path = process.argv[2];
if (!path) {
  console.error('usage: node analyze-diag.mjs <diag.csv>');
  process.exit(1);
}

const lines = fs.readFileSync(path, 'utf8').split('\n');

let header = null;
const rows = [];
const probes = [];
const pulls = [];

for (const line of lines) {
  const t = line.trim();
  if (!t) continue;

  const f = t.split(',');

  if (t.startsWith('#probe')) {
    if (f[1] === 'tSec') continue;                       // section header
    probes.push({ t: +f[1], wall: f[2], rtt: +f[3], owd: +f[4], pos: +f[5], playing: +f[6] });
    continue;
  }
  if (t.startsWith('#pull')) {
    if (f[1] === 'tSec') continue;                       // section header
    pulls.push({ t: +f[1], wall: f[2], seq: f[3], diff: +f[4], step: +f[5], line: f[6] });
    continue;
  }
  if (t.startsWith('#')) continue;

  if (t.startsWith('kind,')) { header = f; continue; }
  if (!header) continue;

  if (f[0] === 'position' || f[0] === 'anchor' || f[0] === 'anchor-full') {
    rows.push({
      kind: f[0], t: +f[1], wall: f[2], seq: f[3], serverPos: +f[4], atUnix: +f[5],
      playing: +f[6], local: +f[7], target: +f[8], diff: +f[9], step: +f[10],
      skew: f[11] === '' ? null : +f[11], latency: f[12] === '' ? null : +f[12],
      synced: f[13] === '' ? null : +f[13], line: f[14], remain: f[17],
      rtt: f[18] === '' ? null : +f[18], owd: f[19] === '' ? null : +f[19]
    });
  }
}

const pct = (a, p) => {
  if (!a.length) return NaN;
  const s = [...a].sort((x, y) => x - y);
  return s[Math.min(s.length - 1, Math.floor(s.length * p))];
};

const playing = rows.filter(r => r.kind === 'position' && r.playing === 1);
const abs = playing.map(r => Math.abs(r.diff));
const signed = playing.map(r => r.diff);
const skews = playing.map(r => r.skew).filter(v => v !== null);

const rtts = probes.map(p => p.rtt);
const owd = rtts.length ? Math.min(...rtts) / 2 : (playing[0]?.owd ?? NaN);
// 与页面生产代码一致：偏移 = skew 的低分位（≈ 最小到达延迟）− 单向时延
const medianSkew = skews.length ? pct(skews, 0.5) : NaN;
const lowSkew = skews.length ? pct(skews, 0.1) : NaN;
const offset = Number.isNaN(lowSkew) ? NaN : lowSkew - owd;
const syncedRatio = playing.length
  ? playing.filter(r => r.synced === 1).length / playing.length
  : NaN;

// robust lag stats: drop the 1% tails (seek / track restart)
const sortedAbs = [...abs].sort((a, b) => a - b);
const trimmed = sortedAbs.slice(0, Math.max(1, Math.floor(sortedAbs.length * 0.99)));

console.log(`file: ${path}`);
console.log(`samples: ${rows.length} rows | position(playing)=${playing.length} | probes=${probes.length} | pulls=${pulls.length}`);
console.log('');
console.log(`RTT   ms : min=${rtts.length ? Math.min(...rtts).toFixed(1) : '-'}  ` +
  `p50=${rtts.length ? pct(rtts, 0.5).toFixed(1) : '-'}  ` +
  `max=${rtts.length ? Math.max(...rtts).toFixed(1) : '-'}`);
console.log(`OWD   ms : ${Number.isNaN(owd) ? '-' : owd.toFixed(1)}   (= minRTT/2, 稳态歌词滞后上限)`);
console.log(`clock skew ms (local wall - server send): p50=${Number.isNaN(medianSkew) ? '-' : medianSkew}`);
console.log(`clock offset ms (p10 skew - OWD)        : ${Number.isNaN(offset) ? '-' : offset.toFixed(1)}`);
console.log(`production compensation active ratio   : ${Number.isNaN(syncedRatio) ? '-' : (syncedRatio * 100).toFixed(1) + '%'}`);
console.log('');
// 稳态：剔除“学习期”（补偿尚未生效的样本）
const steady = playing.filter(r => r.synced === 1);
const steadyAbs = steady.map(r => Math.abs(r.diff));
const hasSteady = steady.length >= 10;

function dist(label, arr) {
  if (!arr.length) { console.log(`  ${label}: (no samples)`); return; }
  console.log(`  ${label}: p50=${pct(arr, 0.5).toFixed(2)}ms  p90=${pct(arr, 0.9).toFixed(1)}ms  ` +
    `p95=${pct(arr, 0.95).toFixed(1)}ms  p99=${pct(arr, 0.99).toFixed(1)}ms  max=${Math.max(...arr).toFixed(1)}ms`);
}

console.log(`measured residual diff (server - local), playing only:`);
console.log(`  signed p50=${pct(signed, 0.5).toFixed(2)}ms  p95=${pct(signed, 0.95).toFixed(2)}ms`);
console.log(`  |diff| 全过程 (n=${abs.length})`);
dist('|diff| 全过程', abs);
if (hasSteady) {
  console.log(`  |diff| 稳态 (n=${steadyAbs.length}，剔除补偿未生效的 ${abs.length - steadyAbs.length} 条学习期样本)`);
  dist('|diff| 稳态  ', steadyAbs);
}
console.log('');
console.log(`backward pulls (calibration moved clock back): ${pulls.length}`);
for (const p of pulls.slice(0, 10)) {
  console.log(`  t=${p.t}s  diff=${p.diff.toFixed(0)}ms  step=${p.step.toFixed(0)}ms  line=${p.line}`);
}

const judge = hasSteady ? steadyAbs : abs;
const judgeLabel = hasSteady ? '稳态' : '全过程';
const judgeMax = judge.length ? Math.max(...judge) : 0;
const judgeP95 = judge.length ? pct(judge, 0.95) : 0;

console.log('');
if (judgeP95 < 15) {
  console.log(`verdict (${judgeLabel}): 优秀 —— p95 ${judgeP95.toFixed(1)}ms，肉眼不可见`);
} else if (judgeP95 < 40) {
  console.log(`verdict (${judgeLabel}): 良好 —— p95 ${judgeP95.toFixed(1)}ms，基本不可感知`);
} else if (judgeP95 < 100) {
  console.log(`verdict (${judgeLabel}): 轻微 —— p95 ${judgeP95.toFixed(1)}ms，接近可感知`);
} else {
  console.log(`verdict (${judgeLabel}): 明显 —— p95 ${judgeP95.toFixed(1)}ms（max ${judgeMax.toFixed(0)}ms），建议排查`);
}
if (judgeMax > 500) {
  console.log(`注：max ${judgeMax.toFixed(0)}ms 通常来自切歌/音轨重启/拖动，属于真实跳转，不是时钟回弹。`);
}

// 补偿生效时 signed diff 就是“显示滞后”；未生效时需要把到达延迟加回去
if (!Number.isNaN(syncedRatio) && syncedRatio < 0.5 && !Number.isNaN(offset)) {
  const implied = playing.map(r => r.diff + (r.skew - offset));
  const ai = implied.map(Math.abs);
  console.log('');
  console.log(`补偿基本未生效 —— 用 L = diff + (skew − 时钟偏移) 还原真实显示滞后：`);
  console.log(`  L p05=${pct(implied, 0.05).toFixed(0)}ms  p50=${pct(implied, 0.5).toFixed(0)}ms  ` +
    `p95=${pct(implied, 0.95).toFixed(0)}ms  max=${Math.max(...implied).toFixed(0)}ms`);
  console.log(`  （正值 = 歌词偏晚；这部分就是逐条到达延迟补偿可以消掉的部分）`);
}
