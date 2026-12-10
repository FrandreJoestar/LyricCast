// Phase-1 diagnostic: record every WebSocket position message from LyricCast.
// Non-invasive: a standalone client (does not touch production code).
//
// Usage:
//   node ws-position-logger.mjs [url] [seconds] [out.csv] [token]
//   defaults: ws://127.0.0.1:41234/ws  60  position-log.csv  (token from LYRICCAST_TOKEN env)
//
// Output columns (CSV):
//   recvMs, recvWall, seq, positionMs, atUnixMs, isPlaying, durationMs,
//   dtSendMs, dtRecvMs, dPosMs, type, outerAt, outerSeq

import { performance } from 'node:perf_hooks';
import fs from 'node:fs';

const url = process.argv[2] ?? 'ws://127.0.0.1:41234/ws';
const seconds = Number(process.argv[3] ?? 60);
const outPath = process.argv[4] ?? 'position-log.csv';
const token = process.argv[5] ?? process.env.LYRICCAST_TOKEN ?? '';

const t0 = performance.now();
const rows = [];
const typeCounts = new Map();
let firstPosition = null;
let prevPosition = null;
let backwardCount = 0;
let maxBackward = 0;
let maxForward = 0;
let prevType = null;
let prevSeq = null;
let seqJumps = 0;

function wall() {
  const d = new Date();
  const p = n => String(n).padStart(2, '0');
  return `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}.${String(d.getMilliseconds()).padStart(3, '0')}`;
}

function record(type, outerAt, outerSeq, data) {
  typeCounts.set(type, (typeCounts.get(type) ?? 0) + 1);

  if (outerSeq != null && prevSeq != null && outerSeq !== prevSeq + 1) seqJumps++;
  prevSeq = outerSeq;

  if (type !== 'position') {
    prevType = type;
    return;
  }

  const recvMs = Math.round((performance.now() - t0) * 1000) / 1000;
  const positionMs = Number(data.positionMs);
  const atUnixMs = Number(data.atUnixMs);
  const isPlaying = data.isPlaying === true;
  const durationMs = Number(data.durationMs ?? 0);

  let dtSendMs = '';
  let dtRecvMs = '';
  let dPosMs = '';

  if (prevPosition) {
    dtSendMs = (atUnixMs - prevPosition.atUnixMs).toFixed(1);
    dtRecvMs = (recvMs - prevPosition.recvMs).toFixed(1);
    dPosMs = (positionMs - prevPosition.positionMs).toFixed(1);

    if (positionMs < prevPosition.positionMs - 5) {
      backwardCount++;
      maxBackward = Math.max(maxBackward, prevPosition.positionMs - positionMs);
    }
    maxForward = Math.max(maxForward, positionMs - prevPosition.positionMs);
  } else {
    firstPosition = { atUnixMs, recvMs, positionMs };
  }

  rows.push([
    recvMs.toFixed(1), wall(), outerSeq ?? '', positionMs.toFixed(1),
    atUnixMs, isPlaying ? 1 : 0, durationMs.toFixed(1),
    dtSendMs, dtRecvMs, dPosMs, type, outerAt ?? '', outerSeq ?? ''
  ].join(','));

  prevPosition = { atUnixMs, recvMs, positionMs };
  prevType = type;
}

const header = 'recvMs,recvWall,seq,positionMs,atUnixMs,isPlaying,durationMs,dtSendMs,dtRecvMs,dPosMs,type,outerAt,outerSeq';

const options = token ? { headers: { Authorization: 'Bearer ' + token } } : undefined;
const ws = new WebSocket(url, options);
ws.addEventListener('open', () => {
  console.log(`[diag] connected ${url}  (collecting ${seconds}s)  auth=${token ? 'bearer' : 'cookie'}`);
});

ws.addEventListener('message', ev => {
  let msg;
  try { msg = JSON.parse(ev.data); } catch { return; }
  const data = msg.data ?? {};
  record(msg.type, msg.at, msg.seq, data);
});

ws.addEventListener('error', e => {
  console.error('[diag] ws error', e.message ?? e);
});

let finished = false;

setTimeout(() => {
  try { ws.close(1000, 'diag done'); } catch {}
  // If close never fires (unlikely), force-finish shortly after.
  setTimeout(() => { if (!finished) { const e = (performance.now() - t0) / 1000; finish(e, 'timeout'); } }, 2000);
}, seconds * 1000);

ws.addEventListener('close', e => {
  if (finished) return;
  const elapsed = (performance.now() - t0) / 1000;
  finish(elapsed, e.code);
});

function finish(elapsed, code) {
  if (finished) return;
  finished = true;
  const posRows = rows.length;
  console.log(`\n[diag] closed code=${code} elapsed=${elapsed.toFixed(1)}s`);
  console.log(`[diag] message type counts: ${JSON.stringify(Object.fromEntries(typeCounts))}`);
  console.log(`[diag] position messages: ${posRows}`);
  if (prevPosition && firstPosition) {
    const span = prevPosition.atUnixMs - firstPosition.atUnixMs;
    const avg = span / Math.max(1, posRows - 1);
    console.log(`[diag] position send span=${span.toFixed(0)}ms  avgSendInterval=${avg.toFixed(1)}ms`);
  }
  console.log(`[diag] backward position steps (dPos < -5ms): ${backwardCount}  maxBackward=${maxBackward.toFixed(1)}ms  maxForward=${maxForward.toFixed(1)}ms`);
  console.log(`[diag] seq gaps (skipped/out-of-order): ${seqJumps}`);

  // interval statistics from rows
  const intervals = [];
  for (const r of rows) {
    const f = r.split(',');
    if (f[7]) intervals.push(Number(f[7]));
  }
  if (intervals.length) {
    const sorted = [...intervals].sort((a, b) => a - b);
    const sum = intervals.reduce((a, b) => a + b, 0);
    const mean = sum / intervals.length;
    const p50 = sorted[Math.floor(sorted.length * 0.5)];
    const p95 = sorted[Math.floor(sorted.length * 0.95)];
    const p99 = sorted[Math.floor(sorted.length * 0.99)];
    console.log(`[diag] sendInterval ms: min=${sorted[0].toFixed(1)} mean=${mean.toFixed(1)} p50=${p50.toFixed(1)} p95=${p95.toFixed(1)} p99=${p99.toFixed(1)} max=${sorted[sorted.length - 1].toFixed(1)}`);
  }

  // write CSV
  fs.writeFileSync(outPath, header + '\n' + rows.join('\n') + '\n', 'utf8');
  console.log(`[diag] wrote ${outPath}`);
  process.exit(0);
}
