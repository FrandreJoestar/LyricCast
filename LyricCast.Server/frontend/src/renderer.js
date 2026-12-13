// 歌词渲染层：只负责「把当前播放位置画出来」。
//
// 约束（docs/Split.md 第四节）：
// - **不持有任何时间权威**：`update(dt, now)` 的 `now` 由 PlaybackClock 传入；
// - 不读 Date.now()/performance.now() 决定播放位置（仅用于 DOM 测量）；
// - 不碰网络、不碰认证。
//
// 运动模型（参考 Ruytha/lyric-player 的思路，独立实现）：
// - 每行一个解析式阻尼弹簧，焦点切换时 45ms 阶梯级联；
// - 层次按「距焦点行距」推导 opacity / scale / blur；
// - 逐字遮罩用「单条连续前沿」扫描整行，软边跨过词与词的间隙。

import { Spring } from './spring.js';
import { prepareLines } from './lyrics-data.js';

const ALIGN_RATIO = 0.38;      // 焦点行中心落在视口 38% 处
const STAGGER = 0.045;         // 级联：相邻行之间的延迟（秒）
const STAGGER_DECAY = 0.9;     // 焦点以下级联加速
const LOOKAHEAD_MS = 80;       // 滚动略微提前（仅用于滚动锚点，不用于高亮）
const SWEEP_FADE_EM = 0.55;    // 遮罩软边宽度（以主字号 em 计）
const BLUR_MAX = 3;            // 最远行的模糊上限（px）
const NEAR_RANGE = 9;          // 只有焦点附近的行跑弹簧动画
const TIER_HYST = 0.25;        // 手动滚动时「视觉焦点行」切换的迟滞（以行距为单位）

const SPRING_TICK = { stiffness: 170, damping: 26, mass: 1 };
const SPRING_SOFT = { stiffness: 90, damping: 15, mass: 0.9 };

export class LyricsRenderer {
  /**
   * @param {object} dom
   * @param {HTMLElement} dom.viewport 裁剪容器（决定锚点高度）
   * @param {HTMLElement} dom.track    行容器
   * @param {HTMLElement} dom.stage    外层（stale 样式）
   * @param {HTMLElement} dom.emptyEl  空态提示
   */
  constructor({ viewport, track, stage, emptyEl }) {
    this.viewport = viewport;
    this.track = track;
    this.stage = stage;
    this.emptyEl = emptyEl;

    this.lines = [];
    this.activeIndex = -1;

    this.layoutAnchor = -1;
    this.styleLine = -999;       // 上一次应用「已播完」填充的行
    this.tierAnchor = -999;      // 上一次应用层次（透明度/模糊/隐藏）的行
    this.layoutReady = false;
    this.gapPx = 24;
    this.pitch = 80;             // 平均行距（行高 + 行间隙），迟滞判定用
    this.viewH = 0;

    this.gapLine = -1;           // 当前正在播放的间奏点所在行

    this.manualOffset = 0;       // 用户滚动位移（叠加在每行 transform 上）
    this.tierVisLine = -1;       // 手动滚动时上一次的视觉焦点行（用于迟滞）
    this.scrollDirty = false;    // 位移变化标记：整轨所有行都要重写 transform
    this.manualBounds = { min: 0, max: 0 };
    this.userScrolling = false;  // 用户接管滚动时暂停自动布局
    this.seekPending = false;    // 下一帧强制重排

    this.reduceMotion = window.matchMedia
      ? window.matchMedia('(prefers-reduced-motion: reduce)').matches
      : false;

    // 行高可能在首帧之后才稳定（字体加载、译文换行、音译开关），
    // 一旦内容高度变化就重新测量并立即落位，否则 ys 会基于旧高度而错位。
    this._relayoutQueued = false;
    if (typeof ResizeObserver !== 'undefined') {
      this._resizeObserver = new ResizeObserver(() => {
        if (!this.lines.length || this._relayoutQueued) return;
        this._relayoutQueued = true;
        requestAnimationFrame(() => {
          this._relayoutQueued = false;
          if (!this.lines.length) return;
          this.measure();
          this.relayout('instant');
        });
      });
      this._resizeObserver.observe(this.track);
    }
  }

  // ---------------------------------------------------------------- 对外状态

  get lineCount() { return this.lines.length; }
  get hasActiveLine() { return this.activeIndex >= 0; }
  get scrollOffset() { return this.manualOffset; }
  get bounds() { return this.manualBounds; }

  /** 当前行索引（-1 = 空档/未开始） */
  get currentLine() { return this.activeIndex; }

