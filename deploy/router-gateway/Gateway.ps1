param(
    [ValidateSet('Start','Stop','Status','OpenFirewall','CloseFirewall')]
    [string]$Action = 'Status',
    [string]$Directory = (Join-Path $PSScriptRoot '..\..\out\router-gateway')
)
$ErrorActionPreference = 'Stop'
$gatewayDirectory = (Resolve-Path -LiteralPath $Directory).Path
$gatewaySettings = Get-Content -LiteralPath (Join-Path $gatewayDirectory 'gateway-settings.json') -Raw | ConvertFrom-Json
$gatewayBinary = Join-Path $gatewayDirectory 'router-gateway.exe'
$gatewayConfig = Join-Path $gatewayDirectory 'gateway.json'
$gatewayStatePath = Join-Path $gatewayDirectory 'process.json'
$gatewayRuleName = 'VlessVPN-RouterGateway-WireGuard'
$gatewayRuleGroup = 'VlessVPN Router Gateway'
$gatewayProfileName = 'Archer-AX55.conf'
if ($gatewaySettings.PSObject.Properties.Name -contains 'router_config_name') {
    $gatewayProfileName = $gatewaySettings.router_config_name
}

function Get-OwnedGateway {
    if (!(Test-Path -LiteralPath $gatewayStatePath)) { return $null }
    $gatewayState = Get-Content -LiteralPath $gatewayStatePath -Raw | ConvertFrom-Json
    $gatewayProcess = Get-Process -Id $gatewayState.Id -ErrorAction SilentlyContinue
    if ($null -eq $gatewayProcess) { return $null }
    if ($gatewayProcess.Path -ne $gatewayBinary -or
        $gatewayProcess.StartTime.ToUniversalTime().Ticks.ToString() -ne $gatewayState.StartedUtcTicks) {
        throw 'Stored PID belongs to another process; refusing to manage it.'
    }
    return $gatewayProcess
}

if ($Action -in @('OpenFirewall','CloseFirewall')) {
    $gatewayPrincipal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (!$gatewayPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this firewall action from PowerShell opened as Administrator. No changes were made.'
    }
    $gatewayRule = Get-NetFirewallRule -Name $gatewayRuleName -ErrorAction SilentlyContinue
    if ($null -ne $gatewayRule -and $gatewayRule.Group -ne $gatewayRuleGroup) {
        throw 'A firewall rule with this name belongs to another configuration.'
    }
    if ($Action -eq 'CloseFirewall') {
        if ($null -ne $gatewayRule) { $gatewayRule | Disable-NetFirewallRule | Out-Null }
        Write-Output 'Gateway firewall rule disabled.'
        return
    }
    if ($null -eq $gatewayRule) {
        New-NetFirewallRule -Name $gatewayRuleName -DisplayName 'VlessVPN: WireGuard from home router' `
            -Group $gatewayRuleGroup -Direction Inbound -Action Allow -Enabled True -Profile Any `
            -Program $gatewayBinary -Protocol UDP -LocalPort $gatewaySettings.port `
            -LocalAddress $gatewaySettings.listen_ip -RemoteAddress $gatewaySettings.router_ip | Out-Null
    } else {
        $gatewayRule | Set-NetFirewallRule -Enabled True -Action Allow -Profile Any | Out-Null
        $gatewayRule | Get-NetFirewallPortFilter | Set-NetFirewallPortFilter -Protocol UDP -LocalPort $gatewaySettings.port | Out-Null
        $gatewayRule | Get-NetFirewallAddressFilter | Set-NetFirewallAddressFilter `
            -LocalAddress $gatewaySettings.listen_ip -RemoteAddress $gatewaySettings.router_ip | Out-Null
        $gatewayRule | Get-NetFirewallApplicationFilter | Set-NetFirewallApplicationFilter -Program $gatewayBinary | Out-Null
    }
    Write-Output ('Allowed UDP {0}:{1} only from router {2}.' -f $gatewaySettings.listen_ip,$gatewaySettings.port,$gatewaySettings.router_ip)
    return
}

$gatewayProcess = Get-OwnedGateway
if ($Action -eq 'Stop') {
    if ($null -ne $gatewayProcess) { Stop-Process -Id $gatewayProcess.Id }
    Write-Output 'Router gateway stopped. Desktop VPN was not changed.'
    return
}
if ($Action -eq 'Start' -and $null -eq $gatewayProcess) {
    $gatewayActualHash = (Get-FileHash -LiteralPath $gatewayBinary -Algorithm SHA256).Hash
    if ($gatewayActualHash -ne $gatewaySettings.binary_sha256) { throw 'Gateway binary checksum mismatch.' }
    $gatewayLocalAddresses = [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
        ForEach-Object { $_.GetIPProperties().UnicastAddresses } | ForEach-Object { $_.Address.ToString() }
    if ($gatewaySettings.listen_ip -notin $gatewayLocalAddresses) {
        throw 'PC LAN address changed; regenerate the gateway/router configs before starting.'
    }
    $gatewaySocket = [Net.Sockets.TcpClient]::new()
    try { $gatewaySocket.Connect('127.0.0.1',[int]$gatewaySettings.socks_port) }
    finally { $gatewaySocket.Dispose() }
    & $gatewayBinary check -c $gatewayConfig
    if ($LASTEXITCODE -ne 0) { throw 'Invalid gateway configuration.' }
    $gatewayProcess = Start-Process -FilePath $gatewayBinary `
        -ArgumentList @('run','-c',('"{0}"' -f $gatewayConfig)) `
        -WorkingDirectory $gatewayDirectory -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $gatewayDirectory 'stdout.log') `
        -RedirectStandardError (Join-Path $gatewayDirectory 'stderr.log')
    $gatewayState = @{ Id=$gatewayProcess.Id; StartedUtcTicks=$gatewayProcess.StartTime.ToUniversalTime().Ticks.ToString() }
    $gatewayState | ConvertTo-Json | Set-Content -LiteralPath $gatewayStatePath -Encoding UTF8
    Start-Sleep -Milliseconds 800
    if ($gatewayProcess.HasExited) { throw 'Gateway exited; inspect gateway.log and stderr.log.' }
}
[pscustomobject]@{
    Running = ($null -ne $gatewayProcess)
    ProcessId = $(if ($null -ne $gatewayProcess) { $gatewayProcess.Id } else { $null })
    WireGuardEndpoint = ('{0}:{1}' -f $gatewaySettings.listen_ip,$gatewaySettings.port)
    RouterConfig = (Join-Path $gatewayDirectory $gatewayProfileName)
    Upstream = ('SOCKS5 127.0.0.1:{0}' -f $gatewaySettings.socks_port)
}
