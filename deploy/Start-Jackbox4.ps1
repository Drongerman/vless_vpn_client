param(
    [string]$GamePath = "",
    [int]$ProxyPort = 0
)
& "$PSScriptRoot\Start-Jackbox.ps1" -Pack 4 -GamePath $GamePath -ProxyPort $ProxyPort