  /** 当前滚动锚点所在的行 */
  get anchorLine() { return this.layoutAnchor; }

  /** 某一行的起止时间（诊断用；不返回 DOM 引用） */
  lineMeta(index) {
    const l = this.lines[index];
    return l ? { start: l.start, end: l.end } : null;
  }

  /** 所有间奏区间（诊断用） */
  get gaps() {
    return this.lines.filter(l => l.gap).map(l => ({ start: l.gap.start, end: l.gap.end }));
  }

  /** 最后一个 start <= now 的行（-1 表示还没到第一行） */
  lineAt(now) {
    const lines = this.lines;
    let lo = 0;
    let hi = lines.length - 1;
    let idx = -1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      if (now >= lines[mid].start) { idx = mid; lo = mid + 1; }
      else hi = mid - 1;
    }
    return idx;
  }

  // ---------------------------------------------------------------- 内容

  /** 空态：清空歌词并显示提示 */
  setEmpty(text) {
    for (const l of this.lines) this._removeLine(l);
    this.lines = [];
    this.activeIndex = -1;
    this.styleLine = -999;
    this.tierAnchor = -999;
    this.tierVisLine = -1;
    this.scrollDirty = false;
    this.layoutAnchor = -1;
    this.layoutReady = false;
    this.track.innerHTML = '';

    this.viewport.classList.add('hidden');
    this.emptyEl.textContent = text;
    this.emptyEl.classList.remove('hidden');
  }

  /**
   * 用服务端的歌词行重建 DOM。
   * @param {Array} list `LyricsDto.lines`
   * @param {number} nowMs 当前播放位置（由 PlaybackClock 传入，用于首帧落位）
   * @returns {boolean} 是否包含音译行（调用方据此切换 body 上的开关）
   */
  setLines(list, nowMs) {
    // 数据准备（空值兜底 / 切词 / 间奏区间）在 lyrics-data.js 里完成，
    // 这里只负责把结构变成 DOM。
    const prepared = prepareLines(list);

    const frag = document.createDocumentFragment();
    const next = [];

    for (const p of prepared.lines) {
      const node = document.createElement('div');
      node.className = 'line';
      node.dataset.i = p.index;

      const primary = document.createElement('div');
      primary.className = 'line-primary';

      let syls = null;
      if (p.wordByWord) {
        const spans = [];
        for (const s of p.syllables) {
          const els = [];
          for (const token of s.tokens) {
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
            spans.push({ start: s.start, end: s.end, els, w: 0, vx: 0, g: 0, p: null });
          }
        }

        if (spans.length) {
          node.classList.add('k');
          syls = spans;
        } else {
          primary.textContent = p.primary;
        }
      } else {
        primary.textContent = p.primary;
      }

      node.appendChild(primary);

      if (p.secondary) {
        const sec = document.createElement('div');
        sec.className = 'line-secondary';
        sec.textContent = p.secondary;
        node.appendChild(sec);
      }

      if (p.tertiary) {
        const ter = document.createElement('div');
        ter.className = 'line-tertiary';
        ter.textContent = p.tertiary;
        node.appendChild(ter);
      }

      // 间奏点（三颗呼吸点），属于本行的 DOM，使行高/层次/模糊自动生效
      let gapInfo = null;
      if (p.gap) {
        const dotsEl = document.createElement('div');
        dotsEl.className = 'interlude';
        const dots = [];
        for (let k = 0; k < 3; k++) {
          const dot = document.createElement('i');
          dotsEl.appendChild(dot);
          dots.push(dot);
        }
        node.insertBefore(dotsEl, node.firstChild);
        gapInfo = { start: p.gap.start, end: p.gap.end, el: dotsEl, dots, lastP: [null, null, null] };
      }

      frag.appendChild(node);
      next.push({
        start: p.start,
        end: p.end,
        node, primary, syls, gap: gapInfo,
        h: 0, natural: 0, total: 0, fade: 12,
        front: NaN, fillAll: null,
        o: null, b: null, scale: 1, lastDy: null,
        needsWrite: true,
        spring: new Spring(SPRING_TICK)
      });
    }

    this.track.innerHTML = '';
    this.track.appendChild(frag);
    this.lines = next;

    this.activeIndex = -1;
    this.gapLine = -1;

    this.viewport.classList.remove('hidden');
    this.emptyEl.classList.add('hidden');

    // 音译开关会影响 .line-tertiary 的 display，进而影响行高：
    // 必须在测量之前应用，否则 ys 会基于错误的高度。
    document.body.classList.toggle('has-translit', prepared.hasTertiary);

    // 先测量再落位，避免首帧重叠闪烁
    this.measure();
    const a = Math.max(0, this.lineAt(nowMs));
    this.styleLine = -1;
    this.tierAnchor = a;
    this.tierVisLine = -1;
    this.applyTiers(a);
    this.applyLayout(a, 'instant');
    this.settleUpTo(a);
    this.seekPending = false;

    // 字体加载完成后行高会变，重新测量
    if (document.fonts && document.fonts.ready) {
      document.fonts.ready.then(() => {
        if (!this.lines.length) return;
        this.measure();
        this.applyLayout(this.layoutAnchor < 0 ? a : this.layoutAnchor, 'instant');
      });
    }

    return prepared.hasTertiary;
  }

  /** 切歌时清空逐字进度（DOM 会在 setLines/setEmpty 时重建） */
  reset() {
    this.activeIndex = -1;
    this.styleLine = -999;
    this.tierAnchor = -999;
    this.tierVisLine = -1;
    for (const l of this.lines) { l.front = NaN; l.fillAll = null; }
    this.requestSeekLayout();
  }

  // ---------------------------------------------------------------- 排版

  /** 重新测量行高与音节几何（resize / 字体加载后调用） */
  measure() {
    this.viewH = Math.max(1, this.viewport.clientHeight);

    const probe = this.lines.find(l => l.primary);
    const fs = probe ? (parseFloat(getComputedStyle(probe.primary).fontSize) || 28) : 28;
    this.gapPx = Math.min(44, Math.max(16, Math.round(fs * 0.62)));
    const fade = Math.max(2, fs * SWEEP_FADE_EM);

    for (const l of this.lines) {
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

    // 平均行距（行高差别很大，用均值足够）
    let sum = 0;
    let cnt = 0;
    for (const l of this.lines) {
      if (l.h > 0) { sum += l.h; cnt++; }
    }
    this.pitch = Math.max(24, (cnt ? sum / cnt : 28) + this.gapPx);

    this.layoutReady = true;
  }

  /** 用当前锚点重新落位 */
  relayout(mode = 'instant') {
    if (!this.layoutReady) return;
    this.applyLayout(this.layoutAnchor < 0 ? 0 : this.layoutAnchor, mode);
  }

  /** 下一帧强制重排（切歌 / Seek / 从后台恢复） */
  requestSeekLayout() {
    this.seekPending = true;
  }

  /** 用户接管滚动时暂停自动布局 */
  setUserScrolling(value) {
    this.userScrolling = !!value;
  }

  /** 用户滚动位移（px）。正值把内容整体下移（露出更早的歌词）。 */
  setScrollOffset(px) {
    if (px === this.manualOffset) return;
    this.manualOffset = px;
    // 位移会改变**每一行**的 transform（不只是焦点附近的行）。
    // 只标记附近行会让远处行留在原地，滑过去看到的就是「旧的/空白」歌词。
    this.scrollDirty = true;
  }

  /** 某一行当前实际所在的中心 y（含弹簧位移与手动滚动位移） */
  _visualCenter(l) {
    return l.spring.value + this.manualOffset + l.h / 2;
  }

  /**
   * 层次（透明度 / 模糊 / 是否绘制）应参照的行：
   * 平时就是播放行；用户手动滚动后是「视觉焦点行」（屏幕上最靠近焦点线的那行），
   * 否则滚到远处的歌词会因为 d>=6 被隐藏、d>=2 被模糊，看起来就是「没加载出来」。
   */
  _tierLine(base) {
    if (!this.manualOffset || !this.lines.length) {
      this.tierVisLine = -1;
      return base;
    }

    const focusY = this.viewH * ALIGN_RATIO;
    let best = base;
    let bestD = Infinity;
    for (let i = 0; i < this.lines.length; i++) {
      const d = Math.abs(this._visualCenter(this.lines[i]) - focusY);
      if (d < bestD) { bestD = d; best = i; }
    }

    // 迟滞：当前焦点行仍然「够近」就不切，避免在相邻两行之间来回跳
    const prev = this.tierVisLine;
    if (prev >= 0 && prev < this.lines.length) {
      const prevD = Math.abs(this._visualCenter(this.lines[prev]) - focusY);
      if (prevD <= bestD + this.pitch * TIER_HYST) best = prev;
    }
    this.tierVisLine = best;
    return best;
  }

  /** 以 anchor 为焦点，算出每行应该落在的视口内 y 坐标 */
  computeTargets(anchor) {
    const lines = this.lines;
    const n = lines.length;
    const ys = new Array(n);
    if (anchor < 0 || anchor >= n) return ys;

    // ys = 每行的「顶边」；相邻行的间距固定为 gapPx。
    // 注意：向上推导时要用**当前行**的高度（ys[i+1] = ys[i] + h[i] + gap），
    // 用成 lines[i+1].h 会在相邻行高度不同时（译文换行等）累积错误间距。
    ys[anchor] = this.viewH * ALIGN_RATIO - lines[anchor].h / 2;
    for (let i = anchor + 1; i < n; i++) ys[i] = ys[i - 1] + lines[i - 1].h + this.gapPx;
    for (let i = anchor - 1; i >= 0; i--) ys[i] = ys[i + 1] - lines[i].h - this.gapPx;
    return ys;
  }

  /**
   * mode: 'tick'    正常播完一行 → tempo 弹簧 + 阶梯级联
   *       'seek'    跳转/切歌 → 更软的弹簧，整屏一起走
   *       'instant' 立即落位（构建/旋转/resize）
   */
  applyLayout(anchor, mode) {
    if (!this.layoutReady || anchor < 0 || !this.lines.length) return;
    if (this.reduceMotion) mode = 'instant';

    this.layoutAnchor = anchor;
    const ys = this.computeTargets(anchor);
    const params = mode === 'tick' ? SPRING_TICK : mode === 'seek' ? SPRING_SOFT : null;

    // 手动滚动的可用范围：第一条的底边 / 最后一条的顶边，都在焦点线上
    const focusY = this.viewH * ALIGN_RATIO;
    this.manualBounds = {
      max: focusY - ys[0] - this.lines[0].h,
      min: focusY - ys[this.lines.length - 1]
    };

    let delay = 0;
    let stepDelay = STAGGER;

    for (let i = 0; i < this.lines.length; i++) {
      const l = this.lines[i];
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
        if (top + l.h >= 0 && top <= this.viewH) {
          delay += stepDelay;
          if (i >= anchor) stepDelay *= STAGGER_DECAY;
        }
      }
    }

    this.stepSprings(0);
  }

  /** 距离分档：透明度 / 缩放 / 模糊 */
  applyTiers(anchor) {
    if (anchor < 0) anchor = 0;

    for (let i = 0; i < this.lines.length; i++) {
      const l = this.lines[i];
      const d = i < anchor ? anchor - i + 1 : i - anchor;

      const o = d === 0 ? 1
        : d === 1 ? 0.62
          : d === 2 ? 0.42
            : d === 3 ? 0.28
              : d === 4 ? 0.17
                : d === 5 ? 0.09 : 0;
      const s = d === 0 ? 1 : d === 1 ? 0.986 : 0.972;
      // 只给 2~5 档加模糊：再远的行已经不可见，加滤镜纯属浪费
      const b = (this.reduceMotion || d <= 1 || d > 5) ? 0 : Math.min(BLUR_MAX, 0.6 * (d - 1));

      if (o !== l.o) { l.o = o; l.node.style.setProperty('--o', o); }
      if (b !== l.b) { l.b = b; l.node.style.setProperty('--b', b > 0 ? 'blur(' + b + 'px)' : 'none'); }
      if (s !== l.scale) { l.scale = s; l.needsWrite = true; }

      // 更远的行直接不参与绘制
      const hide = d >= 6;
      if (hide !== l.hidden) { l.hidden = hide; l.node.style.visibility = hide ? 'hidden' : ''; }
    }
  }

  stepSprings(dt) {
    const all = this.scrollDirty;      // 手动滚动：整轨一起位移，远处行也必须重写
    this.scrollDirty = false;
    for (let i = 0; i < this.lines.length; i++) {
      const l = this.lines[i];
      const moving = l.spring.settled ? false : l.spring.step(dt);
      if (moving || all || l.needsWrite) {
        const dy = l.spring.value + this.manualOffset - l.natural;
        l.lastDy = dy;
        l.node.style.transform =
          'translate3d(0,' + dy.toFixed(2) + 'px,0) scale(' + l.scale + ')';
        l.needsWrite = moving;
      }
    }
  }

  // ---------------------------------------------------------------- 逐字遮罩

  /** 整行的「遮罩前沿」位置（行内累计宽度坐标） */
  sweepFront(l, now) {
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
  paintSpan(syl, localPx) {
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

  paintSweep(l, now) {
    const front = this.sweepFront(l, now);
    if (front === l.front) return;
    l.front = front;
    l.fillAll = null;
    for (const s of l.syls) this.paintSpan(s, front - s.vx);
  }

  /** v=1 整行点亮，v=0 整行熄灭 */
  setSweepAll(l, v) {
    if (!l.syls) return;
    l.front = NaN;
    l.fillAll = v;
    for (const s of l.syls) this.paintSpan(s, v > 0 ? s.w + s.g : -s.w - s.g);
  }

  /** 保证 idx 之前的行全部点亮、之后全部熄灭（正常前进时只动一行） */
  settleUpTo(idx) {
    for (let i = 0; i < this.lines.length; i++) {
      const want = i < idx ? 1 : 0;
      if (this.lines[i].fillAll !== want) this.setSweepAll(this.lines[i], want);
    }
  }

  _removeLine(line) {
    if (line.node && line.node.parentNode) line.node.parentNode.removeChild(line.node);
  }

  // ---------------------------------------------------------------- 间奏点

  paintInterludes(now, posLine) {
    const lines = this.lines;
    let active = -1;
    const cand = posLine < 0 ? 0 : posLine + 1;

    for (const i of [cand, cand - 1]) {
      const l = lines[i];
      if (l && l.gap && now >= l.gap.start && now < l.gap.end) { active = i; break; }
    }

    if (active !== this.gapLine) {
      const prev = this.gapLine >= 0 ? lines[this.gapLine] : null;
      if (prev && prev.gap) {
        prev.gap.el.classList.remove('on');
        for (const dot of prev.gap.dots) {
          dot.style.opacity = '';
          dot.style.transform = '';
        }
        prev.gap.lastP = [null, null, null];
      }
      this.gapLine = active;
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

  // ---------------------------------------------------------------- 每帧

  /**
   * @param {number} dt  距上一帧的秒数（已钳制）
   * @param {number} now 当前播放位置（毫秒，来自 PlaybackClock）
   */
  update(dt, now) {
    if (!this.layoutReady) return;

    const lines = this.lines;
    // 滚动可以略微提前（让长距离位移在换行前铺开），但
    // 高亮 / 层次 / 逐字填充必须严格按当前时间，否则每次换行都会提前 LOOKAHEAD_MS。
    const scrollLine = this.lineAt(now + LOOKAHEAD_MS);
    const posLine = this.lineAt(now);
    const anchor = scrollLine >= 0 ? scrollLine : 0;
    const gap = posLine >= 0 && lines[posLine].end !== null && now >= lines[posLine].end;
    const idx = gap ? -1 : posLine;

    if (this.userScrolling) {
      // 用户正在接管滚动：停止自动布局，但高亮仍跟随当前播放位置
      this.seekPending = false;
    } else if (anchor !== this.layoutAnchor) {
      const far = this.layoutAnchor < 0 || Math.abs(anchor - this.layoutAnchor) > 2;
      const seek = this.seekPending || far;
      this.applyLayout(anchor, seek ? 'seek' : 'tick');
      if (seek) { this.styleLine = -999; this.tierAnchor = -999; }  // 跳转/跨行太远：层次与填充整屏重算
      this.seekPending = false;
    } else if (this.seekPending) {
      this.applyLayout(anchor, 'instant');
      this.styleLine = -999;
      this.tierAnchor = -999;
      this.seekPending = false;
    }

    // 「已播完」填充只由真实位置驱动（与滚动解耦）；
    // 空档期间当前行已经唱完，要把它补成整行点亮。
    if (posLine !== this.styleLine) {
      this.styleLine = posLine;
      this.settleUpTo(gap ? posLine + 1 : posLine);
    }

    // 层次跟着「视觉焦点」走：正常播放 = 播放行，手动滚动后 = 屏幕上正中的行。
    const tierLine = this._tierLine(posLine >= 0 ? posLine : 0);
    if (tierLine !== this.tierAnchor) {
      this.tierAnchor = tierLine;
      this.applyTiers(tierLine);
    }

    if (idx !== this.activeIndex) {
      if (this.activeIndex >= 0 && lines[this.activeIndex]) lines[this.activeIndex].node.classList.remove('active');
      this.activeIndex = idx;
      if (idx >= 0) lines[idx].node.classList.add('active');
    }

    this.stepSprings(dt);
    if (idx >= 0 && lines[idx].syls) this.paintSweep(lines[idx], now);
    this.paintInterludes(now, posLine);
  }
}
