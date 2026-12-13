
import { PlaybackClock } from './clock.js';
import { LyricsRenderer } from './renderer.js';
import { ScrollGesture } from './gesture.js';
import { AmbientPalette } from './ambient.js';
import { AppUi } from './ui.js';
import { createDiagnostics } from './diag.js';

(() => {
  const $ = id => document.getElementById(id);

  const viewport = $('viewport');
  const track = $('track');
  const stage = $('stage');
  const emptyEl = $('empty');

  // ---------------------------------------------------------------- 状态

  let ws = null;
  let lyricsKey = '';
  let lastLyricsJson = '';
  let hasTertiary = false;
  let raf = 0;
  let reconnectTimer = 0;
  let reconnectDelay = 2000;



  // 时钟需要回调视图：seek → 请求重定位；结构性变化 → 刷新状态栏
  const clock = new PlaybackClock({
    onSeek: () => renderer.requestSeekLayout(),
    onChange: () => ui.updateStatus()
  });

  // 渲染层（只有它碰歌词 DOM；时间由 clock 传入）
  const renderer = new LyricsRenderer({ viewport, track, stage, emptyEl });
  const gesture = new ScrollGesture({ viewport, renderer });
  const ambient = new AmbientPalette({ haze: document.querySelector('.haze') });
  const ui = new AppUi({ clock, renderer, ambient });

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
    ui.setConn('connecting', '连接中…');

    ws.onopen = () => {
      reconnectDelay = 2000;
      ui.setConn('on', '已连接');
      ui.updateStatus();

      // 到达延迟补偿需要知道单向时延量级：连上后立刻探测一次，之后每 20s 一次
      clock.startProbing(20000);
    };

    ws.onclose = e => {
      clock.stopProbing();
      clock.setPlaying(false);
      ui.setConn('off', '已断开 (' + e.code + ')');
      // 1006 通常是握手 401（设备被撤销/凭证过期）；先确认授权状态，再决定重连还是配对。
      verifyAuth().then(state => {
        if (state === 'unauthorized') ui.showPair(true);
        else scheduleReconnect();
      });
    };

    ws.onerror = () => { ui.setConn('off', '连接失败'); };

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
          ui.updateCover(d.id);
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
        ui.setConn('off', '需要配对后才能访问');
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
      ui.setConn('off', '请输入 8 位配对码');
      ui.showPair(true);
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
        ui.setConn('off', '尝试过于频繁，请稍后再试' + wait);
        ui.showPair(true);
        return;
      }

      if (!r.ok) {
        ui.setConn('off', '配对失败：配对码错误、已过期或已被使用');
        ui.showPair(true);
        return;
      }

      ui.showPair(false);
      connect();
    } catch {
      ui.setConn('off', '配对请求失败');
      ui.showPair(true);
    } finally {
      button.disabled = false;
    }
  }

  async function start() {
    ui.showPair(false);
    const state = await verifyAuth();
    if (state === 'ok') connect();
    else if (state === 'unauthorized') ui.showPair(true);
    else {
      ui.setConn('off', '无法连接电脑，请确认插件已启用');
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

    ui.renderSong(d);
    if (full && d.lyrics) renderLyrics(d.lyrics);
    if (full) ui.updateCover(d.cover ? d.cover.id : null);

    // 位置锚点、到达延迟补偿、seek 判定都属于时钟的职责
    clock.onSnapshot(d, full);
  }

  // ---------------------------------------------------------------- 歌曲 / 封面

  // ---------------------------------------------------------------- 歌词渲染

  function renderLyrics(payload) {
    if (!payload) return;

    const json = JSON.stringify(payload);
    if (json === lastLyricsJson) return;
    lastLyricsJson = json;

    lyricsKey = payload.songKey || '';

    ui.setStale(payload.matchesCurrentSong === false);

    const state = payload.state;         // 0 None, 1 Loading, 2 NotFound, 3 Ready
    const list = Array.isArray(payload.lines) ? payload.lines : [];

    if (state === 0) { renderer.setEmpty('等待播放'); return; }
    if (state === 1 && list.length === 0) { renderer.setEmpty('歌词加载中'); return; }
    if (state === 2 || (state === 3 && list.length === 0)) { renderer.setEmpty('未找到歌词'); return; }

    // setLines 内部会在测量之前应用 has-translit（它影响行高）
    hasTertiary = renderer.setLines(list, clock.nowMs());
    ui.updateStatus();
  }

  // ---------------------------------------------------------------- 行内测量 / 版式 / 弹簧
  //
  // 运动模型参考 Ruytha/lyric-player（AGPL-3.0，仅借鉴思路，代码为独立实现）：
  //  - 每行一个解析式阻尼弹簧（闭式解，与帧率无关），焦点切换时按 45ms 阶梯级联
  //  - 行层次按「距焦点行距」连续推导 opacity / scale / blur
  //  - 逐字遮罩用「单条连续前沿」扫描整行，软边跨过词与词的间隙
  //
  // 播放时间仍完全由 LyricCast 的 PlaybackClock 提供，这里只消费 nowMs()。

  let lastFrameAt = 0;


  // ---------------------------------------------------------------- 歌词渲染




  /** 以 anchor 为焦点，算出每行应该落在的视口内 y 坐标。 */

  /**
   * mode: 'tick'    正常播完一行 → 按 tempo 弹簧 + 阶梯级联
   *       'seek'    跳转/切歌 → 更软的弹簧，整屏一起走
   *       'instant' 立即落位（构建/旋转/resize）
   */

  // ---------------------------------------------------------------- 每帧

  // 只负责「推进手势 + 把播放位置交给渲染层」。时间来自 PlaybackClock。
  function frame() {
    const tNow = performance.now();
    const dt = lastFrameAt ? Math.min(0.05, Math.max(0, (tNow - lastFrameAt) / 1000)) : 0;
    lastFrameAt = tNow;

    gesture.step(dt, tNow);
    renderer.update(dt, clock.nowMs());

    raf = requestAnimationFrame(frame);
  }


  // ---------------------------------------------------------------- 交互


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
  const diag = createDiagnostics({ clock, renderer, gesture });

  // ---------------------------------------------------------------- 启动

  start();
  cancelAnimationFrame(raf);
  frame();
})();
