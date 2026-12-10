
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

  // 播放时钟：锚点 + 单调流逝（performance.now）。position 消息只做平滑校准，
  // 显式 Seek / 切歌 / 暂停恢复由 playback/state/hello 消息负责硬重锚。
  let posBase = 0;        // 锚点位置（毫秒）
  let posAt = 0;          // 锚点时刻（performance.now 单调时钟）
  let playing = false;
  let hasSong = false;
  let seekScroll = false;
  let needRecalibrate = false;
  let raf = 0;
  let reconnectTimer = 0;
  let reconnectDelay = 2000;
  let rttTimer = 0;

  const nowMs = () => playing ? posBase + (performance.now() - posAt) : posBase;

  // ---- 到达延迟补偿 ----------------------------------------------------
  // 锚点设在“消息到达时刻”，所以显示位置天然落后一个「到达延迟」。
  // 到达延迟 = skew − 两端时钟偏移。旧实现直接拿 skew 当延迟，隐含
  // “两端墙钟对齐”的前提；真机上手机时钟常常偏差数百毫秒，skew 一旦落到
  // [0,1200) 之外就静默关闭补偿（实测真机生效率仅 0.8%），歌词因此稳定滞后。
  let probeRttMs = null;         // 最近若干次 /api/state 往返时延的最小值（诊断/兜底）
  let probeOffset = null;        // 由往返采样得到的绝对时钟偏移（取 RTT 最小的一次，最可信）
  let probeBestRtt = null;
  let serverClockOffset = null;  // 服务端时钟 − 本地时钟（毫秒）
  let clockLatencyMs = 0;        // 最近一次采用的到达延迟补偿（诊断用）
  const rttWindow = [];
  const skewRing = [];
  const probeHistory = [];       // 诊断用：{ t, rtt }
  const probeSamples = [];       // 最近若干次 { rtt, offset }

  // 手动微调（毫秒）：正值 = 歌词提前，负值 = 歌词延后。
  // 用于抵消蓝牙音频延迟（150~300ms，通常需要【负值】）或显示/个人偏好。
  let trimMs = 0;
  try {
    const saved = Number(localStorage.getItem('lc.trim'));
    if (Number.isFinite(saved)) trimMs = Math.max(-500, Math.min(500, Math.round(saved)));
  } catch (e) { /* 隐私模式下忽略 */ }

  function setTrimMs(v) {
    const next = Math.max(-500, Math.min(500, Math.round(v)));
    const delta = next - trimMs;
    if (delta === 0) return;
    trimMs = next;
    posBase += delta;   // 立即生效，不用等下一次校准把它慢慢“漂”过去
    try { localStorage.setItem('lc.trim', String(trimMs)); } catch (e) { /* 忽略 */ }
  }

  const medianOf = a => { const s = a.slice().sort((x, y) => x - y); return s[s.length >> 1]; };

  async function probeRtt() {
    const t0 = performance.now();
    const w0 = Date.now();
    let body = null;
    let rtt;
    let w1;

    try {
      const r = await fetch('/api/state', { cache: 'no-store' });
      // 在解析 body 之前取时刻：JSON 解析 + 调度会多出几十毫秒，
      // 会让时钟偏移初值偏小，进而把补偿量钳到 0。
      rtt = performance.now() - t0;
      w1 = Date.now();
      if (!r.ok) return;
      body = await r.json();
    } catch {
      return;
    }
    rttWindow.push(rtt);
    if (rttWindow.length > 5) rttWindow.shift();
    probeRttMs = Math.min.apply(null, rttWindow);

    probeHistory.push({ t: performance.now() / 1000, rtt });
    if (probeHistory.length > 400) probeHistory.shift();

    // 用往返采样估计绝对时钟偏移：offset = 本地往返中点 − 服务端响应时刻。
    // 误差为 (去程 − 回程)/2，RTT 越小误差越小；因此优先采用窗口内 RTT 最小的采样。
    // （不能用 skew 的低分位：那假设“最快消息的延迟 ≈ minRTT/2”，
    //   在链路上有稳定单向延迟时会把延迟整体算进时钟偏移，导致补偿量永远偏小。）
    if (body && body.isPlaying === true) {
      const serverNow = Number(body.positionAtUnixMs) || 0;
      if (serverNow > 0) {
        const off = (w0 + w1) / 2 - serverNow;

        probeSamples.push({ rtt: rtt, offset: off });
        if (probeSamples.length > 6) probeSamples.shift();

        let best = probeSamples[0];
        for (const s of probeSamples) if (s.rtt < best.rtt) best = s;

        probeBestRtt = best.rtt;
        probeOffset = best.offset;
        serverClockOffset = probeOffset;
      }
    }
  }

  // 兜底估计：skew 的低分位 ≈ 时钟偏移 + 最小单向时延。
  // 只在完全没有可用的往返采样时使用（它无法区分“时钟偏移”和“稳定的单向延迟”）。
  function noteSkew(skew) {
    if (skewRing.length >= 4 && Math.abs(skew - medianOf(skewRing)) > 3000) {
      // 手机系统校时跳变：清空历史与探测采样，重新收敛
      skewRing.length = 0;
      probeSamples.length = 0;
      probeOffset = null;
      probeBestRtt = null;
      serverClockOffset = null;
    }

    skewRing.push(skew);
    if (skewRing.length > 45) skewRing.shift();

    if (probeOffset !== null) {
      serverClockOffset = probeOffset;
      return;
    }

    if (skewRing.length < 4) return;

    const sorted = skewRing.slice().sort((a, b) => a - b);
    const low = sorted[Math.floor(sorted.length * 0.1)];
    serverClockOffset = low - (probeRttMs === null ? 0 : probeRttMs / 2);
  }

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
    if (hasSong && !playing) parts.push('已暂停');
    if (!hasSong) parts.push('等待播放');
    setConn('on', parts.join(' · '));
  };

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
      probeRtt();
      clearInterval(rttTimer);
      rttTimer = setInterval(probeRtt, 20000);
    };

    ws.onclose = e => {
      clearInterval(rttTimer);
      rttTimer = 0;
      playState(false);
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
          applyPosition(d);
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

    if (typeof d.positionMs === 'number') {
      const snap = full || d.__songChanged === true;
      // 位置大幅变化视为 Seek/切歌，需要重定位滚动
      const isSeek = Math.abs(d.positionMs - nowMs()) > 1000;

      // 与 position 心跳一致：快照里的位置是“positionAtUnixMs 时刻”的位置，
      // 不做补偿就会把“发送时刻的位置”当成“此刻的位置”，
      // 表现为连接/重连/切歌瞬间一次性滞后（可达 100~200ms）。
      const atUnix = typeof d.positionAtUnixMs === 'number' ? d.positionAtUnixMs : 0;
      let latency = 0;
      if (atUnix > 0) {
        const skew = Date.now() - atUnix;
        noteSkew(skew);
        latency = serverClockOffset === null
          ? ((skew >= 0 && skew < 1200) ? skew : 0)
          : Math.max(0, Math.min(1200, skew - serverClockOffset));
        clockLatencyMs = latency;
      }

      posBase = d.positionMs + latency + trimMs;
      posAt = performance.now();
      playing = !!d.isPlaying;
      if (snap || isSeek) seekScroll = true;
      updateStatus();
    }
  }

  function applyPosition(d) {
    if (typeof d.positionMs !== 'number') return;

    const wallNow = Date.now();
    const perfNow = performance.now();
    const cur = nowMs();

    // atUnixMs 是服务端发送时刻的 epoch 毫秒。
    // 到达延迟 = skew − 时钟偏移，与两端墙钟是否对齐无关；
    // 未完成学习时退回旧逻辑（仅当 skew 看起来是一个合理的单向时延）。
    const skew = wallNow - (typeof d.atUnixMs === 'number' ? d.atUnixMs : wallNow);
    noteSkew(skew);

    const latency = serverClockOffset === null
      ? ((skew >= 0 && skew < 1200) ? skew : 0)
      : Math.max(0, Math.min(1200, skew - serverClockOffset));

    clockLatencyMs = latency;

    const target = d.positionMs + latency + trimMs;
    const isPlaying = !!d.isPlaying;
    const wasPlaying = playing;
    const diff = target - cur;

    // 普通 position 心跳不再按 800ms 阈值判 Seek（那是回弹根因）。
    // 只有兜底大偏差（漏判的 Seek / 后台长时间恢复）才允许硬重锚。
    if (needRecalibrate || Math.abs(diff) > 3000) {
      posBase = target;
      posAt = perfNow;
      needRecalibrate = false;
      seekScroll = true;
    } else if (wasPlaying !== isPlaying) {
      // 暂停冻结 / 恢复重建基准
      posBase = target;
      posAt = perfNow;
    } else if (isPlaying) {
      // 播放中：小步平滑校准（低增益 + 单次修正上限），绝不产生可见回退
      const gain = 0.15;
      const maxStep = 200;
      const step = Math.max(-maxStep, Math.min(maxStep, diff * gain));
      posBase = cur + step;
      posAt = perfNow;
    } else {
      // 暂停中：冻结在服务端位置
      posBase = target;
      posAt = perfNow;
    }

    playing = isPlaying;
    updateStatus();
  }

  const playState = p => { playing = p; posAt = performance.now(); };

  // ---------------------------------------------------------------- 歌曲 / 封面

  function renderSong(d) {
    const song = d.song || null;
    const key = song ? (song.title + '|' + song.artist) : '';

    if (key !== songKey) {
      songKey = key;
      resetView();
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

    const sameSong = payload.songKey && payload.songKey === lyricsKey;
    lyricsKey = payload.songKey || '';

    stale = payload.matchesCurrentSong === false;
    stage.classList.toggle('stale', stale);

    const state = payload.state;         // 0 None, 1 Loading, 2 NotFound, 3 Ready
    const list = Array.isArray(payload.lines) ? payload.lines : [];

    if (state === 0) { showEmpty('等待播放'); return; }
    if (state === 1 && list.length === 0) { showEmpty('歌词加载中'); return; }
    if (state === 2 || (state === 3 && list.length === 0)) { showEmpty('未找到歌词'); return; }

    buildLines(list, sameSong);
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

  const ALIGN_RATIO = 0.38;      // 焦点行中心落在视口 38% 处
  const STAGGER = 0.045;         // 级联：相邻行之间的延迟（秒）
  const STAGGER_DECAY = 0.9;     // 焦点以下级联加速
  const LOOKAHEAD_MS = 80;       // 略微提前开始滚动
  const SWEEP_FADE_EM = 0.55;    // 遮罩软边宽度（以主字号 em 计）
  const BLUR_MAX = 3;            // 最远行的模糊上限（px）
  const NEAR_RANGE = 9;          // 只有焦点附近的行跑弹簧动画

  const SPRING_TICK = { stiffness: 170, damping: 26, mass: 1 };
  const SPRING_SOFT = { stiffness: 90, damping: 15, mass: 0.9 };

  // ---- 手势滚动 ----
  const RESUME_MS = 3000;        // 停止操作多久后恢复自动跟随
  const RUBBER = 0.55;           // 越界阻尼系数
  const DECEL_PER_MS = 0.998;    // 惯性衰减（每毫秒）
  const DRAG_THRESHOLD = 6;      // 超过多少像素才算拖动（区分点击）

  // ---- 间奏点 ----
  const INTERLUDE_MIN_MS = 3500; // 空档超过这个长度才显示间奏点

  const reduceMotion = window.matchMedia
    ? window.matchMedia('(prefers-reduced-motion: reduce)').matches
    : false;

  let layoutAnchor = -1;
  let styleLine = -999;          // 上一次应用层次/填充的行
  let layoutReady = false;
  let manual = false;                 // 用户接管滚动（暂停自动跟随）
  let manualOffset = 0;               // 叠加在每行 transform 上的位移
  let manualMode = 'idle';            // idle | drag | inertia | spring
  let manualV = 0;                    // 惯性速度（px/s）
  let manualSince = 0;                // 最后一次交互时间
  let manualBounds = { min: 0, max: 0 };
  let manualSpring = null;   // 在 class Spring 之后初始化
  let dragState = null;
  let wheelTimer = 0;
  let manualReturning = false;
  let gapPx = 24;
  let viewH = 0;
  let lastFrameAt = 0;

  // 闭式解阻尼弹簧：给定位置/速度/目标，直接给出 t 时刻的解析解。
  // zeta >= 1 按临界阻尼处理（最快且不过冲）。
  function solveSpring(from, velocity, to, stiffness, damping, mass) {
    const d0 = from - to;
    const w0 = Math.sqrt(stiffness / mass);
    const zeta = damping / (2 * Math.sqrt(stiffness * mass));

    if (zeta >= 1) {
      const b = velocity + w0 * d0;
      return t => {
        const e = Math.exp(-w0 * t);
        return [to + (d0 + b * t) * e, (b - w0 * (d0 + b * t)) * e];
      };
    }

    const wd = w0 * Math.sqrt(1 - zeta * zeta);
    const a = zeta * w0;
    const b = (velocity + a * d0) / wd;
    return t => {
      const e = Math.exp(-a * t);
      const c = Math.cos(wd * t), s = Math.sin(wd * t);
      return [to + e * (d0 * c + b * s), e * ((b * wd - a * d0) * c - (d0 * wd + a * b) * s)];
    };
  }

  class Spring {
    constructor(cfg) {
      this.cfg = Object.assign({ stiffness: 170, damping: 26, mass: 1, precision: 0.08 }, cfg);
      this.value = 0;
      this.target = 0;
      this.velocity = 0;
      this.pending = null;
      this.resting = true;
      this.t = 0;
      this.solve = null;
    }

    get settled() { return this.resting && !this.pending; }

    setParams(p) {
      const c = this.cfg;
      const next = Object.assign({}, c, p);
      if (next.stiffness === c.stiffness && next.damping === c.damping && next.mass === c.mass) return;
      this.cfg = next;
      if (!this.resting) this.retarget(this.target);
    }

    jump(v) {
      this.pending = null;
      this.value = this.target = v;
      this.velocity = 0;
      this.resting = true;
      this.solve = null;
    }

    setTarget(target, delay) {
      if (delay > 0) { this.pending = { target, delay }; return; }
      this.pending = null;
      if (target === this.target && this.resting) return;
      this.retarget(target);
    }

    retarget(target) {
      this.target = target;
      this.t = 0;
      this.resting = false;
      const c = this.cfg;
      this.solve = solveSpring(this.value, this.velocity, target, c.stiffness, c.damping, c.mass);
    }

    /** 推进 dt 秒；返回是否仍在运动或等待启动。 */
    step(dt) {
      if (this.pending) {
        this.pending.delay -= dt;
        if (this.pending.delay > 0) {
          if (this.resting) return true;
        } else {
          const spill = Math.min(dt, -this.pending.delay);
          const t = this.pending.target;
          this.pending = null;
          if (!this.resting) this.advance(dt - spill);
          this.retarget(t);
          dt = spill;
        }
      }
      if (this.resting) return !!this.pending;
      this.advance(dt);

      const p = this.cfg.precision;
      if (Math.abs(this.value - this.target) < p && Math.abs(this.velocity) < p * 4) {
        this.value = this.target;
        this.velocity = 0;
        this.resting = true;
      }
      return !this.resting || !!this.pending;
    }

    advance(dt) {
      if (dt <= 0 || !this.solve) return;
      this.t += Math.min(dt, 0.1);
      const [x, v] = this.solve(this.t);
      this.value = x;
      this.velocity = v;
    }
  }

  manualSpring = new Spring(SPRING_SOFT);

  // ---------------------------------------------------------------- 歌词渲染

  function showEmpty(text) {
    lines.forEach(clearLine);
    lines = [];
    activeIndex = -1;
    styleLine = -999;
    layoutAnchor = -1;
    layoutReady = false;
    track.innerHTML = '';

    viewport.classList.add('hidden');
    emptyEl.textContent = text;
    emptyEl.classList.remove('hidden');
  }

  function buildLines(list, keepPosition) {
    const frag = document.createDocumentFragment();
    const next = [];
    hasTertiary = false;

    list.forEach((l, i) => {
      const node = document.createElement('div');
      node.className = 'line';
      node.dataset.i = i;

      const primary = document.createElement('div');
      primary.className = 'line-primary';

      let syls = null;
      if (l.hasWordByWord === true && Array.isArray(l.primarySyllables) && l.primarySyllables.length) {
        const spans = [];
        for (const s of l.primarySyllables) {
          const text = typeof s.text === 'string' ? s.text : '';
          if (!text) continue;                       // 跳过空片段，避免不可见 span

          // 一个音节可能包含整句（无空格的长句）：拆成可换行的片段，避免撑破屏幕
          const els = [];
          for (const token of tokenize(text)) {
            const el = document.createElement('span');
            el.className = 'syl';
            el.textContent = token.t;
            el.style.setProperty('--p', '0%');
            primary.appendChild(el);
            els.push(el);

            // 换行机会必须放在 span 外面，否则 inline-block 之间无法断行
            if (token.gap === ' ') primary.appendChild(document.createTextNode(' '));
            else if (token.gap === 'wbr') primary.appendChild(document.createElement('wbr'));
          }

          if (els.length) {
            spans.push({
              start: Number(s.startMs) || 0,
              end: Number(s.endMs),
              els,
              w: 0,
              vx: 0,
              g: 0,
              p: null
            });
          }
        }
        if (spans.length) {
          node.classList.add('k');
          syls = spans;
        } else {
          primary.textContent = l.primary;
        }
      } else {
        primary.textContent = l.primary;
      }

      node.appendChild(primary);

      if (l.secondary) {
        const sec = document.createElement('div');
        sec.className = 'line-secondary';
        sec.textContent = l.secondary;
        node.appendChild(sec);
      }

      if (l.tertiary) {
        const ter = document.createElement('div');
        ter.className = 'line-tertiary';
        ter.textContent = l.tertiary;
        node.appendChild(ter);
        hasTertiary = true;
      }

      // 长空档 → 在本行上方插入间奏点（三点呼吸）
      const startMs = Number(l.startMs) || 0;
      const prevLine = next[next.length - 1];
      const prevEnd = prevLine
        ? (prevLine.end === null ? prevLine.start : prevLine.end)
        : 0;
      let gapInfo = null;

      if (startMs - prevEnd >= INTERLUDE_MIN_MS) {
        const dotsEl = document.createElement('div');
        dotsEl.className = 'interlude';
        const dots = [];
        for (let k = 0; k < 3; k++) {
          const dot = document.createElement('i');
          dotsEl.appendChild(dot);
          dots.push(dot);
        }
        node.insertBefore(dotsEl, node.firstChild);
        gapInfo = { start: prevEnd, end: startMs, el: dotsEl, dots, lastP: [null, null, null] };
      }

      frag.appendChild(node);
      next.push({
        start: startMs,
        end: (l.endMs === null || l.endMs === undefined) ? null : Number(l.endMs),
        node, primary, syls, gap: gapInfo,
        h: 0, natural: 0, total: 0, fade: 12,
        front: NaN, fillAll: null,
        o: null, b: null, scale: 1, lastDy: null,
        needsWrite: true,
        spring: new Spring(SPRING_TICK)
      });
    });

    track.innerHTML = '';
    track.appendChild(frag);
    lines = next;

    activeIndex = -1;
    document.body.classList.toggle('has-translit', hasTertiary);

    viewport.classList.remove('hidden');
    emptyEl.classList.add('hidden');

    // 先测量再落位，避免首帧重叠闪烁
    measureLines();
    const a = Math.max(0, lastStarted(nowMs()));
    styleLine = -1;
    applyTiers(a);
    applyLayout(a, 'instant');
    settleUpTo(a);
    seekScroll = false;

    // 字体加载完成后行高会变，重新测量
    if (document.fonts && document.fonts.ready) {
      document.fonts.ready.then(() => {
        if (!lines.length) return;
        measureLines();
        applyLayout(layoutAnchor < 0 ? a : layoutAnchor, 'instant');
      });
    }
  }

  // 把音节文本按空白切词；gap 表示该词后面是空格、强制换行点（wbr）还是不换行。
  // 空格必须作为 span 之外的文本节点，才能成为真正的换行机会。
  function tokenize(text) {
    const parts = text.match(/\s+|\S+/gu);
    if (!parts) return [];

    const out = [];

    for (let i = 0; i < parts.length; i++) {
      const part = parts[i];
      if (/^\s+$/.test(part)) continue;   // 空白作为前一个词的 gap 处理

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

  function measureLines() {
    viewH = Math.max(1, viewport.clientHeight);
    const probe = lines.find(l => l.primary);
    const fs = probe ? (parseFloat(getComputedStyle(probe.primary).fontSize) || 28) : 28;
    gapPx = clamp(Math.round(fs * 0.62), 16, 44);
    const fade = Math.max(2, fs * SWEEP_FADE_EM);

    for (const l of lines) {
      l.h = l.node.offsetHeight;
      l.natural = l.node.offsetTop;
      l.fade = fade;
      l.lastDy = null;
      l.needsWrite = true;

      if (l.syls && l.syls.length) {
        let vx = 0;
        for (const syl of l.syls) {
          let off = 0;
          syl.parts = syl.els.map(el => {
            const w = el.offsetWidth;
            const part = { el, off, w };
            off += w;
            return part;
          });
          syl.w = off;
          syl.vx = vx;
          syl.g = fade;
          const endMs = (syl.end === null || Number.isNaN(syl.end)) ? syl.start : syl.end;
          syl.long = (endMs - syl.start) >= 620;   // 长音：给一点 swell
          const g = fade.toFixed(1) + 'px';
          for (const part of syl.parts) part.el.style.setProperty('--g', g);
          vx += off;
        }
        l.total = vx;
      }
    }

    layoutReady = true;
  }

  /** 以 anchor 为焦点，算出每行应该落在的视口内 y 坐标。 */
  function computeTargets(anchor) {
    const n = lines.length;
    const ys = new Array(n);
    if (anchor < 0 || anchor >= n) return ys;

    ys[anchor] = viewH * ALIGN_RATIO - lines[anchor].h / 2;
    for (let i = anchor + 1; i < n; i++) ys[i] = ys[i - 1] + lines[i - 1].h + gapPx;
    for (let i = anchor - 1; i >= 0; i--) ys[i] = ys[i + 1] - lines[i + 1].h - gapPx;
    return ys;
  }

  /**
   * mode: 'tick'    正常播完一行 → 按 tempo 弹簧 + 阶梯级联
   *       'seek'    跳转/切歌 → 更软的弹簧，整屏一起走
   *       'instant' 立即落位（构建/旋转/resize）
   */
  function applyLayout(anchor, mode) {
    if (!layoutReady || anchor < 0 || !lines.length) return;
    if (reduceMotion) mode = 'instant';

    layoutAnchor = anchor;
    const ys = computeTargets(anchor);
    const params = mode === 'tick' ? SPRING_TICK : mode === 'seek' ? SPRING_SOFT : null;

    // 手动滚动的可用范围：第一条的底边 / 最后一条的顶边，都在焦点线上
    const focusY = viewH * ALIGN_RATIO;
    manualBounds = {
      max: focusY - ys[0] - lines[0].h,
      min: focusY - ys[lines.length - 1]
    };

    let delay = 0;
    let stepDelay = STAGGER;

    for (let i = 0; i < lines.length; i++) {
      const l = lines[i];
      const target = ys[i];
      const near = Math.abs(i - anchor) <= NEAR_RANGE;

      l.needsWrite = true;

      if (mode === 'instant' || !near) {
        l.spring.jump(target);
        continue;
      }

      if (params) l.spring.setParams(params);
      l.spring.setTarget(target, mode === 'tick' ? delay : 0);

      // 级联只累加在「这帧确实在屏幕里」的行上，否则阶梯会被远处行吃掉
      if (mode === 'tick') {
        const top = Math.min(target, l.spring.value);
        if (top + l.h >= 0 && top <= viewH) {
          delay += stepDelay;
          if (i >= anchor) stepDelay *= STAGGER_DECAY;
        }
      }
    }

    stepSprings(0);
  }

  // ---------------------------------------------------------------- 手势滚动

  /** 越界阻尼：拖出边界后越拉越紧，松手回弹 */
  function rubberBand(v) {
    const { min, max } = manualBounds;
    const d = viewH || 600;
    const band = x => (1 - 1 / ((x * RUBBER) / d + 1)) * d;
    if (v > max) return max + band(v - max);
    if (v < min) return min - band(min - v);
    return v;
  }

  const clampManual = v =>
    Math.min(manualBounds.max, Math.max(manualBounds.min, v));

  /** 只刷新焦点附近若干行的位移，避免拖动时每帧写 58 个 transform */
  function dirtyNear(range) {
    const a = layoutAnchor < 0 ? 0 : layoutAnchor;
    const lo = Math.max(0, a - range);
    const hi = Math.min(lines.length - 1, a + range);
    for (let i = lo; i <= hi; i++) lines[i].needsWrite = true;
    // 焦点之外的行（不可见）等拖动结束再统一落位
    for (let i = 0; i < lines.length; i++) if (i < lo || i > hi) lines[i].needsWrite = true;
  }

  function enterManual() {
    manualSince = performance.now();
    if (!manual) {
      manual = true;
      viewport.classList.add('manual');
    }
  }

  function springManualTo(target) {
    manualMode = 'spring';
    manualSpring.jump(manualOffset);
    manualSpring.setTarget(target, 0);
  }

  /** 松手：越界 → 回弹；有速度 → 惯性；否则静止 */
  function releaseManual(v) {
    const clamped = clampManual(manualOffset);
    if (Math.abs(clamped - manualOffset) > 0.5) {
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
      manualOffset += manualV * dt;
      manualV *= Math.pow(DECEL_PER_MS, dt * 1000);

      const clamped = clampManual(manualOffset);
      if (Math.abs(clamped - manualOffset) > 1) {
        manualOffset = rubberBand(manualOffset);
        springManualTo(clamped);
      } else if (Math.abs(manualV) < 30) {
        manualV = 0;
        manualMode = 'idle';
      }
      dirtyNear(NEAR_RANGE);
    } else if (manualMode === 'spring') {
      if (!manualSpring.step(dt)) manualMode = 'idle';
      manualOffset = manualSpring.value;
      dirtyNear(NEAR_RANGE);
    }

    // 停手一段时间后恢复自动跟随（回位动画期间仍接管，避免和自动布局打架）
    if (!manualReturning && manualMode !== 'drag' && tNow - manualSince > RESUME_MS) {
      manualReturning = true;
      manualV = 0;
      springManualTo(0);
      applyLayout(layoutAnchor < 0 ? 0 : layoutAnchor, 'seek');
      dirtyNear(99);
    }

    if (manualReturning && manualMode === 'idle') {
      manualReturning = false;
      manualOffset = 0;
      manual = false;
      viewport.classList.remove('manual');
      dirtyNear(99);
    }
  }

  // ---- 指针 / 滚轮 ----

  function bindScrollGestures() {
    viewport.addEventListener('pointerdown', e => {
      if (!lines.length || e.button > 0) return;
      if (manualMode === 'inertia' || manualMode === 'spring') {
        manualSpring.jump(manualOffset);
        manualMode = 'drag';
        manualV = 0;
      }
      dragState = { id: e.pointerId, y: e.clientY, base: manualOffset, active: false, samples: [] };
    });

    viewport.addEventListener('pointermove', e => {
      if (!dragState || e.pointerId !== dragState.id) return;

      if (!dragState.active) {
        if (Math.abs(e.clientY - dragState.y) < DRAG_THRESHOLD) return;
        dragState.active = true;
        dragState.y = e.clientY;
        dragState.base = manualOffset;
        dragState.samples = [];
        try { viewport.setPointerCapture(e.pointerId); } catch (err) { /* 指针已释放 */ }
        viewport.classList.add('dragging');
        manualMode = 'drag';
        manualV = 0;
      }

      e.preventDefault();
      enterManual();
      manualOffset = rubberBand(dragState.base + (e.clientY - dragState.y));
      dirtyNear(NEAR_RANGE);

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
      if (!lines.length) return;
      e.preventDefault();
      const k = e.deltaMode === 1 ? 40 : e.deltaMode === 2 ? viewH : 1;
      enterManual();
      if (manualMode === 'inertia' || manualMode === 'spring') {
        manualSpring.jump(manualOffset);
      }
      manualMode = 'idle';
      manualV = 0;
      manualOffset = rubberBand(manualOffset - e.deltaY * k);
      dirtyNear(NEAR_RANGE);

      clearTimeout(wheelTimer);
      wheelTimer = setTimeout(() => {
        const clamped = clampManual(manualOffset);
        if (Math.abs(clamped - manualOffset) > 0.5) springManualTo(clamped);
      }, 140);
    }, { passive: false });
  }

  /** 距离分档：透明度 / 缩放 / 模糊。 */
  function applyTiers(anchor) {
    if (anchor < 0) anchor = 0;

    for (let i = 0; i < lines.length; i++) {
      const l = lines[i];
      const d = i < anchor ? anchor - i + 1 : i - anchor;

      const o = d === 0 ? 1
        : d === 1 ? 0.62
        : d === 2 ? 0.42
        : d === 3 ? 0.28
        : d === 4 ? 0.17
        : d === 5 ? 0.09 : 0;
      const s = d === 0 ? 1 : d === 1 ? 0.986 : 0.972;
      // 只给 2~5 档加模糊：再远的行已经不可见，加滤镜纯属浪费
      const b = (reduceMotion || d <= 1 || d > 5) ? 0 : Math.min(BLUR_MAX, 0.6 * (d - 1));

      if (o !== l.o) { l.o = o; l.node.style.setProperty('--o', o); }
      if (b !== l.b) { l.b = b; l.node.style.setProperty('--b', b > 0 ? 'blur(' + b + 'px)' : 'none'); }
      if (s !== l.scale) { l.scale = s; l.needsWrite = true; }

      // 更远的行直接不参与绘制
      const hide = d >= 6;
      if (hide !== l.hidden) { l.hidden = hide; l.node.style.visibility = hide ? 'hidden' : ''; }
    }
  }

  function stepSprings(dt) {
    for (let i = 0; i < lines.length; i++) {
      const l = lines[i];
      const moving = l.spring.settled ? false : l.spring.step(dt);
      if (moving || l.needsWrite) {
        const dy = l.spring.value + manualOffset - l.natural;
        l.lastDy = dy;
        l.node.style.transform =
          'translate3d(0,' + dy.toFixed(2) + 'px,0) scale(' + l.scale + ')';
        l.needsWrite = moving;
      }
    }
  }

  // ---------------------------------------------------------------- 逐字遮罩

  /** 整行的「遮罩前沿」位置（行内累计宽度坐标）。 */
  function sweepFront(l, now) {
    const s = l.syls;
    const n = s.length;
    if (!n) return 0;

    const half = l.fade / 2;

    for (let k = 0; k < n; k++) {
      const syl = s[k];
      // 第一个音节从「软边完全在左侧之外」开始，最后一个到「完全右侧之外」结束
      const from = k === 0 ? -half : syl.vx;
      const to = k === n - 1 ? l.total + half : syl.vx + syl.w;
      if (now < syl.start) return from;

      const end = (syl.end === null || Number.isNaN(syl.end)) ? syl.start : syl.end;
      if (now < end) {
        const span = Math.max(1, end - syl.start);
        return from + ((now - syl.start) / span) * (to - from);
      }
    }
    return l.total + half;
  }

  /**
   * 把「该音节起点处的前沿位置（px，相对音节起点）」写到它的每个 span 上。
   * 直接做减法、不做比例往返，保证同一帧里所有 span 用的是同一个前沿。
   */
  function paintSpan(syl, localPx) {
    if (!syl.parts) return;
    const limit = syl.w + syl.g;
    const px = localPx < -limit ? -limit : localPx > limit ? limit : localPx;

    for (const part of syl.parts) {
      part.el.style.setProperty('--p', (px - part.off).toFixed(2) + 'px');

      // 词级动效：唱到的词轻微上浮；长音在中间位置 swell 一下。
      // 两者都由该 span 自身的进度推导，所以 Seek 后会立刻得到正确状态。
      const prog = part.w > 0 ? (px - part.off) / part.w : (px >= part.off ? 1 : 0);
      const p = prog < 0 ? 0 : prog > 1 ? 1 : prog;

      const rise = p <= 0 ? 0 : p >= 0.3 ? 1 : p / 0.3;
      const swell = syl.long && p > 0 && p < 1 ? Math.sin(Math.PI * p) : 0;

      const tf = rise === 0 && swell === 0
        ? 'none'
        : 'translateY(' + (-0.05 * rise).toFixed(3) + 'em) scale(' + (1 + 0.03 * swell).toFixed(4) + ')';

      if (part.tf !== tf) {
        part.tf = tf;
        part.el.style.transform = tf === 'none' ? '' : tf;
      }
    }
  }

  function paintSweep(l, now) {
    const front = sweepFront(l, now);
    if (front === l.front) return;
    l.front = front;
    l.fillAll = null;
    for (const s of l.syls) paintSpan(s, front - s.vx);
  }

  /** v=1 整行点亮，v=0 整行熄灭。 */
  function setSweepAll(l, v) {
    if (!l.syls) return;
    l.front = NaN;
    l.fillAll = v;
    for (const s of l.syls) paintSpan(s, v > 0 ? s.w + s.g : -s.w - s.g);
  }

  /** 保证 idx 之前的行全部点亮、之后全部熄灭（正常前进时只动一行）。 */
  function settleUpTo(idx) {
    for (let i = 0; i < lines.length; i++) {
      const want = i < idx ? 1 : 0;
      if (lines[i].fillAll !== want) setSweepAll(lines[i], want);
    }
  }

  function clearLine(line) {
    if (line.node && line.node.parentNode) line.node.parentNode.removeChild(line.node);
  }

  function resetView() {
    activeIndex = -1;
    styleLine = -999;
    for (const l of lines) { l.front = NaN; l.fillAll = null; }
    seekScroll = true;
  }

  // ---------------------------------------------------------------- 每帧

  function frame() {
    const tNow = performance.now();
    const dt = lastFrameAt ? Math.min(0.05, Math.max(0, (tNow - lastFrameAt) / 1000)) : 0;
    lastFrameAt = tNow;

    if (!layoutReady) {
      raf = requestAnimationFrame(frame);
      return;
    }

    stepManual(dt, tNow);

    const now = nowMs();
    // 滚动可以略微提前（让长距离位移在换行前铺开），但
    // 高亮 / 层次 / 逐字填充必须严格按当前时间，否则每次换行都会提前 LOOKAHEAD_MS。
    const scrollLine = lastStarted(now + LOOKAHEAD_MS);
    const posLine = lastStarted(now);
    const anchor = scrollLine >= 0 ? scrollLine : 0;
    const gap = posLine >= 0 && lines[posLine].end !== null && now >= lines[posLine].end;
    const idx = gap ? -1 : posLine;

    if (manual) {
      // 用户正在接管滚动：停止自动布局，但高亮仍跟随当前播放位置
      seekScroll = false;
    } else if (anchor !== layoutAnchor) {
      const far = layoutAnchor < 0 || Math.abs(anchor - layoutAnchor) > 2;
      const seek = seekScroll || far;
      applyLayout(anchor, seek ? 'seek' : 'tick');
      if (seek) styleLine = -999;      // 跳转/跨行太远：层次与填充整屏重算
      seekScroll = false;
    } else if (seekScroll) {
      applyLayout(anchor, 'instant');
      styleLine = -999;
      seekScroll = false;
    }

    // 层次与「已播完」状态只由真实位置驱动（与滚动解耦）；
    // 空档期间当前行已经唱完，要把它补成整行点亮。
    if (posLine !== styleLine) {
      styleLine = posLine;
      applyTiers(posLine >= 0 ? posLine : 0);
      settleUpTo(gap ? posLine + 1 : posLine);
    }

    if (idx !== activeIndex) {
      if (activeIndex >= 0 && lines[activeIndex]) lines[activeIndex].node.classList.remove('active');
      activeIndex = idx;
      if (idx >= 0) lines[idx].node.classList.add('active');
    }

    stepSprings(dt);
    if (idx >= 0 && lines[idx].syls) paintSweep(lines[idx], now);
    paintInterludes(now, posLine);

    raf = requestAnimationFrame(frame);
  }

  // ---------------------------------------------------------------- 间奏点

  let lastGapLine = -1;

  function paintInterludes(now, posLine) {
    let active = -1;
    const cand = posLine < 0 ? 0 : posLine + 1;

    for (const i of [cand, cand - 1]) {
      const l = lines[i];
      if (l && l.gap && now >= l.gap.start && now < l.gap.end) { active = i; break; }
    }

    if (active !== lastGapLine) {
      const prev = lastGapLine >= 0 ? lines[lastGapLine] : null;
      if (prev && prev.gap) {
        prev.gap.el.classList.remove('on');
        for (const dot of prev.gap.dots) {
          dot.style.opacity = '';
          dot.style.transform = '';
        }
        prev.gap.lastP = [null, null, null];
      }
      lastGapLine = active;
      if (active >= 0) lines[active].gap.el.classList.add('on');
    }

    if (active < 0) return;

    const g = lines[active].gap;
    // 相位由「当前时间 − 空档起点」推导：Seek 后自动从目标位置重新开始
    const t = (now - g.start) / 1000;

    for (let k = 0; k < 3; k++) {
      const p = 0.5 + 0.5 * Math.sin((t * 2.4 - k * 0.42) * Math.PI);
      if (g.lastP[k] !== null && Math.abs(p - g.lastP[k]) < 0.01) continue;
      g.lastP[k] = p;
      const dot = g.dots[k];
      dot.style.opacity = (0.18 + 0.82 * p).toFixed(3);
      dot.style.transform = 'scale(' + (0.72 + 0.5 * p).toFixed(3) + ')';
    }
  }

  // 最后一个 start <= now 的行（可能已结束；用于推导“已播完”的行）
  function lastStarted(now) {
    let lo = 0, hi = lines.length - 1, idx = -1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      if (now >= lines[mid].start) { idx = mid; lo = mid + 1; }
      else hi = mid - 1;
    }
    return idx;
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
      if (!lines.length) return;
      measureLines();
      applyLayout(layoutAnchor < 0 ? Math.max(0, activeIndex) : layoutAnchor, 'instant');
    }, 60);
  });

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) return;

    // 后台期间 rAF 暂停会让本地时钟累积偏差，回来时标记重新校准，
    // 并立即拉取一次权威状态，缩短偏差窗口。
    needRecalibrate = true;
    seekScroll = activeIndex >= 0;
    if (lines.length) {
      measureLines();
      applyLayout(layoutAnchor < 0 ? 0 : layoutAnchor, 'instant');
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
      if (probeHistory.length === probeRows.length) return;
      probeRows.length = 0;
      for (const p of probeHistory) {
        probeRows.push({
          t: p.t.toFixed(2), wall: stamp(), rtt: p.rtt,
          owd: probeRttMs === null ? null : probeRttMs / 2,
          serverPos: null, isPlaying: null
        });
      }
    }

    function lineInfo() {
      const i = activeIndex;
      if (i < 0 || !lines[i]) return { i: -1, start: '', end: '', remain: '' };
      const l = lines[i];
      const end = (l.end === null || l.end === undefined) ? '' : l.end;
      return { i: i, start: l.start, end: end, remain: end === '' ? '' : (end - nowMs()).toFixed(1) };
    }

    function beforePos() {
      return { cur: nowMs(), playing: playing, perf: performance.now() };
    }

    function afterPos(msg, d, pre) {
      if (!pre) return;

      const wall = Date.now();
      const atUnix = Number(d.atUnixMs) || 0;
      const serverPos = Number(d.positionMs) || 0;
      const skew = wall - (atUnix || wall);
      // 生产代码实际采用的到达延迟补偿（learning 完成前为旧的兜底逻辑）
      const compensated = serverClockOffset !== null ? 1 : 0;
      if (compensated) syncedHits++; else syncedMisses++;

      const latency = clockLatencyMs;
      const target = serverPos + latency;
      const diff = target - pre.cur;
      const step = nowMs() - pre.cur;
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
        rtt: probeRttMs, owd: probeRttMs === null ? null : probeRttMs / 2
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
      const before = pre ? pre.cur : nowMs();
      const serverPos = Number(d.positionMs);
      const li = lineInfo();
      anchorRows.push({
        kind: full ? 'anchor-full' : 'anchor', t: secs(), wall: stamp(),
        seq: msg.seq === undefined ? '' : msg.seq,
        serverPos: serverPos, atUnix: Number(d.positionAtUnixMs) || 0,
        isPlaying: d.isPlaying ? 1 : 0,
        localBefore: before, target: serverPos, diff: serverPos - before,
        step: nowMs() - before,
        skew: '', latency: '', synced: '',
        lineIdx: li.i, lineStart: li.start, lineEnd: li.end, remain: li.remain,
        rtt: probeRttMs, owd: probeRttMs === null ? null : probeRttMs / 2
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
      const owdMs = probeRttMs === null ? null : probeRttMs / 2;
      const span = posRows.length ? Number(posRows[posRows.length - 1].t) - Number(posRows[0].t) : 0;

      // 时钟偏移估计：skew 的中位数减去单向时延
      const medianSkew = skewWindow.length ? percentile(skewWindow, 0.5) : null;
      const clockOffset = serverClockOffset;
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
        clockOffsetSource: probeOffset !== null ? 'roundtrip(minRTT)' : 'skewP10(fallback)',
        probeBestRttMs: probeBestRtt,
        trimMs: trimMs,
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
          trimLabel.textContent = '歌词偏移: ' + (trimMs > 0 ? '+' : '') + trimMs + ' ms' +
            (trimMs > 0 ? ' (提前)' : trimMs < 0 ? ' (延后)' : '');
        };
        renderTrim();

        const trimBtn = (label, delta) => {
          const b = document.createElement('button');
          b.textContent = label;
          b.style.cssText = 'cursor:pointer;border:1px solid rgba(255,255,255,.2);background:transparent;' +
            'color:#EDE7DC;border-radius:8px;padding:5px 9px;font:600 11px/1 ui-monospace,monospace';
          b.addEventListener('click', () => {
            setTrimMs(trimMs + delta);
            renderTrim();
          });
          return b;
        };

        trimBar.appendChild(trimLabel);
        trimBar.appendChild(trimBtn('-50', -50));
        trimBar.appendChild(trimBtn('-10', -10));
        trimBar.appendChild(trimBtn('+10', 10));
        trimBar.appendChild(trimBtn('+50', 50));
        trimBar.appendChild(trimBtn('复位', -trimMs));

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
        probeRttMs: probeRttMs, probeBestRtt: probeBestRtt, serverClockOffset: serverClockOffset,
        source: probeOffset !== null ? 'roundtrip' : 'skewP10', latencyMs: clockLatencyMs, trimMs: trimMs
      }),
      setTrim: setTrimMs,
      ui: () => {
        const t = nowMs();
        return {
          manual: manual, mode: manualMode, offset: Math.round(manualOffset),
          bounds: { min: Math.round(manualBounds.min), max: Math.round(manualBounds.max) },
          gapLine: lastGapLine, now: Math.round(t), posLine: lastStarted(t),
          gaps: lines.filter(l => l.gap).map(l => ({ start: l.gap.start, end: l.gap.end }))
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
