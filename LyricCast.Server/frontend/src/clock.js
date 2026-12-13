// PlaybackClock：**唯一**的播放时间权威。
//
// 设计约束（见 docs/Split.md 第四节）：
// - 渲染层只能消费 `nowMs()`，不得自己维护第二套时钟；
// - 时钟只被服务端消息「校准」，自己按 performance.now() 单调流逝；
// - Seek / 暂停 / 恢复 / 切歌 由显式的锚点（onSnapshot）负责，普通心跳（onPosition）只做平滑校准。
//
// 这个模块只做数学与状态，不碰 DOM、不发网络请求（除了 RTT 探测用的 /api/state）。

export class PlaybackClock {
  /**
   * @param {object} [hooks]
   * @param {() => void} [hooks.onSeek]   需要重定位视图（切歌 / 真 Seek / 大偏差兜底）
   * @param {() => void} [hooks.onChange] 播放状态或位置发生结构性变化（用于刷新状态栏）
   */
  constructor({ onSeek, onChange } = {}) {
    this._onSeek = onSeek || (() => {});
    this._onChange = onChange || (() => {});

    // —— 锚点 ——
    this.posBase = 0;      // 锚点位置（毫秒）
    this.posAt = 0;        // 锚点时刻（performance.now 单调时钟）
    this.playing = false;
    this.needRecalibrate = false;

    // —— 到达延迟补偿 ——
    this.probeRttMs = null;      // 最近若干次 /api/state 往返时延的最小值
    this.probeOffset = null;     // 由往返采样得到的绝对时钟偏移（取 RTT 最小的一次，最可信）
    this.probeBestRtt = null;
    this.serverClockOffset = null;
    this.latencyMs = 0;          // 最近一次采用的到达延迟补偿（诊断用）
    this.rttWindow = [];
    this.skewRing = [];
    this.probeHistory = [];      // 诊断用：{ t, rtt }
    this.probeSamples = [];      // 最近若干次 { rtt, offset }
    this.rttTimer = 0;

    // —— 手动微调（毫秒）：正值 = 歌词提前，负值 = 延后 ——
    this.trimMs = 0;
    try {
      const saved = Number(localStorage.getItem('lc.trim'));
      if (Number.isFinite(saved)) this.trimMs = Math.max(-500, Math.min(500, Math.round(saved)));
    } catch (e) {
      // 隐私模式下忽略
    }
  }

  // ---------------------------------------------------------------- 读

  /** 当前播放位置（毫秒）。渲染层唯一的时间入口。 */
  nowMs() {
    return this.playing ? this.posBase + (performance.now() - this.posAt) : this.posBase;
  }

  get isPlaying() {
    return this.playing;
  }

  getTrim() {
    return this.trimMs;
  }

  // ---------------------------------------------------------------- 写

  /** 播放/暂停。暂停时冻结在当前位置（不推进）。 */
  setPlaying(value) {
    this.playing = !!value;
    this.posAt = performance.now();
  }

  /** 手动偏移：立即整体平移锚点，不必等下一次校准慢慢漂过去。 */
  setTrim(value) {
    const next = Math.max(-500, Math.min(500, Math.round(value)));
    const delta = next - this.trimMs;
    if (delta === 0) return;
    this.trimMs = next;
    this.posBase += delta;
    try {
      localStorage.setItem('lc.trim', String(this.trimMs));
    } catch (e) {
      // 忽略
    }
  }

  /** 从后台恢复 / 网络重连后：下一次心跳强制硬重锚。 */
  recalibrate() {
    this.needRecalibrate = true;
  }

  reset() {
    this.posBase = 0;
    this.posAt = performance.now();
    this.playing = false;
  }

  // ---------------------------------------------------------------- 到达延迟

  /**
   * 到达延迟 = skew − 两端时钟偏移。
   * 不能直接用 skew：那隐含「两端墙钟对齐」的前提，而真机手机时钟常偏几百毫秒，
   * 会让补偿被静默关闭（实测生效率仅 0.8%）。
   * 未完成学习时退回旧逻辑（仅当 skew 看起来像合理的单向时延）。
   */
  _latencyFromSkew(skew) {
    return this.serverClockOffset === null
      ? ((skew >= 0 && skew < 1200) ? skew : 0)
      : Math.max(0, Math.min(1200, skew - this.serverClockOffset));
  }

  /**
   * 完整快照（hello / state / playback）带来的位置：权威锚点。
   *
   * 快照里的位置是「positionAtUnixMs 时刻」的位置，不做补偿就会把
   * 「发送时刻的位置」当成「此刻的位置」，表现为连接/重连/切歌瞬间一次性滞后。
   */
  onSnapshot(d, full) {
    if (typeof d.positionMs !== 'number') return;

    const snap = !!full || d.__songChanged === true;
    const isSeek = Math.abs(d.positionMs - this.nowMs()) > 1000;

    const atUnix = typeof d.positionAtUnixMs === 'number' ? d.positionAtUnixMs : 0;
    let latency = 0;
    if (atUnix > 0) {
      const skew = Date.now() - atUnix;
      this._noteSkew(skew);
      latency = this._latencyFromSkew(skew);
      this.latencyMs = latency;
    }

    this.posBase = d.positionMs + latency + this.trimMs;
    this.posAt = performance.now();
    this.playing = !!d.isPlaying;

    if (snap || isSeek) this._onSeek();
    this._onChange();
  }

