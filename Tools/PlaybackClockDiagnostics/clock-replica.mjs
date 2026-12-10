// Phase-1 diagnostic: faithful replay of the browser playback clock (from
// LyricCast.Server/wwwroot/index.html) against the recorded WebSocket position
// stream. Produces the "browser local prediction vs server calibration vs
// deviation" numbers and reproduces the lyric-line bounce.
//
// This does NOT modify production code: it re-implements the exact clock
// algorithm for analysis only.
//
// Usage:
//   node clock-replica.mjs position-log.csv lyrics-lines.json [variant]
//   variant = prod | nocal   (prod = current 35% + 800ms seek, nocal = local interpolation only)

import fs from 'node:fs';

const csvPath = process.argv[2] ?? 'position-log.csv';
const lyricsPath = process.argv[3] ?? 'lyrics-lines.json';
const variant = process.argv[4] ?? 'prod';

const csv = fs.readFileSync(csvPath, 'utf8');
const lyrics = JSON.parse(fs.readFileSync(lyricsPath, 'utf8'));

// parse CSV (header: recvMs,recvWall,seq,positionMs,atUnixMs,isPlaying,durationMs,dtSendMs,dtRecvMs,dPosMs,type,outerAt,outerSeq)
const lines = csv.trim().split('\n').slice(1).filter(Boolean);
const messages = lines.map(l => {
  const f = l.split(',');
  return {
    recvMs: Number(f[0]),
    wall: f[1],
    seq: Number(f[2]),
    positionMs: Number(f[3]),
    atUnixMs: Number(f[4]),
    isPlaying: f[5] === '1',
    durationMs: Number(f[6]),
    type: f[10]
  };
});

// browser clock state (exact replica)
let posBase = 0;
let posAt = 0;
let playing = false;
let hasSong = false;

const nowMs = () => playing ? posBase + (clockNow - posAt) : posBase;

// clockNow is the browser's Date.now(). We model the browser clock as being
// exactly synchronized with the server clock (skew=0) for the "prod" run, so
// latency=0 and target=positionMs. This isolates the algorithm behavior.
let clockNow = 0;

let seekScroll = false;

// line index of last line whose start <= t (replica of lastStarted())
function lastStarted(t) {
  let lo = 0, hi = lyrics.length - 1, idx = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (t >= lyrics[mid].s) { idx = mid; lo = mid + 1; }
    else hi = mid - 1;
  }
  return idx;
}

// applyPosition replica
function applyPosition(d, now) {
  const cur = nowMs();
  const skew = now - (typeof d.atUnixMs === 'number' ? d.atUnixMs : now);
  const latency = (skew >= 0 && skew < 1200) ? skew : 0;
  const target = d.positionMs + latency;
  const isPlaying = !!d.isPlaying;
  const wasPlaying = playing;
  const diff = target - cur;
  const seek = Math.abs(diff) > 800;

  const before = { cur, target, diff, seek };

  playing = isPlaying;

  if (variant === 'nocal') {
    // comparative: disable clock calibration from position messages.
    // Only update the playing flag and freeze on pause. Never re-anchor.
    if (!isPlaying) { posBase = target; posAt = now; }
    // playing: keep local interpolation untouched
  } else if (seek) {
    posBase = target; posAt = now; seekScroll = true;
  } else if (!isPlaying) {
    posBase = target; posAt = now;
  } else if (!wasPlaying) {
    posBase = target; posAt = now;
  } else {
    posBase = cur + diff * 0.35; posAt = now;
  }

  return before;
}

// seed from the first position message (the hello/initial anchor is already
// applied in the real page; here the first position message gives the anchor)
const first = messages[0];
posBase = first.positionMs;
posAt = first.atUnixMs;
playing = first.isPlaying;
clockNow = first.atUnixMs;
hasSong = true;

// timeline simulation: step through wall-clock time from first to last message
// in small increments, advancing clockNow and sampling the line index every
// STEP_MS (so we can detect backward line movement = visible bounce).
const STEP_MS = 20;
const firstAt = first.atUnixMs;
const lastAt = messages[messages.length - 1].atUnixMs;

const lineTrajectory = [];   // {t, line, pos}
let prevLine = lastStarted(nowMs());
let backwards = 0;
let maxBackwards = 0;
let lineChanges = 0;
let seekCount = 0;
let correctionSum = 0;
let correctionCount = 0;
const correctionLog = [];

let msgIdx = 0;

for (let t = firstAt; t <= lastAt; t += STEP_MS) {
  clockNow = t;

  // process all messages with atUnixMs <= t
  while (msgIdx < messages.length && messages[msgIdx].atUnixMs <= t) {
    const m = messages[msgIdx];
    clockNow = m.atUnixMs;  // message arrives at this browser time (skew=0)
    const r = applyPosition(m, clockNow);
    if (m.seq === first.seq) { msgIdx++; continue; }
    if (r.seek) seekCount++;
    correctionSum += Math.abs(r.diff);
    correctionCount++;
    correctionLog.push({
      seq: m.seq, wall: m.wall, pos: m.positionMs.toFixed(0),
      cur: r.cur.toFixed(0), target: r.target.toFixed(0), diff: r.diff.toFixed(0),
      seek: r.seek ? 1 : 0
    });
    msgIdx++;
    clockNow = t;
  }

  // sample lyric line at this frame
  const pos = nowMs();
  const line = lastStarted(pos);
  if (line !== prevLine) {
    lineChanges++;
    if (line < prevLine) {
      backwards++;
      maxBackwards = Math.max(maxBackwards, prevLine - line);
    }
    lineTrajectory.push({ t: t - firstAt, line, pos: Math.round(pos) });
    prevLine = line;
  }
}

// stats
const durationS = (lastAt - firstAt) / 1000;
const avgCorrection = correctionCount ? correctionSum / correctionCount : 0;
console.log(`\n=== clock replica [${variant}] ===`);
console.log(`messages: ${messages.length}  span: ${durationS.toFixed(1)}s`);
console.log(`seek-triggered re-anchors (>800ms diff): ${seekCount}`);
console.log(`avg |diff| at message arrival: ${avgCorrection.toFixed(1)}ms  (n=${correctionCount})`);
console.log(`line index changes: ${lineChanges}  backward movements: ${backwards}  max backward steps: ${maxBackwards}`);
console.log(`\nline trajectory (backward moves marked with '<'):`);
for (const e of lineTrajectory) {
  const mark = lineTrajectory.indexOf(e) > 0 && e.line < lineTrajectory[lineTrajectory.indexOf(e) - 1].line ? ' <<<' : '';
  if (mark) console.log(`  t+${(e.t/1000).toFixed(2)}s  line=${e.line}  pos=${e.pos}ms${mark}`);
}
console.log(`\ncorrection log (first 40):`);
for (const c of correctionLog.slice(0, 40)) {
  console.log(`  seq=${c.seq} ${c.wall} pos=${c.pos} cur=${c.cur} target=${c.target} diff=${c.diff}${c.seek ? ' SEEK' : ''}`);
}
if (correctionLog.length > 40) console.log(`  ... ${correctionLog.length - 40} more`);

// write trajectory CSV
const out = `clock-trajectory-${variant}.csv`;
const rows = lineTrajectory.map((e, i) => {
  const prev = i > 0 ? lineTrajectory[i - 1].line : e.line;
  return `${(e.t/1000).toFixed(2)},${e.line},${e.pos},${e.line < prev ? 1 : 0}`;
});
fs.writeFileSync(out, 'tSec,line,posMs,backward\n' + rows.join('\n') + '\n');
console.log(`\nwrote ${out}`);
