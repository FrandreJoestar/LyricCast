// 只读诊断（?diag=1）。
//
// 不改变播放/渲染行为；未带 ?diag=1 时返回 null（零开销、不产生日志）。
// 不记录任何设备凭证、配对码或 AccessToken。
//
// 出口：summary() / toCsv() / ui() / clock() / setTrim() / beforePos / afterPos / onAnchor，
// 同时挂在 window.__lcDiag 上，供 Tools/PlaybackClockDiagnostics 下的脚本采集。

export function createDiagnostics({ clock, renderer, gesture }) {
  try {
    return buildDiag(clock, renderer, gesture);
  } catch (e) {
    console.warn('[lyriccast] 诊断已禁用:', (e && e.message) || e);
    return null;
  }
}

function buildDiag(clock, renderer, gesture) {
  if (new URLSearchParams(location.search).get('diag') !== '1') return null;

  const T0 = performance.now();
  const posRows = [];      // position 消息采样
  const anchorRows = [];   // playback/state/hello 硬重锚采样
  const probeRows = [];    // RTT 探测（复用生产代码的 probeHistory）
  const pulls = [];        // 校准把时钟向后拉回 > 60ms 的事件

  let syncedHits = 0, syncedMisses = 0;
  const skewWindow = [];   // 最近若干条 position 的“本地墙钟 - 服务端发送时刻”

  const secs = () => ((performance.now() - T0) / 1000).toFixed(2);
  const pad = n => String(n).padStart(2, '0');
  const stamp = () => {
    const d = new Date();
    return pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds()) +
      '.' + String(d.getMilliseconds()).padStart(3, '0');
  };
  const num = v => (v === null || v === undefined ? '' : Number(v).toFixed(1));

  // 复用生产代码的探测结果，避免重复请求 /api/state
  function syncProbeRows() {
    if (clock.probeHistory.length === probeRows.length) return;
    probeRows.length = 0;
    for (const p of clock.probeHistory) {
      probeRows.push({
        t: p.t.toFixed(2), wall: stamp(), rtt: p.rtt,
        owd: clock.probeRttMs === null ? null : clock.probeRttMs / 2,
        serverPos: null, isPlaying: null
      });
    }
  }

  function lineInfo() {
    const i = renderer.currentLine;
    const meta = i >= 0 ? renderer.lineMeta(i) : null;
    if (!meta) return { i: -1, start: '', end: '', remain: '' };
    const end = (meta.end === null || meta.end === undefined) ? '' : meta.end;
    return { i: i, start: meta.start, end: end, remain: end === '' ? '' : (end - clock.nowMs()).toFixed(1) };
  }

  function beforePos() {
    return { cur: clock.nowMs(), playing: clock.isPlaying, perf: performance.now() };
  }

  function afterPos(msg, d, pre) {
    if (!pre) return;

    const wall = Date.now();
    const atUnix = Number(d.atUnixMs) || 0;
    const serverPos = Number(d.positionMs) || 0;
    const skew = wall - (atUnix || wall);
    // 生产代码实际采用的到达延迟补偿（learning 完成前为旧的兜底逻辑）
    const compensated = clock.serverClockOffset !== null ? 1 : 0;
    if (compensated) syncedHits++; else syncedMisses++;

    const latency = clock.latencyMs;
    const target = serverPos + latency;
    const diff = target - pre.cur;
    const step = clock.nowMs() - pre.cur;
    const li = lineInfo();

    // skew = 本地墙钟 - 服务端发送时刻 ≈ 时钟偏移 + 单向时延
    skewWindow.push(skew);
    if (skewWindow.length > 30) skewWindow.shift();

    posRows.push({
      kind: 'position', t: secs(), wall: stamp(),
      seq: msg.seq === undefined ? '' : msg.seq,
      serverPos: serverPos, atUnix: atUnix, isPlaying: d.isPlaying ? 1 : 0,
      localBefore: pre.cur, target: target, diff: diff, step: step,
      skew: skew, latency: latency, synced: compensated,
      lineIdx: li.i, lineStart: li.start, lineEnd: li.end, remain: li.remain,
      rtt: clock.probeRttMs, owd: clock.probeRttMs === null ? null : clock.probeRttMs / 2
    });
    if (posRows.length > 20000) posRows.shift();

    // 校准把本地时钟向后拉回（潜在可见回退）
    if (step < -60) {
      pulls.push({ t: secs(), wall: stamp(), seq: msg.seq === undefined ? '' : msg.seq,
        diff: diff, step: step, lineIdx: li.i });
    }
  }

  function onAnchor(msg, d, full, pre) {
    if (typeof d.positionMs !== 'number') return;
    const before = pre ? pre.cur : clock.nowMs();
    const serverPos = Number(d.positionMs);
    const li = lineInfo();
    anchorRows.push({
      kind: full ? 'anchor-full' : 'anchor', t: secs(), wall: stamp(),
      seq: msg.seq === undefined ? '' : msg.seq,
      serverPos: serverPos, atUnix: Number(d.positionAtUnixMs) || 0,
      isPlaying: d.isPlaying ? 1 : 0,
      localBefore: before, target: serverPos, diff: serverPos - before,
      step: clock.nowMs() - before,
      skew: '', latency: '', synced: '',
      lineIdx: li.i, lineStart: li.start, lineEnd: li.end, remain: li.remain,
      rtt: clock.probeRttMs, owd: clock.probeRttMs === null ? null : clock.probeRttMs / 2
    });
    if (anchorRows.length > 2000) anchorRows.shift();
  }

  function percentile(values, p) {
    if (!values.length) return 0;
    const s = values.slice().sort((a, b) => a - b);
    return s[Math.min(s.length - 1, Math.floor(s.length * p))];
  }

  function summary() {
    const playing = posRows.filter(r => r.isPlaying === 1);
    const abs = playing.map(r => Math.abs(r.diff));
    const residuals = playing.map(r => r.diff);
    const steps = playing.map(r => r.step);

    let backwardSteps = 0, maxBackStep = 0, oldSeekHits = 0, bigSteps = 0;
    for (const r of playing) {
      if (r.step < -20) { backwardSteps++; maxBackStep = Math.max(maxBackStep, -r.step); }
      if (r.step > 200) bigSteps++;
      if (Math.abs(r.diff) > 800) oldSeekHits++;
    }

    syncProbeRows();
    const rtts = probeRows.map(r => r.rtt);
    const owdMs = clock.probeRttMs === null ? null : clock.probeRttMs / 2;
    const span = posRows.length ? Number(posRows[posRows.length - 1].t) - Number(posRows[0].t) : 0;

    // 时钟偏移估计：skew 的中位数减去单向时延
    const medianSkew = skewWindow.length ? percentile(skewWindow, 0.5) : null;
    const clockOffset = clock.serverClockOffset;
    const syncedTotal = syncedHits + syncedMisses;

    return {
      spanSeconds: span,
      positionSamples: posRows.length,
      anchorSamples: anchorRows.length,
      playingSamples: playing.length,
      probeSamples: probeRows.length,
      rttMs: rtts.length ? Math.min.apply(null, rtts) : null,
      rttMedianMs: rtts.length ? percentile(rtts, 0.5) : null,
      rttMaxMs: rtts.length ? Math.max.apply(null, rtts) : null,
      owdMs: owdMs,
      medianSkewMs: medianSkew,
      clockOffsetEstimateMs: clockOffset,
      clockOffsetSource: clock.probeOffset !== null ? 'roundtrip(minRTT)' : 'skewP10(fallback)',
      probeBestRttMs: clock.probeBestRtt,
      trimMs: clock.getTrim(),
      clockSyncedHits: syncedHits,
      clockSyncedMisses: syncedMisses,
      compensationActiveRatio: syncedTotal ? syncedHits / syncedTotal : null,
      residualDiffMs: {
        p50: percentile(residuals, 0.5),
        p95: percentile(residuals, 0.95),
        min: residuals.length ? Math.min.apply(null, residuals) : 0,
        max: residuals.length ? Math.max.apply(null, residuals) : 0
      },
      residualAbsMs: {
        p50: percentile(abs, 0.5),
        p95: percentile(abs, 0.95),
        max: abs.length ? Math.max.apply(null, abs) : 0
      },
      calibrateStepMs: {
        p50: percentile(steps, 0.5),
        min: steps.length ? Math.min.apply(null, steps) : 0,
        max: steps.length ? Math.max.apply(null, steps) : 0
      },
      backwardPulls: pulls.length,
      backwardStepsOver20ms: backwardSteps,
      maxBackwardStepMs: maxBackStep,
      forwardStepsOver200ms: bigSteps,
      oldSeekRuleHits: oldSeekHits,
      estimate: {
        // 逐条到达延迟补偿的生效比例（learning 完成前走旧兜底逻辑）
        compensationActiveRatio: syncedTotal ? syncedHits / syncedTotal : null,
        // 补偿生效后，signed diff 即“歌词相对真实播放的滞后”
        lyricLagMeasuredMs: percentile(residuals, 0.5),
        lyricLagMeasuredP95Ms: percentile(abs, 0.95),
        oneWayDelayMs: owdMs
      }
    };
  }

  const CSV_HEADER = 'kind,tSec,wall,seq,serverPos,atUnixMs,isPlaying,localBefore,target,diff,step,' +
    'skew,latency,synced,lineIdx,lineStart,lineEnd,remainToEnd,rttMs,owdMs';

  function rowToCsv(r) {
    return [r.kind, r.t, r.wall, r.seq, num(r.serverPos), r.atUnix || '', r.isPlaying,
      num(r.localBefore), num(r.target), num(r.diff), num(r.step),
      num(r.skew), num(r.latency), r.synced, r.lineIdx, r.lineStart, r.lineEnd,
      r.remain === '' ? '' : num(r.remain), num(r.rtt), num(r.owd)].join(',');
  }

  function toCsv() {
    const out = [CSV_HEADER];
    for (const r of anchorRows) out.push(rowToCsv(r));
    for (const r of posRows) out.push(rowToCsv(r));
    out.push('');
    out.push('#probe,tSec,wall,rttMs,owdMs,serverPos,isPlaying');
    for (const p of probeRows) {
      out.push(['#probe', p.t, p.wall, p.rtt.toFixed(1), num(p.owd), '', ''].join(','));
    }
    out.push('');
    out.push('#pull,tSec,wall,seq,diff,step,lineIdx');
    for (const p of pulls) {
      out.push(['#pull', p.t, p.wall, p.seq, num(p.diff), num(p.step), p.lineIdx].join(','));
    }
    return out.join('\n');
  }

  function download() {
    const blob = new Blob([toCsv()], { type: 'text/csv;charset=utf-8' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = 'lyriccast-diag-' + Date.now() + '.csv';
    document.body.appendChild(a);
    a.click();
    setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
  }

  async function copy() {
    const text = JSON.stringify(summary(), null, 2);
    try {
      await navigator.clipboard.writeText(text);
      return '已复制摘要到剪贴板';
    } catch (e) {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.style.cssText = 'position:fixed;left:8px;top:8px;width:90vw;height:60vh;z-index:99;' +
        'background:#0b0d14;color:#EDE7DC;border:1px solid #444;font:11px/1.5 monospace';
      document.body.appendChild(ta);
      ta.select();
      return '剪贴板不可用，已展开文本框（长按全选复制）';
    }
  }

  function mount() {
    const btn = document.createElement('button');
    btn.textContent = '诊断';
    btn.style.cssText = 'position:fixed;right:10px;bottom:64px;z-index:20;cursor:pointer;' +
      'border:1px solid rgba(244,178,95,.5);background:rgba(12,14,20,.86);color:#F4B25F;' +
      'border-radius:999px;padding:7px 12px;font:600 11px/1 ui-monospace,monospace;letter-spacing:.08em';

    let open = false;
    btn.addEventListener('click', async () => {
      if (open) return;
      open = true;
      const s = summary();
      const box = document.createElement('div');
      box.style.cssText = 'position:fixed;left:8px;right:8px;bottom:110px;z-index:21;max-height:52vh;' +
        'overflow:auto;border:1px solid rgba(255,255,255,.14);border-radius:12px;' +
        'background:rgba(8,9,13,.97);color:#EDE7DC;padding:10px 12px;font:11px/1.6 ui-monospace,monospace';
      box.textContent = JSON.stringify(s, null, 2);

      // 手动微调：用来抵消蓝牙音频延迟 / 个人观感
      const trimBar = document.createElement('div');
      trimBar.style.cssText = 'display:flex;align-items:center;gap:6px;margin-bottom:8px;flex-wrap:wrap';
      const trimLabel = document.createElement('span');
      trimLabel.style.cssText = 'min-width:150px';
      const renderTrim = () => {
        const v = clock.getTrim();
        trimLabel.textContent = '歌词偏移: ' + (v > 0 ? '+' : '') + v + ' ms' +
          (v > 0 ? ' (提前)' : v < 0 ? ' (延后)' : '');
      };
      renderTrim();

      const trimBtn = (label, delta) => {
        const b = document.createElement('button');
        b.textContent = label;
        b.style.cssText = 'cursor:pointer;border:1px solid rgba(255,255,255,.2);background:transparent;' +
          'color:#EDE7DC;border-radius:8px;padding:5px 9px;font:600 11px/1 ui-monospace,monospace';
        b.addEventListener('click', () => {
          clock.setTrim(clock.getTrim() + delta);
          renderTrim();
        });
        return b;
      };

      trimBar.appendChild(trimLabel);
      trimBar.appendChild(trimBtn('-50', -50));
      trimBar.appendChild(trimBtn('-10', -10));
      trimBar.appendChild(trimBtn('+10', 10));
      trimBar.appendChild(trimBtn('+50', 50));
      trimBar.appendChild(trimBtn('复位', -clock.getTrim()));

      const bar = document.createElement('div');
      bar.style.cssText = 'display:flex;gap:8px;margin-bottom:8px';
      const mk = (label, fn) => {
        const b = document.createElement('button');
        b.textContent = label;
        b.style.cssText = 'cursor:pointer;border:1px solid rgba(255,255,255,.2);background:transparent;' +
          'color:#EDE7DC;border-radius:8px;padding:5px 10px;font:600 11px/1 ui-monospace,monospace';
        b.addEventListener('click', fn);
        return b;
      };
      const close = mk('关闭', () => { box.remove(); open = false; });
      bar.appendChild(mk('下载 CSV', download));
      bar.appendChild(mk('复制摘要', async () => { const m = await copy(); close.textContent = m; }));
      bar.appendChild(close);

      const pre = document.createElement('div');
      pre.textContent = box.textContent;
      box.textContent = '';
      box.appendChild(trimBar);
      box.appendChild(bar);
      box.appendChild(pre);
      document.body.appendChild(box);
    });

    document.body.appendChild(btn);
  }

  mount();

  const api = {
    beforePos: beforePos, afterPos: afterPos, onAnchor: onAnchor,
    summary: summary, toCsv: toCsv,
    rows: posRows, anchors: anchorRows, probes: probeRows, pulls: pulls,
    clock: () => ({
      probeRttMs: clock.probeRttMs, probeBestRtt: clock.probeBestRtt, serverClockOffset: clock.serverClockOffset,
      source: clock.probeOffset !== null ? 'roundtrip' : 'skewP10', latencyMs: clock.latencyMs, trimMs: clock.getTrim()
    }),
    setTrim: (v) => clock.setTrim(v),
    ui: () => {
      const t = clock.nowMs();
      return {
        manual: gesture.manual, mode: gesture.mode, offset: Math.round(renderer.scrollOffset),
        bounds: {
          min: Math.round(renderer.bounds.min),
          max: Math.round(renderer.bounds.max)
        },
        gapLine: renderer.gapLine, now: Math.round(t), posLine: renderer.lineAt(t),
        gaps: renderer.gaps
      };
    },
    reset: () => { posRows.length = 0; anchorRows.length = 0; pulls.length = 0; }
  };
  window.__lcDiag = api;
  return api;
}
