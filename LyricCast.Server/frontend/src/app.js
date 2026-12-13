
import { Spring } from './spring.js';
import { PlaybackClock } from './clock.js';
import { LyricsRenderer } from './renderer.js';

(() => {
  const $ = id => document.getElementById(id);
  const clamp = (v, a, b) => v < a ? a : (v > b ? b : v);

  const stage = $('stage');
  const viewport = $('viewport');
  const track = $('track');
  const emptyEl = $('empty');
  const statusEl = $('status');
  const disc = $('disc');
  const cover = $('cover');

  // ---------------------------------------------------------------- 状态

  let ws = null;
  let connection = 'connecting';   // connecting | on | off
  let lines = [];                  // {start,end,node,primary,syls,fillState}
  let activeIndex = -1;
  let songKey = '';
  let lyricsKey = '';
  let lastLyricsJson = '';
  let stale = false;
  let hasTertiary = false;

  // 播放时钟：唯一时间权威（src/clock.js）。这里只保留与视图相关的标志位。
  let hasSong = false;
  let raf = 0;
  let reconnectTimer = 0;
  let reconnectDelay = 2000;

  const setConn = (state, text) => {
    connection = state;
    document.body.dataset.conn = state === 'on' ? 'on' : (state === 'connecting' ? 'connecting' : 'off');
    statusEl.textContent = text;
  };

  const updateStatus = () => {
    if (connection === 'off') { setConn('off', '已断开 · 请重新配对'); return; }
    if (connection === 'connecting') { setConn('connecting', '连接中…'); return; }
    const parts = ['已连接'];
    if (stale) parts.push('歌词同步中');
    if (hasSong && !clock.isPlaying) parts.push('已暂停');
    if (!hasSong) parts.push('等待播放');
    setConn('on', parts.join(' · '));
  };

  // 时钟需要回调视图：seek → 请求重定位；结构性变化 → 刷新状态栏
  const clock = new PlaybackClock({
    onSeek: () => renderer.requestSeekLayout(),
    onChange: () => updateStatus()
  });

  // 渲染层（只有它碰歌词 DOM；时间由 clock 传入）
  const renderer = new LyricsRenderer({ viewport, track, stage, emptyEl });

  // ---------------------------------------------------------------- 连接

  function connect() {
    if (ws) { try { ws.close(); } catch {} ws = null; }
    clearTimeout(reconnectTimer);

    // 重连/插件重启后版本号会从 0 重新开始，必须丢弃旧的版本水位与去重缓存
    applySnapshot._v = -1;
    lastLyricsJson = '';

    // 设备凭证只放在 HttpOnly Cookie 里，URL 中不出现任何令牌。
    const url = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws';
    ws = new WebSocket(url);
    setConn('connecting', '连接中…');

    ws.onopen = () => {
      reconnectDelay = 2000;
      setConn('on', '已连接');
      updateStatus();

      // 到达延迟补偿需要知道单向时延量级：连上后立刻探测一次，之后每 20s 一次
      clock.startProbing(20000);
    };

    ws.onclose = e => {
      clock.stopProbing();
      clock.setPlaying(false);
      setConn('off', '已断开 (' + e.code + ')');
      // 1006 通常是握手 401（设备被撤销/凭证过期）；先确认授权状态，再决定重连还是配对。
      verifyAuth().then(state => {
        if (state === 'unauthorized') showPair(true);
        else scheduleReconnect();
      });
    };

    ws.onerror = () => { setConn('off', '连接失败'); };

    ws.onmessage = ev => {
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      const d = msg.data || {};

      switch (msg.type) {
        case 'hello':
        case 'state': {
          const preA = diag ? diag.beforePos() : null;
          applySnapshot(d, true);
          if (diag) diag.onAnchor(msg, d, true, preA);
          break;
        }
        case 'playback': {
          const preB = diag ? diag.beforePos() : null;
          applySnapshot(d, false);
          if (diag) diag.onAnchor(msg, d, false, preB);
          break;
        }
        case 'lyrics':
          renderLyrics(d);
          break;
        case 'position': {
          const pre = diag ? diag.beforePos() : null;
          clock.onPosition(d);
          if (diag) diag.afterPos(msg, d, pre);
          break;
        }
        case 'cover':
          updateCover(d.id);
          break;
      }
    };
  }

  function scheduleReconnect() {
    clearTimeout(reconnectTimer);
    reconnectTimer = setTimeout(() => { connect(); }, reconnectDelay);
    reconnectDelay = Math.min(reconnectDelay * 2, 30000);
  }

  async function verifyAuth() {
    try {
      const r = await fetch('/api/state', { cache: 'no-store' });
      if (r.ok) return 'ok';
      if (r.status === 401) {
        setConn('off', '需要配对后才能访问');
        return 'unauthorized';
      }
      return 'error';
    } catch {
      return 'error';
    }
  }

  function normalizeCode(value) {
    return (value || '').toUpperCase().replace(/[^0-9A-Z]/g, '');
  }

  async function pair() {
    const code = normalizeCode($('code').value);
    if (code.length !== 8) {
      setConn('off', '请输入 8 位配对码');
      showPair(true);
      return;
    }

    const button = $('pair');
    button.disabled = true;

    try {
      const r = await fetch('/api/pair', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code, deviceName: ($('deviceName').value || '').trim() })
      });

      if (r.status === 429) {
        const data = await r.json().catch(() => null);
        const wait = data && data.retryAfter ? '（' + data.retryAfter + ' 秒后重试）' : '';
        setConn('off', '尝试过于频繁，请稍后再试' + wait);
        showPair(true);
        return;
      }

      if (!r.ok) {
        setConn('off', '配对失败：配对码错误、已过期或已被使用');
        showPair(true);
        return;
      }

      showPair(false);
      connect();
    } catch {
      setConn('off', '配对请求失败');
      showPair(true);
    } finally {
      button.disabled = false;
    }
  }

  function showPair(show) {
    $('pairPanel').classList.toggle('hidden', !show);
    if (show) setTimeout(() => $('code').focus(), 60);
  }

  async function start() {
    showPair(false);
    const state = await verifyAuth();
    if (state === 'ok') connect();
    else if (state === 'unauthorized') showPair(true);
    else {
      setConn('off', '无法连接电脑，请确认插件已启用');
      scheduleReconnect();
    }
  }

  // ---------------------------------------------------------------- 快照 / 位置

  function applySnapshot(d, full) {
    if (typeof d.version === 'number') {
      // 过期快照丢弃（乱序保护）
      if (full && d.version < (applySnapshot._v || -1)) return;
      applySnapshot._v = d.version;
    }

    renderSong(d);
    if (full && d.lyrics) renderLyrics(d.lyrics);
    if (full) updateCover(d.cover ? d.cover.id : null);

    // 位置锚点、到达延迟补偿、seek 判定都属于时钟的职责
    clock.onSnapshot(d, full);
  }

  // ---------------------------------------------------------------- 歌曲 / 封面

  function renderSong(d) {
    const song = d.song || null;
    const key = song ? (song.title + '|' + song.artist) : '';

    if (key !== songKey) {
      songKey = key;
      renderer.reset();
    }

    hasSong = !!song;
    $('title').textContent = song ? song.title : '等待播放';
    $('meta').textContent = song
      ? [song.artist, song.album].filter(Boolean).join(' · ')
      : '';
  }

  function updateCover(id) {
    if (id === updateCover._id) return;
    updateCover._id = id;

    if (!id) {
      disc.classList.remove('on');
      cover.removeAttribute('src');
      applyAmbient(null);
      return;
    }

    cover.src = '/api/cover?v=' + encodeURIComponent(id);
    disc.classList.add('on');
    applyAmbient(cover);
  }

  // ---------------------------------------------------------------- 封面取色 → 环境光
  // 把封面降采样到 12x12，按色相桶统计：最"有存在感"的颜色做暖光，整体平均做冷光。
  // 纯 canvas 2D，不引入任何依赖；跨域污染时静默放弃（保持默认配色）。

  const ambientCanvas = document.createElement('canvas');
  ambientCanvas.width = 12;
  ambientCanvas.height = 12;

  // HSL -> CSS（h ∈ [0,1)），用于把封面主色派生出一整套主题色
  function rgbToHsl(r, g, b) {
    r /= 255; g /= 255; b /= 255;
    const mx = Math.max(r, g, b), mn = Math.min(r, g, b);
    const l = (mx + mn) / 2;
    if (mx === mn) return [0, 0, l];
    const d = mx - mn;
    const sat = l > 0.5 ? d / (2 - mx - mn) : d / (mx + mn);
    let h;
    if (mx === r) h = (g - b) / d + (g < b ? 6 : 0);
    else if (mx === g) h = (b - r) / d + 2;
    else h = (r - g) / d + 4;
    return [h / 6, sat, l];
  }

  function hslCss(h, sat, l) {
    const f = n => {
      const k = (n + h * 12) % 12;
      const c = l - sat * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1));
      return Math.round(c * 255);
    };
    return 'rgb(' + f(0) + ',' + f(8) + ',' + f(4) + ')';
  }

  const THEME_VARS = ['--warm', '--hot', '--dim', '--ash', '--muted'];
  const DEFAULT_HUE = 32 / 360;      // 未取到封面时的默认暖橙

  function resetPalette() {
    const root = document.documentElement;
    for (const v of THEME_VARS) root.style.removeProperty(v);
    const haze = document.querySelector('.haze');
    if (haze) { haze.style.removeProperty('--c1'); haze.style.removeProperty('--c2'); }
  }

  const toGlow = (r, g, b) => {
    const mx = Math.max(r, g, b);
    if (mx < 1) return '244,178,95';
    const k = Math.min(2.4, 210 / mx);          // 提亮到适合做辉光的亮度
    const f = v => Math.round(Math.min(255, v * k));
    return f(r) + ',' + f(g) + ',' + f(b);
  };

  function applyAmbient(img) {
    const haze = document.querySelector('.haze');
    if (!haze) return;

    if (!img || !img.naturalWidth) {
      resetPalette();
      return;
    }

    let data;
    try {
      const ctx = ambientCanvas.getContext('2d', { willReadFrequently: true });
      if (!ctx) return;
      ctx.clearRect(0, 0, 12, 12);
      ctx.drawImage(img, 0, 0, 12, 12);
      data = ctx.getImageData(0, 0, 12, 12).data;
    } catch (e) {
      return;                                    // 画布被污染 / 解码失败
    }

    let ar = 0, ag = 0, ab = 0, an = 0;
    const buckets = new Map();

    for (let i = 0; i < data.length; i += 4) {
      if (data[i + 3] < 128) continue;
      const r = data[i], g = data[i + 1], b = data[i + 2];
      ar += r; ag += g; ab += b; an++;

      const key = ((r >> 5) << 6) | ((g >> 5) << 3) | (b >> 5);
      const cur = buckets.get(key);
      if (cur) { cur.r += r; cur.g += g; cur.b += b; cur.n++; }
      else buckets.set(key, { r, g, b, n: 1 });
    }

    if (!an) return;

    let accent = null, best = -1;
    for (const c of buckets.values()) {
      if (c.n < 4) continue;
      const r = c.r / c.n, g = c.g / c.n, b = c.b / c.n;
      const mx = Math.max(r, g, b) || 1;
      const sat = (mx - Math.min(r, g, b)) / mx;
      const score = c.n * (0.25 + sat);
      if (score > best) { best = score; accent = { r, g, b }; }
    }

    const avg = { r: ar / an, g: ag / an, b: ab / an };
    const warm = accent || avg;

    haze.style.setProperty('--c1', toGlow(warm.r, warm.g, warm.b));
    haze.style.setProperty('--c2', toGlow(avg.r * 0.78, avg.g * 0.86, avg.b * 1.14));

    // 由主色派生整套主题色：饱和度不足（黑白封面）时回落到默认暖橙
    let [h, s0] = rgbToHsl(warm.r, warm.g, warm.b);
    if (!(s0 > 0.08)) { h = DEFAULT_HUE; s0 = 0.6; }

    const sat = Math.max(0.5, Math.min(0.88, s0 * 1.7));
    const root = document.documentElement;

    root.style.setProperty('--warm', hslCss(h, sat, 0.63));
    root.style.setProperty('--hot', hslCss(h, sat * 0.72, 0.94));
    root.style.setProperty('--dim', hslCss(h, Math.min(0.2, s0 * 0.4), 0.47));
    root.style.setProperty('--ash', hslCss(h, Math.min(0.13, s0 * 0.28), 0.63));
    root.style.setProperty('--muted', hslCss(h, Math.min(0.11, s0 * 0.24), 0.54));
  }

  // ---------------------------------------------------------------- 歌词渲染

  function renderLyrics(payload) {
    if (!payload) return;

    const json = JSON.stringify(payload);
    if (json === lastLyricsJson) return;
    lastLyricsJson = json;

    lyricsKey = payload.songKey || '';

    stale = payload.matchesCurrentSong === false;
    stage.classList.toggle('stale', stale);

    const state = payload.state;         // 0 None, 1 Loading, 2 NotFound, 3 Ready
    const list = Array.isArray(payload.lines) ? payload.lines : [];

    if (state === 0) { renderer.setEmpty('等待播放'); return; }
    if (state === 1 && list.length === 0) { renderer.setEmpty('歌词加载中'); return; }
    if (state === 2 || (state === 3 && list.length === 0)) { renderer.setEmpty('未找到歌词'); return; }

    // setLines 内部会在测量之前应用 has-translit（它影响行高）
    hasTertiary = renderer.setLines(list, clock.nowMs());
    updateStatus();
  }

  // ---------------------------------------------------------------- 行内测量 / 版式 / 弹簧
  //
  // 运动模型参考 Ruytha/lyric-player（AGPL-3.0，仅借鉴思路，代码为独立实现）：
  //  - 每行一个解析式阻尼弹簧（闭式解，与帧率无关），焦点切换时按 45ms 阶梯级联
  //  - 行层次按「距焦点行距」连续推导 opacity / scale / blur
  //  - 逐字遮罩用「单条连续前沿」扫描整行，软边跨过词与词的间隙
  //
  // 播放时间仍完全由 LyricCast 的 PlaybackClock 提供，这里只消费 nowMs()。

  // ---- 手势滚动 ----
  // 手势回弹/回位用的软弹簧（renderer.js 内部有自己的同一组参数；S6 会把这里搬进 gesture.js）
  const SPRING_SOFT = { stiffness: 90, damping: 15, mass: 0.9 };
  const RESUME_MS = 3000;        // 停止操作多久后恢复自动跟随
  const RUBBER = 0.55;           // 越界阻尼系数
  const DECEL_PER_MS = 0.998;    // 惯性衰减（每毫秒）
  const DRAG_THRESHOLD = 6;      // 超过多少像素才算拖动（区分点击）


  let manual = false;                 // 用户接管滚动（暂停自动跟随）
  let manualMode = 'idle';            // idle | drag | inertia | spring
  let manualV = 0;                    // 惯性速度（px/s）
  let manualSince = 0;                // 最后一次交互时间
  let manualSpring = null;            // 在 class Spring 之后初始化
  let dragState = null;
  let wheelTimer = 0;
  let manualReturning = false;
  let lastFrameAt = 0;

  manualSpring = new Spring(SPRING_SOFT);

  // ---------------------------------------------------------------- 歌词渲染




  /** 以 anchor 为焦点，算出每行应该落在的视口内 y 坐标。 */

  /**
   * mode: 'tick'    正常播完一行 → 按 tempo 弹簧 + 阶梯级联
   *       'seek'    跳转/切歌 → 更软的弹簧，整屏一起走
   *       'instant' 立即落位（构建/旋转/resize）
   */

  // ---------------------------------------------------------------- 手势滚动

  /** 越界阻尼：拖出边界后越拉越紧，松手回弹 */
  function rubberBand(v) {
    const { min, max } = renderer.bounds;
    const d = renderer.viewH || 600;
    const band = x => (1 - 1 / ((x * RUBBER) / d + 1)) * d;
    if (v > max) return max + band(v - max);
    if (v < min) return min - band(min - v);
    return v;
  }

  const clampManual = v =>
    Math.min(renderer.bounds.max, Math.max(renderer.bounds.min, v));

  function enterManual() {
    manualSince = performance.now();
    if (!manual) {
      manual = true;
      viewport.classList.add('manual');
      renderer.setUserScrolling(true);
    }
  }

  function springManualTo(target) {
    manualMode = 'spring';
    manualSpring.jump(renderer.scrollOffset);
    manualSpring.setTarget(target, 0);
  }

  /** 松手：越界 → 回弹；有速度 → 惯性；否则静止 */
  function releaseManual(v) {
    const clamped = clampManual(renderer.scrollOffset);
    if (Math.abs(clamped - renderer.scrollOffset) > 0.5) {
      springManualTo(clamped);
    } else if (Math.abs(v) > 60) {
      manualMode = 'inertia';
      manualV = v;
    } else {
      manualMode = 'idle';
      manualV = 0;
    }
    manualSince = performance.now();
  }

  function stepManual(dt, tNow) {
    if (!manual) return;

    if (manualMode === 'inertia') {
      renderer.setScrollOffset(renderer.scrollOffset + manualV * dt);
      manualV *= Math.pow(DECEL_PER_MS, dt * 1000);

      const clamped = clampManual(renderer.scrollOffset);
      if (Math.abs(clamped - renderer.scrollOffset) > 1) {
        renderer.setScrollOffset(rubberBand(renderer.scrollOffset));
        springManualTo(clamped);
      } else if (Math.abs(manualV) < 30) {
        manualV = 0;
        manualMode = 'idle';
      }
    } else if (manualMode === 'spring') {
      if (!manualSpring.step(dt)) manualMode = 'idle';
      renderer.setScrollOffset(manualSpring.value);
    }

    // 停手一段时间后恢复自动跟随（回位动画期间仍接管，避免和自动布局打架）
    if (!manualReturning && manualMode !== 'drag' && tNow - manualSince > RESUME_MS) {
      manualReturning = true;
      manualV = 0;
      springManualTo(0);
      renderer.relayout('seek');
    }

    if (manualReturning && manualMode === 'idle') {
      manualReturning = false;
      renderer.setScrollOffset(0);
      manual = false;
      renderer.setUserScrolling(false);
      viewport.classList.remove('manual');
    }
  }

  // ---- 指针 / 滚轮 ----

  function bindScrollGestures() {
    viewport.addEventListener('pointerdown', e => {
      if (!renderer.lineCount || e.button > 0) return;
      if (manualMode === 'inertia' || manualMode === 'spring') {
        manualSpring.jump(renderer.scrollOffset);
        manualMode = 'drag';
        manualV = 0;
      }
      dragState = { id: e.pointerId, y: e.clientY, base: renderer.scrollOffset, active: false, samples: [] };
    });

    viewport.addEventListener('pointermove', e => {
      if (!dragState || e.pointerId !== dragState.id) return;

      if (!dragState.active) {
        if (Math.abs(e.clientY - dragState.y) < DRAG_THRESHOLD) return;
        dragState.active = true;
        dragState.y = e.clientY;
        dragState.base = renderer.scrollOffset;
        dragState.samples = [];
        try { viewport.setPointerCapture(e.pointerId); } catch (err) { /* 指针已释放 */ }
        viewport.classList.add('dragging');
        manualMode = 'drag';
        manualV = 0;
      }

      e.preventDefault();
      enterManual();
      renderer.setScrollOffset(rubberBand(dragState.base + (e.clientY - dragState.y)));

      const now = performance.now();
      dragState.samples.push({ t: now, y: e.clientY });
      while (dragState.samples.length > 2 && now - dragState.samples[0].t > 100) dragState.samples.shift();
    });

    const finish = e => {
      if (!dragState || e.pointerId !== dragState.id) return;
      let v = 0;
      if (dragState.active) {
        const s = dragState.samples;
        const first = s[0], last = s[s.length - 1];
        if (first && last && last.t > first.t && performance.now() - last.t < 80) {
          v = ((last.y - first.y) / (last.t - first.t)) * 1000;
        }
        releaseManual(e.type === 'pointercancel' ? 0 : v);
      }
      dragState = null;
      viewport.classList.remove('dragging');
    };
    viewport.addEventListener('pointerup', finish);
    viewport.addEventListener('pointercancel', finish);

    // 滚轮 / 触控板：累积位移，停手后走同一套回弹/惯性逻辑
    viewport.addEventListener('wheel', e => {
      if (!renderer.lineCount) return;
      e.preventDefault();
      const k = e.deltaMode === 1 ? 40 : e.deltaMode === 2 ? renderer.viewH : 1;
      enterManual();
      if (manualMode === 'inertia' || manualMode === 'spring') {
        manualSpring.jump(renderer.scrollOffset);
      }
      manualMode = 'idle';
      manualV = 0;
      renderer.setScrollOffset(rubberBand(renderer.scrollOffset - e.deltaY * k));

      clearTimeout(wheelTimer);
      wheelTimer = setTimeout(() => {
        const clamped = clampManual(renderer.scrollOffset);
        if (Math.abs(clamped - renderer.scrollOffset) > 0.5) springManualTo(clamped);
      }, 140);
    }, { passive: false });
  }


  // ---------------------------------------------------------------- 每帧

  // 只负责「推进手势 + 把播放位置交给渲染层」。时间来自 PlaybackClock。
  function frame() {
    const tNow = performance.now();
    const dt = lastFrameAt ? Math.min(0.05, Math.max(0, (tNow - lastFrameAt) / 1000)) : 0;
    lastFrameAt = tNow;

    stepManual(dt, tNow);
    renderer.update(dt, clock.nowMs());

    raf = requestAnimationFrame(frame);
  }


  // ---------------------------------------------------------------- 交互

  cover.addEventListener('load', () => applyAmbient(cover));
  bindScrollGestures();

  $('pair').addEventListener('click', pair);
  $('code').addEventListener('keydown', e => { if (e.key === 'Enter') pair(); });

  $('translitBtn').addEventListener('click', () => {
    const on = !document.body.classList.contains('show-translit');
    document.body.classList.toggle('show-translit', on);
    $('translitBtn').setAttribute('aria-pressed', on ? 'true' : 'false');
    try { localStorage.setItem('lc.translit', on ? '1' : '0'); } catch {}
  });

  let resizeTimer = 0;
  window.addEventListener('resize', () => {
    clearTimeout(resizeTimer);
    // 旋转 / 视口变化会改变行高与锚点，重新测量后立即落位（不播动画）
    resizeTimer = setTimeout(() => {
      if (!renderer.lineCount) return;
      renderer.measure();
      renderer.relayout('instant');
    }, 60);
  });

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) return;

    // 后台期间 rAF 暂停会让本地时钟累积偏差，回来时标记重新校准，
    // 并立即拉取一次权威状态，缩短偏差窗口。
    clock.recalibrate();
    if (renderer.hasActiveLine) renderer.requestSeekLayout();
    if (renderer.lineCount) {
      renderer.measure();
      renderer.relayout('instant');
    }
    fetch('/api/state', { cache: 'no-store' })
      .then(r => { if (r.ok) return r.json(); throw 0; })
      .then(j => { if (typeof j.positionMs === 'number') applySnapshot(j, false); })
      .catch(() => {});
  });

  // ---------------------------------------------------------------- 诊断（?diag=1）
  // 只读：不改变播放时钟行为。未带 ?diag=1 时零开销，不产生任何日志。
  // 记录：RTT / 单向时延估计 / 时钟偏移、服务端位置、本地预测位置、校准前后偏差、
  //       当前行索引与距行尾剩余时间。用于判断「歌词错位」到底是时延、时钟还是歌词文件偏移。
  // 不记录任何设备凭证、配对码或 AccessToken。
  // 诊断本身绝不能影响播放：任何异常都降级为“无诊断”
  const diag = (() => {
    try {
      return buildDiag();
    } catch (e) {
      console.warn('[lyriccast] 诊断已禁用:', (e && e.message) || e);
      return null;
    }
  })();

  function buildDiag() {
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
      const i = activeIndex;
      if (i < 0 || !lines[i]) return { i: -1, start: '', end: '', remain: '' };
      const l = lines[i];
      const end = (l.end === null || l.end === undefined) ? '' : l.end;
      return { i: i, start: l.start, end: end, remain: end === '' ? '' : (end - clock.nowMs()).toFixed(1) };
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
          manual: manual, mode: manualMode, offset: Math.round(renderer.scrollOffset),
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

  // ---------------------------------------------------------------- 启动

  try {
    const tr = localStorage.getItem('lc.translit') === '1';
    document.body.classList.toggle('show-translit', tr);
    $('translitBtn').setAttribute('aria-pressed', tr ? 'true' : 'false');
  } catch {}

  start();
  cancelAnimationFrame(raf);
  frame();
})();
