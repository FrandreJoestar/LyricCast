param([int]$Port=9370,[string]$Mode='portrait',[string]$Out='shot.png',[int]$Wait=6,[string]$Url='http://127.0.0.1:41234/?diag=1')
$edge="C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$ud=Join-Path $env:TEMP ("lc-shot-"+[guid]::NewGuid().ToString('N'))
$w=390;$h=844
if($Mode -eq 'landscape'){$w=1000;$h=520}
$p=Start-Process -FilePath $edge -PassThru -ArgumentList @("--headless=new","--disable-gpu","--mute-audio","--hide-scrollbars","--user-data-dir=$ud","--window-size=$w,$h","--remote-debugging-port=$Port","about:blank")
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
 [void](Rpc 2 'Emulation.setDeviceMetricsOverride' @{width=$w;height=$h;deviceScaleFactor=2;mobile=($Mode -eq 'portrait')})
 $base = $Url -replace '[?].*$',''
 [void](Rpc 3 'Page.navigate' @{url=$base})
 Start-Sleep -Seconds 4
 $pair=@'
(async()=>{const h={'X-LyricCast-Admin':'1'};let r=await fetch('/api/state',{cache:'no-store'});
if(r.status===401){const pr=await fetch('/api/admin/pairing/regenerate',{method:'POST',headers:h,cache:'no-store'});const p=await pr.json();
await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:p.code.replace('-',''),deviceName:'Shot'})});}
return 1;})()
'@
 [void](Rpc 4 'Runtime.evaluate' @{expression=$pair;awaitPromise=$true;returnByValue=$true})
 [void](Rpc 5 'Page.navigate' @{url=$Url})
 Start-Sleep -Seconds $Wait
 $sh=Rpc 6 'Page.captureScreenshot' @{format='png';fromSurface=$true}
 if($sh.result.data){[IO.File]::WriteAllBytes($Out,[Convert]::FromBase64String($sh.result.data)); "SHOT: $Out ($((Get-Item $Out).Length) bytes)"} else {"SHOT FAILED"}
 $st=Rpc 7 'Runtime.evaluate' @{expression="JSON.stringify({status:(document.getElementById('status')||{}).textContent,lines:document.querySelectorAll('.line').length,active:(document.querySelector('.line.active')||{}).dataset?.i})";returnByValue=$true}
 "STATE: $($st.result.result.value)"
} finally { try{$p|Stop-Process -Force}catch{}; Start-Sleep -Milliseconds 200; try{Remove-Item $ud -Recurse -Force -ErrorAction SilentlyContinue}catch{} }
