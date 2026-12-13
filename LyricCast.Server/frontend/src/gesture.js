// 手势滚动：拖动（1:1 + 橡皮筋）→ 松手惯性 → 边界回弹 → 停手 3s 恢复自动跟随。
//
// 与渲染层的关系：位移统一通过 `renderer.setScrollOffset(px)` 下发，本模块不碰歌词 DOM。
// 「用户接管」状态通过 `renderer.setUserScrolling(bool)` 告诉渲染层暂停自动布局，
// 恢复跟随时用 `renderer.relayout('seek')` 重新对齐到当前行。

import { Spring } from './spring.js';

/** 手势回弹/回位用的软弹簧 */
const SPRING_SOFT = { stiffness: 90, damping: 15, mass: 0.9 };
const RESUME_MS = 3000;        // 停止操作多久后恢复自动跟随
const RUBBER = 0.55;           // 越界阻尼系数
const DECEL_PER_MS = 0.998;    // 惯性衰减（每毫秒，与帧率无关）
const DRAG_THRESHOLD = 6;      // 超过多少像素才算拖动（区分点击）
const FLING_MIN_SPEED = 60;    // px/s，低于它不做惯性
const STOP_SPEED = 30;         // px/s，低于它停止惯性

export class ScrollGesture {
  /**
   * @param {object} deps
   * @param {HTMLElement} deps.viewport 手势区域
   * @param {import('./renderer.js').LyricsRenderer} deps.renderer 位移目标
   */
  constructor({ viewport, renderer }) {
    this.viewport = viewport;
    this.renderer = renderer;

    this.manual = false;           // 用户接管滚动（暂停自动跟随）
    this.mode = 'idle';            // idle | drag | inertia | spring
    this.velocity = 0;             // 惯性速度（px/s）
    this.since = 0;                // 最后一次交互时间
    this.returning = false;        // 正在回位到 0
    this.spring = new Spring(SPRING_SOFT);
    this.drag = null;
    this.wheelTimer = 0;

    this._onPointerDown = e => this._pointerDown(e);
    this._onPointerMove = e => this._pointerMove(e);
    this._onPointerUp = e => this._finish(e);
    this._onPointerCancel = e => this._finish(e);
    this._onWheel = e => this._wheel(e);

    viewport.addEventListener('pointerdown', this._onPointerDown);
    viewport.addEventListener('pointermove', this._onPointerMove);
    viewport.addEventListener('pointerup', this._onPointerUp);
    viewport.addEventListener('pointercancel', this._onPointerCancel);
    viewport.addEventListener('wheel', this._onWheel, { passive: false });
  }

  dispose() {
    const v = this.viewport;
    v.removeEventListener('pointerdown', this._onPointerDown);
    v.removeEventListener('pointermove', this._onPointerMove);
    v.removeEventListener('pointerup', this._onPointerUp);
    v.removeEventListener('pointercancel', this._onPointerCancel);
    v.removeEventListener('wheel', this._onWheel);
    clearTimeout(this.wheelTimer);
  }

  // ---------------------------------------------------------------- 边界

  /** 越界阻尼：拖出边界后越拉越紧，松手回弹 */
  _rubberBand(v) {
    const { min, max } = this.renderer.bounds;
    const d = this.renderer.viewH || 600;
    const band = x => (1 - 1 / ((x * RUBBER) / d + 1)) * d;
    if (v > max) return max + band(v - max);
    if (v < min) return min - band(min - v);
    return v;
  }

  _clamp(v) {
    const { min, max } = this.renderer.bounds;
    return Math.min(max, Math.max(min, v));
  }

  // ---------------------------------------------------------------- 状态迁移

  _enterManual() {
    this.since = performance.now();
    if (this.manual) return;
    this.manual = true;
    this.viewport.classList.add('manual');
    this.renderer.setUserScrolling(true);
  }

  _springTo(target) {
    this.mode = 'spring';
    this.spring.jump(this.renderer.scrollOffset);
    this.spring.setTarget(target, 0);
  }

  /** 松手：越界 → 回弹；有速度 → 惯性；否则静止 */
  _release(v) {
    const offset = this.renderer.scrollOffset;
    const clamped = this._clamp(offset);
    if (Math.abs(clamped - offset) > 0.5) {
      this._springTo(clamped);
    } else if (Math.abs(v) > FLING_MIN_SPEED) {
      this.mode = 'inertia';
      this.velocity = v;
    } else {
      this.mode = 'idle';
      this.velocity = 0;
    }
    this.since = performance.now();
  }

