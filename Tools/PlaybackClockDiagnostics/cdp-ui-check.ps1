param([int]$Port=9374,[string]$Url='http://127.0.0.1:41234/?diag=1')
$edge="C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud=Join-Path $env:TEMP ("lc-fps-"+[guid]::NewGuid().ToString('N'))
$p=Start-Process -FilePath $edge -PassThru -ArgumentList @("--headless=new","--disable-gpu","--mute-audio","--user-data-dir=$ud","--window-size=390,844","--remote-debugging-port=$Port","about:blank")
try{
 Start-Sleep -Seconds 3
 $page=(Invoke-RestMethod "http://127.0.0.1:$Port/json")|Where-Object{$_.type -eq 'page'}|Select-Object -First 1
 $ws=[System.Net.WebSockets.ClientWebSocket]::new(); $ws.ConnectAsync([Uri]$page.webSocketDebuggerUrl,[Threading.CancellationToken]::None).Wait(5000)|Out-Null
 function Rpc([int]$id,[string]$m,$pr){ $msg=@{id=$id;method=$m;params=$pr}|ConvertTo-Json -Depth 12 -Compress; $b=[Text.Encoding]::UTF8.GetBytes($msg)
  $ws.SendAsync([ArraySegment[byte]]::new($b),[System.Net.WebSockets.WebSocketMessageType]::Text,$true,[Threading.CancellationToken]::None).Wait(5000)|Out-Null
  while($true){ $buf=New-Object byte[] 8388608; $sb=New-Object System.Text.StringBuilder
   while($true){ $r=$ws.ReceiveAsync([ArraySegment[byte]]::new($buf),[Threading.CancellationToken]::None).Result; [void]$sb.Append([Text.Encoding]::UTF8.GetString($buf,0,$r.Count)); if($r.EndOfMessage){break} }
   $j=$sb.ToString()|ConvertFrom-Json; if($j.id -eq $id){return $j} } }
 [void](Rpc 1 'Page.enable' @{})
 [void](Rpc 2 'Emulation.setDeviceMetricsOverride' @{width=390;height=844;deviceScaleFactor=2;mobile=$true})
 $base = $Url -replace '[?].*$',''
 [void](Rpc 3 'Page.navigate' @{url=$base})
 Start-Sleep -Seconds 4
 if ($true) { } # 夹具无需配对；下面这段在真实宿主上才会生效
 $pair=@'
(async()=>{const h={'X-LyricCast-Admin':'1'};let r=await fetch('/api/state',{cache:'no-store'});
if(r.status===401){const pr=await fetch('/api/admin/pairing/regenerate',{method:'POST',headers:h,cache:'no-store'});const p=await pr.json();
await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:p.code.replace('-',''),deviceName:'Fps'})});}
return 1;})()
'@
 [void](Rpc 4 'Runtime.evaluate' @{expression=$pair;awaitPromise=$true;returnByValue=$true})
 # 在文档加载前就注入错误捕获，否则初始化阶段的异常抓不到
 $errHook = @'
(() => {
  window.__lcErrors = [];
  addEventListener('error', e => window.__lcErrors.push(String(e.message)));
  addEventListener('unhandledrejection', e => window.__lcErrors.push(String(e.reason)));
})()
'@
 [void](Rpc 4 'Page.addScriptToEvaluateOnNewDocument' @{ source = $errHook })
 [void](Rpc 5 'Page.navigate' @{url=$Url})
 Start-Sleep -Seconds 6
 $fps=@'
new Promise(async (res) => {
  const errs = (window.__lcErrors || []).slice();
  window.addEventListener('error', e => errs.push(String(e.message)));
  window.addEventListener('unhandledrejection', e => errs.push(String(e.reason)));
  let n = 0; const t0 = performance.now();
  const tick = () => { n++; if (performance.now() - t0 < 3000) requestAnimationFrame(tick); else { const ms = performance.now() - t0;
    res(JSON.stringify({ fps: +(n / (ms / 1000)).toFixed(1), lines: document.querySelectorAll('.line').length,
      blurred: [...document.querySelectorAll('.line')].filter(e => getComputedStyle(e).filter !== 'none').length,
      hidden: [...document.querySelectorAll('.line')].filter(e => getComputedStyle(e).visibility === 'hidden').length,
      errors: errs })); } };
  requestAnimationFrame(tick);
})
'@
 $r=Rpc 6 'Runtime.evaluate' @{expression=$fps;awaitPromise=$true;returnByValue=$true}
 "FPS: $($r.result.result.value)"
} finally { try{$p|Stop-Process -Force}catch{}; Start-Sleep -Milliseconds 200; try{Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue}catch{} }
