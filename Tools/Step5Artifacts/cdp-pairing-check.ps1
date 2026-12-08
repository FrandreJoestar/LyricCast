param(
    [string]$Url = "http://127.0.0.1:41234/",
    [int]$Port = 9345,
    [string]$PairShot = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\step9-phone-pairing.png",
    [string]$ConnectedShot = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\step9-phone-connected.png"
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
            $buffer = New-Object byte[] 2097152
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

    $script:rpcId = 10
    function Invoke-Js([string]$expression) {
        $script:rpcId++
        $r = Rpc $script:rpcId 'Runtime.evaluate' @{ expression = $expression; returnByValue = $true; awaitPromise = $true }
        return $r.result.result.value
    }

    function Save-Shot([string]$path) {
        $script:rpcId++
        $shot = Rpc $script:rpcId 'Page.captureScreenshot' @{ format = 'png'; fromSurface = $true }
        if ($shot.result.data) {
            [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($shot.result.data))
            "SAVED: $path ($((Get-Item $path).Length) bytes)"
        } else {
            "SHOT FAILED: $path"
        }
    }

    [void](Rpc 1 'Emulation.setDeviceMetricsOverride' @{
        width = 390; height = 844; deviceScaleFactor = 2; mobile = $true
    })
    [void](Rpc 2 'Page.enable' @{})
    [void](Rpc 3 'Page.navigate' @{ url = $Url })

    Start-Sleep -Seconds 5

    $diag = @'
(() => {
  const panel = document.getElementById('pairPanel');
  const st = document.getElementById('status');
  return JSON.stringify({
    step: 'first-visit',
    panelVisible: panel ? !panel.classList.contains('hidden') : null,
    status: st ? st.textContent : null,
    lines: document.querySelectorAll('.line').length,
    title: document.getElementById('title').textContent
  });
})()
'@
    "DIAG1: $(Invoke-Js $diag)"
    Save-Shot $PairShot

    # 通过页面自身的同源管理接口读取配对码，再填写表单并点击配对（等价于用户输入）
    $pairScript = @'
(async () => {
  const adminHeaders = { 'X-LyricCast-Admin': '1', 'Accept': 'application/json' };
  const pairingResponse = await fetch('/api/admin/pairing', { headers: adminHeaders, cache: 'no-store' });
  const pairing = await pairingResponse.json();
  if (!pairing.code) return JSON.stringify({ error: 'no_active_code', state: pairing.state });

  document.getElementById('code').value = pairing.code;
  document.getElementById('deviceName').value = 'CDP Phone';
  document.getElementById('pair').click();

  for (let i = 0; i < 40; i++) {
    await new Promise(r => setTimeout(r, 250));
    const panel = document.getElementById('pairPanel');
    if (panel && panel.classList.contains('hidden')) break;
  }

  const stateResponse = await fetch('/api/state', { cache: 'no-store' });
  const st = document.getElementById('status');
  return JSON.stringify({
    step: 'paired',
    stateStatus: stateResponse.status,
    panelVisible: !document.getElementById('pairPanel').classList.contains('hidden'),
    status: st ? st.textContent : null,
    lines: document.querySelectorAll('.line').length,
    codeFormat: pairing.code.length
  });
})()
'@
    "DIAG2: $(Invoke-Js $pairScript)"
    Save-Shot $ConnectedShot

    # 同一浏览器重新加载：应保持已配对状态
    [void](Rpc 60 'Page.navigate' @{ url = $Url })
    Start-Sleep -Seconds 5
    $reloadDiag = @'
(() => JSON.stringify({
  step: 'reload',
  panelVisible: !document.getElementById('pairPanel').classList.contains('hidden'),
  status: document.getElementById('status').textContent,
  lines: document.querySelectorAll('.line').length
}))()
'@
    "DIAG3: $(Invoke-Js $reloadDiag)"

    # 从本机管理接口撤销该设备，页面应回到配对状态
    $revokeScript = @'
(async () => {
  const headers = { 'X-LyricCast-Admin': '1', 'Accept': 'application/json' };
  const listResponse = await fetch('/api/admin/devices', { headers, cache: 'no-store' });
  const list = await listResponse.json();
  const devices = Array.isArray(list.devices) ? list.devices : [];
  const target = devices.find(d => d.name === 'CDP Phone');

  if (!target) return JSON.stringify({ step: 'revoke', error: 'device_not_found', count: devices.length });

  const revokeResponse = await fetch('/api/admin/devices/revoke', {
    method: 'POST',
    headers: Object.assign({ 'Content-Type': 'application/json' }, headers),
    body: JSON.stringify({ deviceId: target.id })
  });

  for (let i = 0; i < 40; i++) {
    await new Promise(r => setTimeout(r, 250));
    const panel = document.getElementById('pairPanel');
    if (panel && !panel.classList.contains('hidden')) break;
  }

  return JSON.stringify({
    step: 'revoked',
    revokeStatus: revokeResponse.status,
    panelVisible: !document.getElementById('pairPanel').classList.contains('hidden'),
    status: document.getElementById('status').textContent,
    lines: document.querySelectorAll('.line').length
  });
})()
'@
    "DIAG4: $(Invoke-Js $revokeScript)"

    $ws.Dispose()
}
finally {
    try { $proc | Stop-Process -Force } catch {}
    Start-Sleep -Milliseconds 300
    try { Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
