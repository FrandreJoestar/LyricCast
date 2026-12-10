param(
    [string]$BaseUrl = "http://127.0.0.1:41234",
    [int]$Port = 9350,
    [int]$Seconds = 120,
    [int]$NetLatencyMs = 40,     # 单向模拟时延（RTT ≈ 2x）
    [int]$ClockSkewMs = -350,    # 手机墙钟相对电脑的偏差（负=手机慢）
    [string]$Out = "e:\GitRepo\LyricCast\Tools\PlaybackClockDiagnostics\diag-phone-sim.csv"
)

# 复现真机条件：手机墙钟偏差数百毫秒 + Wi-Fi 单向时延 + 抖动。
# 用于验证「到达延迟补偿」在 skew 为负时仍然生效（修复前会被静默关闭）。

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud = Join-Path $env:TEMP ("lc-cdp-" + [guid]::NewGuid().ToString('N'))

$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
    "--headless=new", "--disable-gpu", "--mute-audio", "--hide-scrollbars",
    "--user-data-dir=$ud", "--window-size=390,844",
    "--remote-debugging-port=$Port", "about:blank"
)

$summaryText = ""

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
            $buffer = New-Object byte[] 8388608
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

    $script:rpcId = 100
    function Invoke-Js([string]$expression) {
        $script:rpcId++
        $r = Rpc $script:rpcId 'Runtime.evaluate' @{ expression = $expression; returnByValue = $true; awaitPromise = $true }
        return $r.result.result.value
    }

    [void](Rpc 1 'Emulation.setDeviceMetricsOverride' @{ width = 390; height = 844; deviceScaleFactor = 2; mobile = $true })
    [void](Rpc 2 'Page.enable' @{})
    [void](Rpc 3 'Network.enable' @{})

    # 1) 先取配对 Cookie（正常网络）
    [void](Rpc 4 'Page.navigate' @{ url = "$BaseUrl/" })
    Start-Sleep -Seconds 4

    $pairScript = @'
(async () => {
  const adminHeaders = { 'X-LyricCast-Admin': '1', 'Accept': 'application/json' };
  try {
    let r = await fetch('/api/state', { cache: 'no-store' });
    if (r.status === 401) {
      const pr = await fetch('/api/admin/pairing/regenerate', { method: 'POST', headers: adminHeaders, cache: 'no-store' });
      const pairing = await pr.json();
      if (!pairing.code) return JSON.stringify({ step: 'no_code' });
      const resp = await fetch('/api/pair', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code: pairing.code.replace('-', ''), deviceName: 'CDP PhoneSim' })
      });
      if (!resp.ok) return JSON.stringify({ step: 'pair_failed', status: resp.status });
      r = await fetch('/api/state', { cache: 'no-store' });
    }
    return JSON.stringify({ step: 'auth', stateStatus: r.status });
  } catch (e) { return JSON.stringify({ step: 'error', error: String(e) }); }
})()
'@
    "PAIR: $(Invoke-Js $pairScript)"

    # 2) 注入墙钟偏移 + 网络时延，然后带 ?diag=1 重新加载
    $inject = @"
(() => {
  const skew = $ClockSkewMs;
  const realNow = Date.now.bind(Date);
  Date.now = () => realNow() + skew;
  return 'clock offset injected: ' + skew + 'ms';
})()
"@
    [void](Rpc 5 'Page.addScriptToEvaluateOnNewDocument' @{ source = $inject })
    [void](Rpc 6 'Network.emulateNetworkConditions' @{
        offline = $false; latency = $NetLatencyMs; downloadThroughput = 20000000; uploadThroughput = 20000000
    })

    [void](Rpc 7 'Page.navigate' @{ url = "$BaseUrl/?diag=1" })
    Start-Sleep -Seconds 4

    "READY: $(Invoke-Js "JSON.stringify({ href: location.href, title: document.title, diag: !!window.__lcDiag, status: (document.getElementById('status')||{}).textContent, hasLines: document.querySelectorAll('.line').length > 0 })")"
    "simulating: clockSkew=${ClockSkewMs}ms netLatency=${NetLatencyMs}ms for $Seconds s ..."

    Start-Sleep -Seconds $Seconds

    $summaryText = Invoke-Js "window.__lcDiag ? JSON.stringify(window.__lcDiag.summary(), null, 2) : 'NO DIAG'"
    $csvText = Invoke-Js "window.__lcDiag ? window.__lcDiag.toCsv() : ''"

    if ($csvText) {
        Set-Content -Path $Out -Value $csvText -Encoding utf8
        "CSV: $Out ($((Get-Item $Out).Length) bytes)"
    }

    $ws.Dispose()
}
finally {
    if ($summaryText) { $summaryText }
    "SUMMARY_END"
    try { $proc | Stop-Process -Force } catch {}
    Start-Sleep -Milliseconds 300
    try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
