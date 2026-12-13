param(
  [int]$Port = 9920,
  [string]$Url = "http://127.0.0.1:41999/?diag=1",
  [int]$GapWaitSeconds = 30
)

# 渲染层功能冒烟（不依赖宿主）：手势滚动 / 间奏点 / 词级动效。
# 需要先启动本地夹具：node Tools\PlaybackClockDiagnostics\ui-harness.mjs

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-func-" + [guid]::NewGuid().ToString('N'))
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
  function Mouse([string]$type, [double]$y, [string]$btn) {
    $script:id++
    $btns = if ($type -eq 'mouseReleased') { 0 } else { 1 }
    [void](Rpc $script:id 'Input.dispatchMouseEvent' @{ type = $type; x = 195; y = $y; button = $btn; buttons = $btns; clickCount = 1 })
  }
  function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { "PASS  $name  $detail" } else { $script:fail++; "FAIL  $name  $detail" }
  }

  [void](Rpc 1 'Page.enable' @{})
  [void](Rpc 2 'Emulation.setDeviceMetricsOverride' @{ width = 390; height = 844; deviceScaleFactor = 2; mobile = $true })
  [void](Rpc 3 'Page.navigate' @{ url = $Url })
  Start-Sleep -Seconds 4

  $ready = Js "!!window.__lcDiag && document.querySelectorAll('.line').length"
  Check "页面就绪（?diag=1 + 歌词）" ($ready -gt 0) "lines=$ready"

  # ---- 1) 词级动效 ----
  $syl = $null
  for ($k = 0; $k -lt 6; $k++) {
    $raw = Js @'
(() => {
  const a = document.querySelector('.line.active');
  const s = a ? [...a.querySelectorAll('.syl')] : [];
  const moved = s.filter(e => (e.style.transform || '') !== '');
  return JSON.stringify({ total: s.length, moved: moved.length, sample: moved[0] ? moved[0].style.transform : null });
})()
'@
    $syl = $raw | ConvertFrom-Json
    if ($syl.total -gt 0) { break }
    Start-Sleep -Milliseconds 500
  }
  Check "唱到的词有上浮/缩放变换" ($syl.moved -gt 0) "moved=$($syl.moved)/$($syl.total) e.g. $($syl.sample)"

  # ---- 2) 手势：拖动 → 惯性 → 3s 后回位 ----
  [void](Rpc ($script:id++) 'Input.dispatchMouseEvent' @{ type = 'mousePressed'; x = 195; y = 560; button = 'left'; buttons = 1; clickCount = 1 })
  Start-Sleep -Milliseconds 30
  foreach ($y in 540, 510, 470, 430, 400, 380) { Mouse 'mouseMoved' $y 'left'; Start-Sleep -Milliseconds 16 }
  $drag = Js "JSON.stringify(window.__lcDiag.ui())" | ConvertFrom-Json
  Check "拖动中 offset≠0 且 manual=true" ([Math]::Abs($drag.offset) -gt 20 -and $drag.manual) "offset=$($drag.offset) mode=$($drag.mode)"

  Mouse 'mouseReleased' 380 'left'
  Start-Sleep -Milliseconds 80
  $rel = Js "JSON.stringify(window.__lcDiag.ui())" | ConvertFrom-Json
  Check "松手后进入惯性/回弹" ($rel.mode -in @('inertia','spring')) "mode=$($rel.mode) offset=$($rel.offset)"

  Start-Sleep -Seconds 4
  $after = Js "JSON.stringify(window.__lcDiag.ui())" | ConvertFrom-Json
  Check "3s 后恢复自动跟随（offset→0）" ([Math]::Abs($after.offset) -le 2) "offset=$($after.offset) manual=$($after.manual)"

  # ---- 3) 间奏点 ----
  $gap = $null
  for ($k = 0; $k -lt $GapWaitSeconds; $k++) {
    Start-Sleep -Seconds 1
    $u = Js "JSON.stringify(window.__lcDiag.ui())" | ConvertFrom-Json
    if ($u.gapLine -ge 0) { $gap = $u; break }
    if ($k % 5 -eq 0) { "  [..] t=$($u.now) posLine=$($u.posLine) gapLine=$($u.gapLine) gaps=$($u.gaps.Count)" }
  }
  $dots = Js "JSON.stringify([...document.querySelectorAll('.interlude.on i')].map(e => e.style.opacity))"
  $op = if ($dots) { $dots | ConvertFrom-Json } else { @() }
  Check "间奏点组存在" ((Js "document.querySelectorAll('.interlude').length") -gt 0) ""
  $onCount = Js "document.querySelectorAll('.interlude.on').length"
  Check "进入空档时点亮并呼吸" ($null -ne $gap -and $op.Count -eq 3 -and ($op | Sort-Object -Unique).Count -gt 1) "gapLine=$($gap.gapLine) on=$onCount dots=$($op -join '/')"

  # ---- 1b) 行间距不变量：相邻行 (y[i+1] − y[i] − h[i]) 必须处处相同 ----
  # 放在最后执行：此时级联动画早已停止，且不依赖存在 active 行。
  $pitch = Js @'
(() => {
  const all = [...document.querySelectorAll('.line')];
  if (all.length < 3) return JSON.stringify({ skipped: true });
  const ty = n => { const m = /translate3d\(0px,\s*(-?[\d.]+)px/.exec(n.style.transform || ''); return m ? +m[1] : 0; };
  const gaps = [];
  for (let i = 0; i < all.length - 1; i++) {
    const y0 = all[i].offsetTop + ty(all[i]);
    const y1 = all[i + 1].offsetTop + ty(all[i + 1]);
    gaps.push(+(y1 - y0 - all[i].offsetHeight).toFixed(1));
  }
  return JSON.stringify({ gaps, spread: +(Math.max(...gaps) - Math.min(...gaps)).toFixed(1) });
})()
'@ | ConvertFrom-Json
  if ($pitch.skipped) {
    Check "相邻行间距一致" $false "行数不足，跳过"
  } else {
    Check "相邻行间距一致" ($pitch.spread -le 1.5) "n=$($pitch.gaps.Count) gaps=[$($pitch.gaps -join ',')] spread=$($pitch.spread)"
  }

}
finally {
  try { $proc | Stop-Process -Force } catch {}
  Start-Sleep -Milliseconds 200
  try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
  "---- $fail 项失败 ----"
  if ($fail -gt 0) { exit 1 }
}
