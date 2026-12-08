param(
    [string]$HostAddr = "192.168.1.108:41234",
    [string]$Config = "C:\Users\Frandre\AppData\Local\Packages\37412.BetterLyrics_rd1g0rsrrtxw8\LocalState\plugins\LyricCast.Plugin\config\config.json",
    [int]$Seconds = 70,
    [int]$Clients = 2,
    [string]$Out = "e:\GitRepo\LyricCast\Tools\Step5Artifacts\lifecycle-client.log"
)

& "e:\GitRepo\LyricCast\Tools\ClientProbe\bin\Release\net10.0\ClientProbe.exe" $HostAddr --config $Config $Seconds $Clients *> $Out
