// 播放器 UI 外壳：连接状态、歌曲信息、封面、配对面板、音译开关。
//
// 只负责「把数据画到页面上」，不解析协议、不持有播放时间、不碰歌词行。

export class AppUi {
  /**
   * @param {object} deps
   * @param {object} deps.clock     PlaybackClock（读 isPlaying 拼状态栏）
   * @param {object} deps.renderer  LyricsRenderer（切歌时 reset）
   * @param {object} deps.ambient   AmbientPalette（封面取色）
   */
  constructor({ clock, renderer, ambient }) {
    this.clock = clock;
    this.renderer = renderer;
    this.ambient = ambient;

    this.$ = id => document.getElementById(id);

    this.stage = this.$('stage');
    this.statusEl = this.$('status');
    this.disc = this.$('disc');
    this.cover = this.$('cover');

    this.connection = 'connecting';   // connecting | on | off
    this.hasSong = false;
    this.stale = false;
    this.songKey = '';

    // 封面解码完成后重新取色（同一张封面只解码一次）
    this.cover.addEventListener('load', () => this.ambient.apply(this.cover));

    // 音译开关（记忆在 localStorage）
    this.$('translitBtn').addEventListener('click', () => {
      const on = !document.body.classList.contains('show-translit');
      this.setTranslit(on);
      try { localStorage.setItem('lc.translit', on ? '1' : '0'); } catch (err) { /* 忽略 */ }
    });
    try {
      this.setTranslit(localStorage.getItem('lc.translit') === '1');
    } catch (err) { /* 忽略 */ }
  }

  // ---------------------------------------------------------------- 连接状态

  setConn(state, text) {
    this.connection = state;
    document.body.dataset.conn = state === 'on' ? 'on' : (state === 'connecting' ? 'connecting' : 'off');
    this.statusEl.textContent = text;
  }

  updateStatus() {
    if (this.connection === 'off') { this.setConn('off', '已断开 · 请重新配对'); return; }
    if (this.connection === 'connecting') { this.setConn('connecting', '连接中…'); return; }

    const parts = ['已连接'];
    if (this.stale) parts.push('歌词同步中');
    if (this.hasSong && !this.clock.isPlaying) parts.push('已暂停');
    if (!this.hasSong) parts.push('等待播放');
    this.setConn('on', parts.join(' · '));
  }

  // ---------------------------------------------------------------- 歌曲 / 封面

  /** 歌词是否为「上一首残留」（stale 时整体压暗） */
  setStale(value) {
    this.stale = !!value;
    this.stage.classList.toggle('stale', this.stale);
  }

  renderSong(d) {
    const song = d.song || null;
    const key = song ? (song.title + '|' + song.artist) : '';

    if (key !== this.songKey) {
      this.songKey = key;
      this.renderer.reset();
    }

    this.hasSong = !!song;
    this.$('title').textContent = song ? song.title : '等待播放';
    this.$('meta').textContent = song
      ? [song.artist, song.album].filter(Boolean).join(' · ')
      : '';
  }

  updateCover(id) {
    if (id === this._coverId) return;
    this._coverId = id;

    if (!id) {
      this.disc.classList.remove('on');
      this.cover.removeAttribute('src');
      this.ambient.reset();
      return;
    }

    this.cover.src = '/api/cover?v=' + encodeURIComponent(id);
    this.disc.classList.add('on');
    this.ambient.apply(this.cover);
  }

  // ---------------------------------------------------------------- 配对面板 / 音译

  showPair(show) {
    this.$('pairPanel').classList.toggle('hidden', !show);
    if (show) setTimeout(() => this.$('code').focus(), 60);
  }

  setTranslit(on) {
    document.body.classList.toggle('show-translit', !!on);
    this.$('translitBtn').setAttribute('aria-pressed', on ? 'true' : 'false');
  }
}
