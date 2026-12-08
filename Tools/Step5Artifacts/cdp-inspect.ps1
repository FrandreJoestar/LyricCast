param(
    [string]$Url,
    [int]$Port = 9333
)

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-cdp-" + [guid]::NewGuid().ToString('N'))

$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
    "--headless=new", "--disable-gpu", "--mute-audio",
    "--user-data-dir=$ud", "--window-size=390,844",
    "--force-device-scale-factor=2",
    "--remote-debugging-port=$Port",
    $Url
)

Start-Sleep -Seconds 12

try {
    $targets = Invoke-RestMethod "http://127.0.0.1:$Port/json"
    $page = $targets | Where-Object { $_.type -eq 'page' -and $_.url -like '*41234*' } | Select-Object -First 1
    if (-not $page) { $page = $targets | Where-Object { $_.type -eq 'page' } | Select-Object -First 1 }
    if (-not $page) { "NO PAGE"; return }

    $ws = [System.Net.WebSockets.ClientWebSocket]::new()
    $ws.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait(5000) | Out-Null

    $expr = @'
(() => {
  const el = [...document.querySelectorAll('.line-primary')].find(e => e.textContent.includes('change'));
  if (!el) {
    return 'NO LINE; status=' + document.getElementById('status').textContent +
      '; lines=' + document.querySelectorAll('.line').length;
  }
  const r = el.getBoundingClientRect();
  const cs = getComputedStyle(el);
  return JSON.stringify({
    rect: [Math.round(r.left), Math.round(r.top), Math.round(r.width), Math.round(r.height)],
    clientW: el.clientWidth, scrollW: el.scrollWidth, clientH: el.clientHeight, scrollH: el.scrollHeight,
    whiteSpace: cs.whiteSpace, wordBreak: cs.wordBreak, overflowWrap: cs.overflowWrap, fontSize: cs.fontSize,
    trackW: document.getElementById('track').clientWidth,
    vpW: document.getElementById('viewport').clientWidth,
    stageW: document.getElementById('stage').clientWidth,
    html: el.innerHTML.slice(0, 260)
  });
})()
'@

    $msg = @{ id = 1; method = 'Runtime.evaluate'; params = @{ expression = $expr; returnByValue = $true } } | ConvertTo-Json -Depth 6 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
    $ws.SendAsync([ArraySegment[byte]]::new($bytes), [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait(5000) | Out-Null

    $buffer = New-Object byte[] 65536
    $result = $ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), [Threading.CancellationToken]::None).Result
    [Text.Encoding]::UTF8.GetString($buffer, 0, $result.Count)

    $ws.Dispose()
}
finally {
    try { $proc | Stop-Process -Force } catch {}
    Start-Sleep -Milliseconds 300
    try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
