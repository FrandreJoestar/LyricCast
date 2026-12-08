param(
    [int]$Seconds = 80,
    [int]$Port = 41234,
    [string]$Out = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\port-probe.log"
)

"start $(Get-Date -Format o) port=$Port" | Out-File $Out -Encoding utf8
$end = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $end) {
    $ok = $false
    try {
        $client = New-Object System.Net.Sockets.TcpClient
        $task = $client.ConnectAsync('127.0.0.1', $Port)
        if ($task.Wait(300)) { $ok = $client.Connected }
        $client.Close()
    } catch { }
    "{0:HH:mm:ss.fff} port{1}={2}" -f (Get-Date), $Port, $ok | Out-File $Out -Append -Encoding utf8
    Start-Sleep -Milliseconds 500
}
"end $(Get-Date -Format o)" | Out-File $Out -Append -Encoding utf8
