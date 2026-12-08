param(
    [Parameter(Mandatory = $true)][string]$Token,
    [int]$Port = 41234,
    [int]$Seconds = 55
)

# 测试辅助：完成 WebSocket 握手后完全不读不写，模拟手机进入后台/断网的无响应客户端。
$client = [System.Net.Sockets.TcpClient]::new()
$client.Connect('127.0.0.1', $Port)
$stream = $client.GetStream()

$keyBytes = [guid]::NewGuid().ToByteArray()[0..15]
$key = [Convert]::ToBase64String($keyBytes)

$request = "GET /ws?token=$Token HTTP/1.1`r`n" +
           "Host: 127.0.0.1:$Port`r`n" +
           "Upgrade: websocket`r`n" +
           "Connection: Upgrade`r`n" +
           "Sec-WebSocket-Key: $key`r`n" +
           "Sec-WebSocket-Version: 13`r`n`r`n"

$bytes = [Text.Encoding]::ASCII.GetBytes($request)
$stream.Write($bytes, 0, $bytes.Length)
$stream.Flush()

Start-Sleep -Seconds $Seconds
$client.Close()
