// 封面取色 → 环境光 + 主题色。
//
// 把封面降采样到 12x12，按色相桶统计：最「有存在感」的颜色做暖光（--warm/--hot），
// 整体平均偏冷做环境光（--c1/--c2）；再由主色派生 --dim/--ash/--muted。
// 纯 canvas 2D，零依赖；跨域污染或没有封面时静默回落到默认暖橙。

export class AmbientPalette {
  /**
   * @param {object} dom
   * @param {HTMLElement} dom.haze 环境光层（写入 --c1/--c2）
   * @param {HTMLElement} [dom.root] 主题变量宿主，默认 documentElement
   */
  constructor({ haze, root }) {
    this.haze = haze || null;
    this.root = root || document.documentElement;

    /** 没有封面（或取色失败）时恢复默认配色 */
    this.reset = () => resetPalette(this.haze, this.root);

    /** @param {HTMLImageElement} img 已加载的封面 */
    this.apply = img => applyAmbient(img, this.haze, this.root);
  }
}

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

function resetPalette(haze, root) {
  for (const v of THEME_VARS) root.style.removeProperty(v);
  if (haze) {
    haze.style.removeProperty('--c1');
    haze.style.removeProperty('--c2');
  }
}

const toGlow = (r, g, b) => {
  const mx = Math.max(r, g, b);
  if (mx < 1) return '244,178,95';
  const k = Math.min(2.4, 210 / mx);          // 提亮到适合做辉光的亮度
  const f = v => Math.round(Math.min(255, v * k));
  return f(r) + ',' + f(g) + ',' + f(b);
};

function applyAmbient(img, haze, root) {
  if (!haze) return;

  if (!img || !img.naturalWidth) {
    resetPalette(haze, root);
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
  

  root.style.setProperty('--warm', hslCss(h, sat, 0.63));
  root.style.setProperty('--hot', hslCss(h, sat * 0.72, 0.94));
  root.style.setProperty('--dim', hslCss(h, Math.min(0.2, s0 * 0.4), 0.47));
  root.style.setProperty('--ash', hslCss(h, Math.min(0.13, s0 * 0.28), 0.63));
  root.style.setProperty('--muted', hslCss(h, Math.min(0.11, s0 * 0.24), 0.54));
}
