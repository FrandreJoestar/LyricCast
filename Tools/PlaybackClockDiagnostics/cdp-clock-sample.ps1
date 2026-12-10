param(
    [string]$Url = "http://127.0.0.1:41234/",   # 需要设备 Cookie 或先配对，勿把令牌写进命令行
    [int]$Port = 9340,
    [int]$WarmupSeconds = 6,
    [int]$Seconds = 60,
    [ValidateSet('normal','noscroll')][string]$Mode = 'normal',
    [string]$Out = "e:\GitRepo\LyricCast\Tools\PlaybackClockDiagnostics\cdp-clock-sample.log"
)

# Phase-1 diagnostic: high-frequency DOM sampling of the real LyricCast page.
# Records the active lyric line index, the scroll track transform Y, and the
# active syllable --p fill, so we can detect visible "bounce back".
# Mode 'noscroll' disables the CSS scroll transition + freezes scroll for the
# auto-scroll-off comparative test.

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-cdp-" + [guid]::NewGuid().ToString('N'))
$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
    "--headless=new", "--disable-gpu", "--mute-audio", "--hide-scrollbars",
    "--user-data-dir=$ud", "--window-size=390,844",
    "--remote-debugging-port=$Port", "about:blank"
)

$lines = New-Object System.Collections.Generic.List[string]

try {
    Start-Sleep -Seconds 3
    $targets = Invoke-RestMethod "http://127.0.0.1:$Port/json"
    $page = $targets | Where-Object { $_.type -eq 'page' } | Select-Object -First 1
    if (-not $page) { "NO PAGE"; return }

    $ws = [System.Net.WebSockets.ClientWebSocket]::new()
    $ws.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait(5000) | Out-Null

    function Rpc([int]$id, [string]$method, $params) {
        $msg = @{ id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 12 -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
        $ws.SendAsync([ArraySegment[byte]]::new($bytes), [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait(5000) | Out-Null

        while ($true) {
            $buffer = New-Object byte[] 4194304
            $sb = New-Object System.Text.StringBuilder
            while ($true) {
                $res = $ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), [Threading.CancellationToken]::None).Result
                [void]$sb.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $res.Count))
                if ($res.EndOfMessage) { break }
            }
            $json = $sb.ToString() | ConvertFrom-Json
            if ($json.id -eq $id) { return $json }
        }
    }

    [void](Rpc 1 'Emulation.setDeviceMetricsOverride' @{ width = 390; height = 844; deviceScaleFactor = 2; mobile = $true })
    [void](Rpc 2 'Page.enable' @{})
    [void](Rpc 3 'Page.navigate' @{ url = $Url })

    Start-Sleep -Seconds $WarmupSeconds

    if ($Mode -eq 'noscroll') {
        $cssExpr = @'
(() => {
  const style = document.createElement('style');
  style.id = 'lc-noscroll';
  style.textContent = '#track{transition:none !important;}';
  document.head.appendChild(style);
  // freeze the scroll position so only highlight changes are visible
  const track = document.getElementById('track');
  if (track) track.style.transform = 'translate3d(0,0,0)';
  return 'noscroll injected';
})()
'@
        $r = Rpc 4 'Runtime.evaluate' @{ expression = $cssExpr; returnByValue = $true }
        "MODE=noscroll -> " + $r.result.result.value
    }

    $sampler = @'
(() => {
  if (window.__lcDiag) return 'already';
  window.__lcDiag = [];
  const rec = window.__lcDiag;
  let lastLine = -1;
  let lastMs = 0;
  const start = performance.now();

  function sample() {
    const t = Math.round(performance.now() - start);
    const active = document.querySelector('.line.active');
    const line = active ? (parseInt(active.dataset.i, 10) || 0) : -1;
    const track = document.getElementById('track');
    let y = 0;
    if (track && track.style.transform) {
      const m = /translate3d\(0,(-?[\d.]+)px/.exec(track.style.transform);
      if (m) y = parseFloat(m[1]);
    }
    let p = -1;
    if (active) {
      for (const s of active.querySelectorAll('.syl')) {
        const v = parseFloat(s.style.getPropertyValue('--p'));
        if (!isNaN(v) && v > 0 && v < 99.5) { p = v; break; }
      }
    }
    if (line !== lastLine || (t - lastMs) >= 400) {
      rec.push({ t, line, y: Math.round(y), p: Math.round(p * 10) / 10 });
      lastLine = line; lastMs = t;
      if (rec.length > 20000) rec.shift();
    }
    requestAnimationFrame(sample);
  }
  requestAnimationFrame(sample);
  return 'sampler started';
})()
'@
    $r = Rpc 5 'Runtime.evaluate' @{ expression = $sampler; returnByValue = $true }
    "SAMPLER -> " + $r.result.result.value

    Start-Sleep -Seconds $Seconds

    $read = @'
(() => {
  const rec = window.__lcDiag || [];
  return JSON.stringify({
    count: rec.length,
    samples: rec.map(x => x.t + ',' + x.line + ',' + x.y + ',' + x.p)
  });
})()
'@
    $r = Rpc 6 'Runtime.evaluate' @{ expression = $read; returnByValue = $true }
    $data = $r.result.result.value | ConvertFrom-Json
    $lines.Add("MODE=$Mode count=$($data.count)")
    $lines.Add("tMs,line,y,p")
    foreach ($s in $data.samples) { $lines.Add($s) }

    $ws.Dispose()
}
finally {
    $lines | Set-Content $Out -Encoding utf8
    "LOG: $Out ($($lines.Count) rows)"
    try { $proc | Stop-Process -Force } catch {}
    Start-Sleep -Milliseconds 300
    try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
