param(
    [Parameter(Mandatory = $true)][string]$Url,
    [int]$Port = 9337,
    [int]$Samples = 70,
    [int]$IntervalMs = 1500,
    [string]$Out = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\seekcheck.log"
)

# 验证 Seek 后逐字状态：aheadFilled 必须为 0（目标位置之后的歌词不能保持绿色），
# behindUnfilled 必须为 0（目标位置之前的歌词必须全部播放完成）。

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
  const all = [...document.querySelectorAll('.line')];
  const activeIdx = all.findIndex(n => n.classList.contains('active'));
  let filled = 0, partial = 0, aheadFilled = 0, behindUnfilled = 0;
  all.forEach((n, i) => {
    for (const s of n.querySelectorAll('.syl')) {
      const v = parseFloat(s.style.getPropertyValue('--p')) || 0;
      const isFilled = v >= 99.5;
      if (isFilled) filled++;
      if (v > 0 && v < 99.5) partial++;
      if (activeIdx >= 0 && i > activeIdx && isFilled) aheadFilled++;
      if (activeIdx >= 0 && i < activeIdx && v < 99.5) behindUnfilled++;
    }
  });
  const a = activeIdx >= 0 ? all[activeIdx] : null;
  const st = document.getElementById('status');
  return JSON.stringify({
    at: new Date().toISOString().substring(11, 19),
    activeIdx,
    line: a ? a.querySelector('.line-primary').textContent.slice(0, 30) : null,
    filled, partial, aheadFilled, behindUnfilled,
    totalLines: all.length,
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
