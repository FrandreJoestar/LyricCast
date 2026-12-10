// 解析式阻尼弹簧：闭式解，与帧率无关。
//
// - zeta >= 1 视为临界阻尼（最快且不过冲），这是滚动/缩放手感的关键
// - setTarget(target, delay) 支持「阶梯级联」：延迟若干秒后再开始移动
// - 无 DOM、无全局状态，纯数学，可独立测试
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

export class Spring {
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
