param(
    [ValidateSet(4, 6)]
    [int]$Pack = 4,
    [string]$GamePath = '',
    [int]$ProxyPort = 0
)

$ErrorActionPreference = 'Stop'
if (-not $GamePath) {
    $GamePath = "D:\Program Files\Steam\steamapps\common\The Jackbox Party Pack $Pack\The Jackbox Party Pack $Pack.exe"
}
$steamAppId = @{ 4 = '610180'; 6 = '1005300' }[$Pack]
if (-not (Test-Path -LiteralPath $GamePath -PathType Leaf)) {
    throw "Jackbox Party Pack $Pack was not found: $GamePath"
}
if ($ProxyPort -eq 0) {
    $settingsPath = Join-Path $env:APPDATA 'VlessVPN\settings.json'
    $ProxyPort = [int]((Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json).HttpPort)
}
if ($ProxyPort -lt 1 -or $ProxyPort -gt 65535) { throw 'Invalid local proxy port.' }

$existing = Get-Process -Name "The Jackbox Party Pack $Pack" -ErrorAction SilentlyContinue
if ($existing) { throw "Jackbox $Pack is already running. Close the game before using this launcher." }

# Check the endpoint before opening the game. No system proxy/VPN changes.
$client = New-Object System.Net.Sockets.TcpClient
try {
    $pending = $client.ConnectAsync('127.0.0.1', $ProxyPort)
    if (-not $pending.Wait(2000)) { throw 'VPN proxy is not responding. Connect VlessVPN first.' }
    $pending.GetAwaiter().GetResult() | Out-Null
} finally { $client.Dispose() }

$info = New-Object System.Diagnostics.ProcessStartInfo
$info.FileName = $GamePath
$info.WorkingDirectory = Split-Path -LiteralPath $GamePath
$info.UseShellExecute = $false
# libwebsockets expects host:port; libcurl accepts that HTTP proxy format too.
# These variables belong only to this game and its children, not to Windows/Zoom.
$info.EnvironmentVariables['http_proxy'] = "127.0.0.1:$ProxyPort"
$info.EnvironmentVariables['https_proxy'] = "http://127.0.0.1:$ProxyPort"
$info.EnvironmentVariables['all_proxy'] = "http://127.0.0.1:$ProxyPort"
$info.EnvironmentVariables['no_proxy'] = ''
$info.EnvironmentVariables['SteamAppId'] = $steamAppId
$info.EnvironmentVariables['SteamGameId'] = $steamAppId
$process = [System.Diagnostics.Process]::Start($info)
Write-Output "Jackbox $Pack started: PID=$($process.Id), game proxy=127.0.0.1:$ProxyPort"
$process.Dispose()
