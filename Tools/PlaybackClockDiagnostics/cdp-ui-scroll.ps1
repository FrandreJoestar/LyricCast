param(
  [int]$Port = 9922,
  [string]$Url = "http://127.0.0.1:41999/?diag=1",
  [int]$Pitches = 6
)

# 回归检查：手动滚动（滚轮 / 手指拖动，两个方向）后，「可读区里的行」必须看得见。
# 不依赖宿主，先启动本地夹具：node Tools\PlaybackClockDiagnostics\ui-harness.mjs
#
# 断言：
#   1) 可读区（遮罩淡入淡出之间，11%~86%）内没有 visibility:hidden 的行
#   2) 可读区内没有 opacity < 0.09 的行
#   3) 视觉焦点行（最接近 38% 关键线的行）opacity >= 0.95 且无 blur
#   4) 手动滚动中焦点行 index ≠ 播放行（确实换到了别的行）
#   5) 停手后回到自动跟随（3s 判定 + 回弹），且层次仍正确

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-scroll-" + [guid]::NewGuid().ToString('N'))
$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
  "--headless=new","--disable-gpu","--mute-audio","--hide-scrollbars",
  "--user-data-dir=$ud","--window-size=390,844","--remote-debugging-port=$Port","about:blank")

$fail = 0
try {
  Start-Sleep -Seconds 3
  $page = (Invoke-RestMethod "http://127.0.0.1:$Port/json") | Where-Object { $_.type -eq 'page' } | Select-Object -First 1
  $ws = [System.Net.WebSockets.ClientWebSocket]::new()
  $ws.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait(5000) | Out-Null

  $script:id = 10
  function Rpc([int]$id, [string]$m, $pr) {
    $msg = @{ id = $id; method = $m; params = $pr } | ConvertTo-Json -Depth 12 -Compress
    $b = [Text.Encoding]::UTF8.GetBytes($msg)
    $ws.SendAsync([ArraySegment[byte]]::new($b), [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait(8000) | Out-Null
    while ($true) {
      $buf = New-Object byte[] 8388608; $sb = New-Object System.Text.StringBuilder
      while ($true) { $r = $ws.ReceiveAsync([ArraySegment[byte]]::new($buf), [Threading.CancellationToken]::None).Result; [void]$sb.Append([Text.Encoding]::UTF8.GetString($buf, 0, $r.Count)); if ($r.EndOfMessage) { break } }
      $j = $sb.ToString() | ConvertFrom-Json
      if ($j.id -eq $id) { return $j }
    }
  }
  function Js([string]$e) { $script:id++; $r = Rpc $script:id 'Runtime.evaluate' @{ expression = $e; returnByValue = $true; awaitPromise = $true }; return $r.result.result.value }
  function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { "PASS  $name  $detail" } else { $script:fail++; "FAIL  $name  $detail" }
  }
  function Ui() { Js "JSON.stringify(window.__lcDiag.ui())" | ConvertFrom-Json }
  function Wheel([double]$deltaY) {
    $script:id++
    [void](Rpc $script:id 'Input.dispatchMouseEvent' @{ type = 'mouseWheel'; x = 195; y = 420; deltaX = 0; deltaY = $deltaY; button = 'none'; buttons = 0 })
  }
  function Drag([double]$fromY, [double]$toY, [int]$steps) {
    $script:id++
    [void](Rpc $script:id 'Input.dispatchMouseEvent' @{ type = 'mousePressed'; x = 195; y = $fromY; button = 'left'; buttons = 1; clickCount = 1 })
    for ($s = 1; $s -le $steps; $s++) {
      $y = $fromY + ($toY - $fromY) * $s / $steps
      $script:id++
      [void](Rpc $script:id 'Input.dispatchMouseEvent' @{ type = 'mouseMoved'; x = 195; y = $y; button = 'left'; buttons = 1 })
      Start-Sleep -Milliseconds 16
    }
    $script:id++
    [void](Rpc $script:id 'Input.dispatchMouseEvent' @{ type = 'mouseReleased'; x = 195; y = $toY; button = 'left'; buttons = 0; clickCount = 1 })
  }

  # 可读区（与 .viewport 的 mask-image 一致：11% ~ 86%），另给出视觉焦点行
  $probe = @'
(() => {
  const vp = document.getElementById('viewport');
  const all = [...document.querySelectorAll('.line')];
  const ty = n => { const m = /translate3d\(0px,\s*(-?[\d.]+)px/.exec(n.style.transform || ''); return m ? +m[1] : 0; };
  const H = vp.clientHeight;
  const top = H * 0.11, bottom = H * 0.86, focusY = H * 0.38;
  const inView = [];
  let focus = null, focusD = Infinity;
  for (const n of all) {
    const cy = n.offsetTop + ty(n) + n.offsetHeight / 2;
    const cs = getComputedStyle(n);
    const row = {
      i: +n.dataset.i,
      cy: Math.round(cy),
      vis: cs.visibility,
      opacity: +(+cs.opacity).toFixed(3),
      filter: cs.filter,
      hidden: cs.visibility === 'hidden',
      blurred: cs.filter !== 'none' && cs.filter.indexOf('blur(') >= 0
    };
    const d = Math.abs(cy - focusY);
    if (d < focusD) { focusD = d; focus = row; }
    if (cy >= top && cy <= bottom) inView.push(row);
  }
  return JSON.stringify({
    viewH: H,
    total: all.length,
    count: inView.length,
    hidden: inView.filter(r => r.hidden).length,
    dim: inView.filter(r => r.opacity < 0.09).length,
    idx: inView.map(r => r.i),
    focus: focus
  });
})()
'@

  [void](Rpc 1 'Page.enable' @{})
  [void](Rpc 2 'Emulation.setDeviceMetricsOverride' @{ width = 390; height = 844; deviceScaleFactor = 2; mobile = $true })
  [void](Rpc 3 'Page.navigate' @{ url = $Url })
  Start-Sleep -Seconds 4

  $ready = Js "document.querySelectorAll('.line').length"
  Check "页面就绪（?diag=1 + 歌词）" ($ready -gt 10) "lines=$ready"

  $before = Js $probe | ConvertFrom-Json
  "  滚动前：可读区 $($before.count) 行, hidden=$($before.hidden) dim=$($before.dim) idx=[$($before.idx -join ',')] focus=$($before.focus.i)"
  Check "滚动前可读区无隐藏行" ($before.hidden -eq 0) "hidden=$($before.hidden)"
  Check "滚动前焦点行就是播放行" ($before.focus.i -eq (Ui).posLine) "focus=$($before.focus.i)"

  # ---- 场景 A：滚轮向下（内容上移 → 露出靠后的歌词） ----
  for ($k = 0; $k -lt $Pitches; $k++) { Wheel 90; Start-Sleep -Milliseconds 120 }
  Start-Sleep -Milliseconds 400

  $u = Ui
  Check "A 滚轮产生了手定位移（向后）" ($u.offset -lt -60) "offset=$($u.offset) manual=$($u.manual) posLine=$($u.posLine)"

  $a = Js $probe | ConvertFrom-Json
  "  A 之后：可读区 $($a.count) 行, hidden=$($a.hidden) dim=$($a.dim) idx=[$($a.idx -join ',')] focus=$($a.focus.i)"
  Check "A 焦点行换成了靠后的行" ($a.focus.i -gt $u.posLine) "focus=$($a.focus.i) posLine=$($u.posLine) offset=$($u.offset)"
  Check "A 可读区内没有隐藏行" ($a.hidden -eq 0) "hidden=$($a.hidden) idx=[$($a.idx -join ',')]"
  Check "A 可读区内没有过暗行" ($a.dim -eq 0) "dim=$($a.dim) idx=[$($a.idx -join ',')]"
  Check "A 焦点行可读（不模糊/不衰减）" ($a.focus.filter -eq 'none' -and $a.focus.opacity -ge 0.95) "focus=$($a.focus | ConvertTo-Json -Compress)"

  # ---- 场景 B：手指拖动向下（内容下移 → 露出靠前的歌词） ----
  $beforeB = (Ui).offset
  Drag 300 600 12
  Start-Sleep -Milliseconds 350
  $u = Ui
  Check "B 拖动产生了手定位移（向前）" (($u.offset - $beforeB) -gt 150) "offset=$($beforeB) → $($u.offset) manual=$($u.manual) posLine=$($u.posLine)"

  $b = Js $probe | ConvertFrom-Json
  "  B 之后：可读区 $($b.count) 行, hidden=$($b.hidden) dim=$($b.dim) idx=[$($b.idx -join ',')] focus=$($b.focus.i)"
  Check "B 焦点行换成更早的行" ($b.focus.i -lt $a.focus.i) "focus=$($b.focus.i) 上一轮=$($a.focus.i) offset=$($u.offset)"
  Check "B 可读区内没有隐藏行" ($b.hidden -eq 0) "hidden=$($b.hidden) idx=[$($b.idx -join ',')]"
  Check "B 可读区内没有过暗行" ($b.dim -eq 0) "dim=$($b.dim) idx=[$($b.idx -join ',')]"
  Check "B 焦点行可读（不模糊/不衰减）" ($b.focus.filter -eq 'none' -and $b.focus.opacity -ge 0.95) "focus=$($b.focus | ConvertTo-Json -Compress)"

  # ---- 场景 C：手指快速上滑（惯性）→ 远的行也应该是可见的 ----
  Drag 620 240 8
  # 惯性仍在滑行时层次每帧都在换（0.12s 过渡中），等它停下来再看结果
  for ($k = 0; $k -lt 25; $k++) {
    if ((Ui).mode -eq 'idle') { break }
    Start-Sleep -Milliseconds 100
  }
  Start-Sleep -Milliseconds 250
  $u = Ui
  $c = Js $probe | ConvertFrom-Json
  "  C 之后：可读区 $($c.count) 行, hidden=$($c.hidden) dim=$($c.dim) idx=[$($c.idx -join ',')] focus=$($c.focus.i) mode=$($u.mode)"
  Check "C 可读区内没有隐藏行" ($c.hidden -eq 0) "hidden=$($c.hidden) idx=[$($c.idx -join ',')]"
  Check "C 可读区内没有过暗行" ($c.dim -eq 0) "dim=$($c.dim) idx=[$($c.idx -join ',')]"
  Check "C 焦点行可读（不模糊/不衰减）" ($c.focus.filter -eq 'none' -and $c.focus.opacity -ge 0.95) "focus=$($c.focus | ConvertTo-Json -Compress)"

  # ---- 停手 4s 后应恢复自动跟随，且层次回到「播放行附近」 ----
  Start-Sleep -Seconds 6
  $back = Js $probe | ConvertFrom-Json
  $u2 = Ui
  Check "6s 后恢复自动跟随（offset→0）" ([Math]::Abs($u2.offset) -le 2 -and -not $u2.manual) "offset=$($u2.offset) manual=$($u2.manual)"
  Check "恢复后焦点行回到播放行且可读" ($back.focus.i -eq $u2.posLine -and $back.focus.filter -eq 'none' -and $back.focus.opacity -ge 0.95) "focus=$($back.focus | ConvertTo-Json -Compress) posLine=$($u2.posLine)"
  Check "恢复后可读区无隐藏/过暗行" ($back.hidden -eq 0 -and $back.dim -eq 0) "hidden=$($back.hidden) dim=$($back.dim) idx=[$($back.idx -join ',')]"

}
finally {
  try { $proc | Stop-Process -Force } catch {}
  Start-Sleep -Milliseconds 200
  try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
  "---- $fail 项失败 ----"
  if ($fail -gt 0) { exit 1 }
}
