param(
    [string]$Url,
    [int]$Port = 9334,
    [int]$Width = 390,
    [int]$Height = 844,
    [switch]$Mobile,
    [string]$Out = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\mobile.png"
)

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-cdp-" + [guid]::NewGuid().ToString('N'))

$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
    "--headless=new", "--disable-gpu", "--mute-audio", "--hide-scrollbars",
    "--user-data-dir=$ud", "--window-size=900,1000",
    "--remote-debugging-port=$Port",
    "about:blank"
)

try {
    Start-Sleep -Seconds 4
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
                $seg = [ArraySegment[byte]]::new($buffer)
                $res = $ws.ReceiveAsync($seg, [Threading.CancellationToken]::None).Result
                [void]$sb.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $res.Count))
                if ($res.EndOfMessage) { break }
            }

            $json = $sb.ToString() | ConvertFrom-Json
            if ($json.id -eq $id) { return $json }
            if ($json.id) { continue }   # 其他命令的响应
            # 事件消息（无 id）忽略
        }
    }

    [void](Rpc 1 'Emulation.setDeviceMetricsOverride' @{
        width = $Width; height = $Height; deviceScaleFactor = 2; mobile = [bool]$Mobile
    })

    [void](Rpc 2 'Page.enable' @{})
    [void](Rpc 3 'Page.navigate' @{ url = $Url })

    Start-Sleep -Seconds 12

    $expr = @'
(() => {
  const lines = [...document.querySelectorAll('.line')];
  const primaries = [...document.querySelectorAll('.line-primary')];
  const over = primaries.filter(e => e.scrollWidth > e.clientWidth + 1).length;
  const active = document.querySelector('.line.active');
  const meta = document.querySelector('.meta');
  const ident = document.querySelector('.ident');
  const top = document.querySelector('.top');
  const mr = meta ? meta.getBoundingClientRect() : null;
  return JSON.stringify({
    innerW: innerWidth, innerH: innerHeight, dpr: devicePixelRatio,
    lines: lines.length,
    overflowLines: over,
    maxScrollW: Math.max(0, ...primaries.map(e => e.scrollWidth)),
    maxClientW: Math.max(0, ...primaries.map(e => e.clientWidth)),
    activeText: active ? active.querySelector('.line-primary').textContent.slice(0, 40) : null,
    status: document.getElementById('status') ? document.getElementById('status').textContent : null,
    firstLine: primaries[0] ? primaries[0].textContent.slice(0, 40) : null,
    meta: meta ? { cw: meta.clientWidth, sw: meta.scrollWidth, left: Math.round(mr.left), right: Math.round(mr.right) } : null,
    ident: ident ? { cw: ident.clientWidth } : null,
    top: top ? { cw: top.clientWidth } : null
  });
})()
'@

    $eval = Rpc 4 'Runtime.evaluate' @{ expression = $expr; returnByValue = $true }
    "DIAG: $($eval.result.result.value)"

    $shot = Rpc 5 'Page.captureScreenshot' @{ format = 'png'; fromSurface = $true }
    if ($shot.result.data) {
        [IO.File]::WriteAllBytes($Out, [Convert]::FromBase64String($shot.result.data))
        "SAVED: $Out ($((Get-Item $Out).Length) bytes)"
    } else {
        "SHOT FAILED: $($shot | ConvertTo-Json -Depth 5 -Compress)"
    }

    $ws.Dispose()
}
finally {
    try { $proc | Stop-Process -Force } catch {}
    Start-Sleep -Milliseconds 300
    try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
