param(
    [string]$Url,
    [int]$Port = 9336,
    [int]$Samples = 24,
    [int]$IntervalMs = 2000,
    [string]$Out = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\playback-watch.log"
)

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-cdp-" + [guid]::NewGuid().ToString('N'))
$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
    "--headless=new", "--disable-gpu", "--mute-audio", "--hide-scrollbars",
    "--user-data-dir=$ud", "--window-size=900,1000",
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
        $msg = @{ id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 8 -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
        $ws.SendAsync([ArraySegment[byte]]::new($bytes), [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait(5000) | Out-Null

        while ($true) {
            $buffer = New-Object byte[] 1048576
            $sb = New-Object System.Text.StringBuilder
            while ($true) {
                $res = $ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), [Threading.CancellationToken]::None).Result
                [void]$sb.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $res.Count))
                if ($res.EndOfMessage) { break }
            }
            $json = $sb.ToString() | ConvertFrom-Json
            if ($json.id -eq $id) { return $json }
            if ($json.id) { continue }
        }
    }

    [void](Rpc 1 'Emulation.setDeviceMetricsOverride' @{ width = 390; height = 844; deviceScaleFactor = 2; mobile = $true })
    [void](Rpc 2 'Page.enable' @{})
    [void](Rpc 3 'Page.navigate' @{ url = $Url })

    $expr = @'
(() => {
  const a = document.querySelector('.line.active');
  let p = null;
  if (a) {
    for (const s of a.querySelectorAll('.syl')) {
      const v = s.style.getPropertyValue('--p');
      if (v && v !== '0%' && v !== '100.00%' && v !== '100%') { p = v; break; }
    }
    if (p === null) {
      const first = a.querySelector('.syl');
      if (first) p = first.style.getPropertyValue('--p') || 'none';
    }
  }
  const st = document.getElementById('status');
  return JSON.stringify({
    at: new Date().toISOString().substring(11, 19),
    title: document.getElementById('title').textContent.slice(0, 28),
    line: a ? a.querySelector('.line-primary').textContent.slice(0, 26) : null,
    p,
    status: st ? st.textContent : null
  });
})()
'@

    $id = 10
    for ($i = 0; $i -lt $Samples; $i++) {
        $r = Rpc $id 'Runtime.evaluate' @{ expression = $expr; returnByValue = $true }
        $id++
        $lines.Add($r.result.result.value)
        Start-Sleep -Milliseconds $IntervalMs
    }
    $ws.Dispose()
}
finally {
    $lines | Set-Content $Out -Encoding utf8
    "LOG: $Out ($($lines.Count) samples)"
    try { $proc | Stop-Process -Force } catch {}
    Start-Sleep -Milliseconds 300
    try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