  /**
   * 进度心跳：只做平滑校准。
   *
   * 不再按 800ms 阈值判 Seek（那是歌词回弹的根因）；只有「后台恢复」或
   * 「漏判的大偏差」才允许硬重锚。
   */
  onPosition(d) {
    if (typeof d.positionMs !== 'number') return;

    const wallNow = Date.now();
    const perfNow = performance.now();
    const cur = this.nowMs();

    // atUnixMs 是服务端发送时刻的 epoch 毫秒
    const skew = wallNow - (typeof d.atUnixMs === 'number' ? d.atUnixMs : wallNow);
    this._noteSkew(skew);

    const latency = this._latencyFromSkew(skew);
    this.latencyMs = latency;

    const target = d.positionMs + latency + this.trimMs;
    const isPlaying = !!d.isPlaying;
    const wasPlaying = this.playing;
    const diff = target - cur;

    if (this.needRecalibrate || Math.abs(diff) > 3000) {
      this.posBase = target;
      this.posAt = perfNow;
      this.needRecalibrate = false;
      this._onSeek();
    } else if (wasPlaying !== isPlaying) {
      // 暂停冻结 / 恢复重建基准
      this.posBase = target;
      this.posAt = perfNow;
    } else if (isPlaying) {
      // 播放中：小步平滑校准（低增益 + 单次修正上限），绝不产生可见回退
      const gain = 0.15;
      const maxStep = 200;
      const step = Math.max(-maxStep, Math.min(maxStep, diff * gain));
      this.posBase = cur + step;
      this.posAt = perfNow;
    } else {
      // 暂停中：冻结在服务端位置
      this.posBase = target;
      this.posAt = perfNow;
    }

    this.playing = isPlaying;
    this._onChange();
  }

  // ---------------------------------------------------------------- RTT 探测 / 时钟偏移

  /**
   * 兜底估计：skew 的低分位 ≈ 时钟偏移 + 最小单向时延。
   * 只在完全没有可用的往返采样时使用（它无法区分「时钟偏移」和「稳定的单向延迟」）。
   */
  _noteSkew(skew) {
    const median = a => {
      const s = a.slice().sort((x, y) => x - y);
      return s[s.length >> 1];
    };

    if (this.skewRing.length >= 4 && Math.abs(skew - median(this.skewRing)) > 3000) {
      // 手机系统校时跳变：清空历史与探测采样，重新收敛
      this.skewRing.length = 0;
      this.probeSamples.length = 0;
      this.probeOffset = null;
      this.probeBestRtt = null;
      this.serverClockOffset = null;
    }

    this.skewRing.push(skew);
    if (this.skewRing.length > 45) this.skewRing.shift();

    if (this.probeOffset !== null) {
      this.serverClockOffset = this.probeOffset;
      return;
    }

    if (this.skewRing.length < 4) return;

    const sorted = this.skewRing.slice().sort((a, b) => a - b);
    const low = sorted[Math.floor(sorted.length * 0.1)];
    this.serverClockOffset = low - (this.probeRttMs === null ? 0 : this.probeRttMs / 2);
  }

  /**
   * 用往返采样估计绝对时钟偏移：offset = 本地往返中点 − 服务端响应时刻。
   *
   * 误差为 (去程 − 回程)/2，RTT 越小误差越小，因此优先采用窗口内 RTT 最小的采样。
   * （不能用 skew 的低分位：那假设「最快消息的延迟 ≈ minRTT/2」，
   *   链路有稳定单向延迟时会把延迟算进时钟偏移，导致补偿量永远偏小。）
   */
  async probeRtt() {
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

    this.rttWindow.push(rtt);
    if (this.rttWindow.length > 5) this.rttWindow.shift();
    this.probeRttMs = Math.min.apply(null, this.rttWindow);

    this.probeHistory.push({ t: performance.now() / 1000, rtt });
    if (this.probeHistory.length > 400) this.probeHistory.shift();

    if (body && body.isPlaying === true) {
      const serverNow = Number(body.positionAtUnixMs) || 0;
      if (serverNow > 0) {
        const off = (w0 + w1) / 2 - serverNow;

        this.probeSamples.push({ rtt, offset: off });
        if (this.probeSamples.length > 6) this.probeSamples.shift();

        let best = this.probeSamples[0];
        for (const s of this.probeSamples) if (s.rtt < best.rtt) best = s;

        this.probeBestRtt = best.rtt;
        this.probeOffset = best.offset;
        this.serverClockOffset = this.probeOffset;
      }
    }
  }

  /** 连上后立刻探测一次，之后每 intervalMs 一次。 */
  startProbing(intervalMs = 20000) {
    this.probeRtt();
    clearInterval(this.rttTimer);
    this.rttTimer = setInterval(() => this.probeRtt(), intervalMs);
  }

  stopProbing() {
    clearInterval(this.rttTimer);
    this.rttTimer = 0;
  }
}
