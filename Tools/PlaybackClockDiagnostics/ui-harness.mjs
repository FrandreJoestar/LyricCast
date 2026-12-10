// UI 夹具：不依赖 BetterLyrics，起一个假的 LyricCast 服务（HTTP + 最小 WebSocket），
// 推送「全逐字 + 带长间奏」的歌词，用来确定性地验证渲染层的：
//   - 逐字连续遮罩（.k / --p / --g）
//   - 词级动效（上浮 / 长音 swell）
//   - 间奏点（第 5 行前有 6.5s 空档）
//
// 用法：
//   node Tools/PlaybackClockDiagnostics/ui-harness.mjs          # 监听 127.0.0.1:41999
//   pwsh -File Tools/PlaybackClockDiagnostics/cdp-ui-shot.ps1 -Url "http://127.0.0.1:41999/?diag=1"
//
// 页面 HTML 直接读仓库里的 LyricCast.Server/wwwroot/index.html，改完刷新即可。
import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';

const PORT = 41999;
const HERE = new URL('.', import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1');
const HTML_PATH = new URL('../../LyricCast.Server/wwwroot/index.html', import.meta.url);
const HTML = fs.readFileSync(HTML_PATH, 'utf8');

const LINE_MS = 4200;
const lines = [];
const words = [
  ['Pain', 'is', 'my', 'super', 'power'],
  ['痛', '苦', '是', '我', '的', '力', '量'],
  ['Tick', 'tick', 'boom', '문', '을', '차', '고'],
  ['Broken', '&', 'bruised', 'what', 'is', 'left'],
  ['Here', 'on', 'the', 'edge', 'of', 'forever'],
  ['苦', '痛', '赐', '我', '力', '量'],
];
let cursor = 0;
for (let i = 0; i < 40; i++) {
  const w = words[i % words.length];
  // 第 5 行前插入 6.5s 的长间奏（用于验证间奏点）
  if (i === 5) cursor += 6500;
  const start = cursor;
  const end = start + LINE_MS - 260;
  const per = (end - start) / w.length;
  const syl = w.map((t, k) => ({
    startMs: Math.round(start + k * per),
    endMs: Math.round(start + (k + 1) * per),
    text: t + (k < w.length - 1 ? ' ' : '')
  }));
  cursor = end + 260;
  lines.push({
    startMs: start, endMs: end,
    primary: w.join(' '),
    secondary: '译文示例 ' + (i + 1),
    tertiary: null,
    hasWordByWord: true,
    primarySyllables: syl
  });
}

const lyrics = { state: 3, songKey: 'stub-1', matchesCurrentSong: true, lines };
const durationMs = lines.length * LINE_MS;

const now = () => Date.now();

// 每个连接从 0 开始计时：这样每次刷新页面都能确定性地经过「第 5 行前的 6.5s 间奏」，
// 便于自动化回归（否则夹具跑久了位置会越过间奏）。
function snapshot(t0) {
  const pos = (now() - t0) % durationMs;
  return {
    ready: true, version: 1, updatedAtUnixMs: now(),
    playback: 1, isPlaying: true,
    positionMs: pos, positionAtUnixMs: now(), durationMs,
    song: { title: 'STUB — 逐字验证', artist: 'LyricCast', album: 'UI Harness', durationMs },
    lyrics, cover: { id: null, contentType: null, size: 0 }
  };
}

const serverT0 = now();   // 仅用于 /api/state（无连接态）

const server = http.createServer((req, res) => {
  if (req.url.startsWith('/api/state')) {
    res.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
    return res.end(JSON.stringify(snapshot(serverT0)));
  }
  if (req.url === '/ws') return; // 不会走到这里
  res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(HTML);
});

// 最小 WebSocket 服务端
function frame(text) {
  const payload = Buffer.from(text);
  const len = payload.length;
  let head;
  if (len < 126) { head = Buffer.from([0x81, len]); }
  else if (len < 65536) { head = Buffer.alloc(4); head[0] = 0x81; head[1] = 126; head.writeUInt16BE(len, 2); }
  else { head = Buffer.alloc(10); head[0] = 0x81; head[1] = 127; head.writeBigUInt64BE(BigInt(len), 2); }
  return Buffer.concat([head, payload]);
}

const clients = new Set();

server.on('upgrade', (req, socket) => {
  const key = req.headers['sec-websocket-key'];
  if (!key) { socket.destroy(); return; }
  const accept = crypto.createHash('sha1')
    .update(key + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
  socket.write(
    'HTTP/1.1 101 Switching Protocols\r\n' +
    'Upgrade: websocket\r\nConnection: Upgrade\r\n' +
    'Sec-WebSocket-Accept: ' + accept + '\r\n\r\n'
  );
  clients.add(socket);
  socket.on('error', () => clients.delete(socket));
  socket.on('close', () => clients.delete(socket));
  socket.on('data', () => {});   // 忽略客户端上行

  let seq = 1;
  const t0 = now();                       // 本连接的时间原点
  const snap = () => snapshot(t0);
  const send = (type, data) => socket.write(frame(JSON.stringify({
    type, seq: seq++, at: now(), data
  })));

  send('hello', snap());
  setTimeout(() => send('lyrics', lyrics), 30);

  const tick = setInterval(() => {
    const s = snap();
    send('position', {
      positionMs: s.positionMs, atUnixMs: s.positionAtUnixMs,
      isPlaying: true, durationMs: s.durationMs
    });
  }, 1000);

  socket.on('close', () => clearInterval(tick));
});

server.listen(PORT, '127.0.0.1', () => console.log('stub on http://127.0.0.1:' + PORT));