  // ---------------------------------------------------------------- 每帧

  /** @param {number} dt 秒 @param {number} now performance.now() */
  step(dt, now) {
    if (!this.manual) return;

    if (this.mode === 'inertia') {
      const offset = this.renderer.scrollOffset + this.velocity * dt;
      this.renderer.setScrollOffset(offset);
      this.velocity *= Math.pow(DECEL_PER_MS, dt * 1000);

      const clamped = this._clamp(this.renderer.scrollOffset);
      if (Math.abs(clamped - this.renderer.scrollOffset) > 1) {
        // 冲出边界：先按阻尼回拉，再弹回边界
        this.renderer.setScrollOffset(this._rubberBand(this.renderer.scrollOffset));
        this._springTo(clamped);
      } else if (Math.abs(this.velocity) < STOP_SPEED) {
        this.velocity = 0;
        this.mode = 'idle';
      }
    } else if (this.mode === 'spring') {
      if (!this.spring.step(dt)) this.mode = 'idle';
      this.renderer.setScrollOffset(this.spring.value);
    }

    // 停手一段时间后恢复自动跟随（回位动画期间仍接管，避免和自动布局打架）
    if (!this.returning && this.mode !== 'drag' && now - this.since > RESUME_MS) {
      this.returning = true;
      this.velocity = 0;
      this._springTo(0);
      this.renderer.relayout('seek');
    }

    if (this.returning && this.mode === 'idle') {
      this.returning = false;
      this.renderer.setScrollOffset(0);
      this.manual = false;
      this.renderer.setUserScrolling(false);
      this.viewport.classList.remove('manual');
    }
  }

  // ---------------------------------------------------------------- 指针 / 滚轮

  _pointerDown(e) {
    if (!this.renderer.lineCount || e.button > 0) return;

    // catch a moving list where it is
    if (this.mode === 'inertia' || this.mode === 'spring') {
      this.spring.jump(this.renderer.scrollOffset);
      this.mode = 'drag';
      this.velocity = 0;
    }

    this.drag = {
      id: e.pointerId,
      y: e.clientY,
      base: this.renderer.scrollOffset,
      active: false,
      samples: []
    };
  }

  _pointerMove(e) {
    const drag = this.drag;
    if (!drag || e.pointerId !== drag.id) return;

    if (!drag.active) {
      if (Math.abs(e.clientY - drag.y) < DRAG_THRESHOLD) return;
      drag.active = true;
      drag.y = e.clientY;
      drag.base = this.renderer.scrollOffset;
      drag.samples = [];
      try { this.viewport.setPointerCapture(e.pointerId); } catch (err) { /* 指针已释放 */ }
      this.viewport.classList.add('dragging');
      this.mode = 'drag';
      this.velocity = 0;
    }

    e.preventDefault();
    this._enterManual();
    this.renderer.setScrollOffset(this._rubberBand(drag.base + (e.clientY - drag.y)));

    const now = performance.now();
    drag.samples.push({ t: now, y: e.clientY });
    while (drag.samples.length > 2 && now - drag.samples[0].t > 100) drag.samples.shift();
  }

  _finish(e) {
    const drag = this.drag;
    if (!drag || e.pointerId !== drag.id) return;

    if (drag.active) {
      const s = drag.samples;
      const first = s[0];
      const last = s[s.length - 1];
      let v = 0;
      if (first && last && last.t > first.t && performance.now() - last.t < 80) {
        v = ((last.y - first.y) / (last.t - first.t)) * 1000;
      }
      this._release(e.type === 'pointercancel' ? 0 : v);
    }

    this.drag = null;
    this.viewport.classList.remove('dragging');
  }

  _wheel(e) {
    if (!this.renderer.lineCount) return;
    e.preventDefault();

    const k = e.deltaMode === 1 ? 40 : e.deltaMode === 2 ? this.renderer.viewH : 1;
    this._enterManual();
    if (this.mode === 'inertia' || this.mode === 'spring') {
      this.spring.jump(this.renderer.scrollOffset);
    }
    this.mode = 'idle';
    this.velocity = 0;
    this.renderer.setScrollOffset(this._rubberBand(this.renderer.scrollOffset - e.deltaY * k));

    // 停手后若越界则回弹
    clearTimeout(this.wheelTimer);
    this.wheelTimer = setTimeout(() => {
      const offset = this.renderer.scrollOffset;
      const clamped = this._clamp(offset);
      if (Math.abs(clamped - offset) > 0.5) this._springTo(clamped);
    }, 140);
  }
}
