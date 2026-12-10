param(
    [string]$BaseUrl = "http://127.0.0.1:41234",
    [int]$Port = 9346,
    [int]$Seconds = 180,
    [string]$Out = "e:\GitRepo\LyricCast\Tools\PlaybackClockDiagnostics\diag-run.csv"
)

# Phase-2 diagnostic driver: opens the real LyricCast page with ?diag=1,
# pairs a throwaway device (so no token in the URL is needed), plays for
# $Seconds, then dumps window.__lcDiag (summary + CSV).
# Read-only: does not change playback clock behaviour.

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

    $script:rpcId = 10
    function Invoke-Js([string]$expression) {
        $script:rpcId++
        $r = Rpc $script:rpcId 'Runtime.evaluate' @{ expression = $expression; returnByValue = $true; awaitPromise = $true }
        return $r.result.result.value
    }

    [void](Rpc 1 'Emulation.setDeviceMetricsOverride' @{ width = 390; height = 844; deviceScaleFactor = 2; mobile = $true })
    [void](Rpc 2 'Page.enable' @{})

    # 1) open the page once to obtain the HttpOnly device cookie via pairing
    [void](Rpc 3 'Page.navigate' @{ url = "$BaseUrl/" })
    Start-Sleep -Seconds 4

    $pairScript = @'
(async () => {
  const adminHeaders = { 'X-LyricCast-Admin': '1', 'Accept': 'application/json' };
  try {
    let r = await fetch('/api/state', { cache: 'no-store' });
    if (r.status === 401) {
      const pr = await fetch('/api/admin/pairing/regenerate', { method: 'POST', headers: adminHeaders, cache: 'no-store' });
      const pairing = await pr.json();
      if (!pairing.code) return JSON.stringify({ step: 'no_code', state: pairing.state });
      const raw = pairing.code.replace('-', '');
      const resp = await fetch('/api/pair', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code: raw, deviceName: 'CDP Diag' })
      });
      if (!resp.ok) return JSON.stringify({ step: 'pair_failed', status: resp.status });
      r = await fetch('/api/state', { cache: 'no-store' });
    }
    return JSON.stringify({ step: 'auth', stateStatus: r.status });
  } catch (e) {
    return JSON.stringify({ step: 'error', error: String(e) });
  }
})()
'@
    "PAIR: $(Invoke-Js $pairScript)"

    # 2) reload with diagnostics enabled (cookie is now present, query preserved)
    [void](Rpc 4 'Page.navigate' @{ url = "$BaseUrl/?diag=1" })
    Start-Sleep -Seconds 4

    $probe = Invoke-Js "JSON.stringify({ diag: !!window.__lcDiag, status: (document.getElementById('status')||{}).textContent, lines: document.querySelectorAll('.line').length })"
    "READY: $probe"

    "collecting $Seconds s ..."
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
