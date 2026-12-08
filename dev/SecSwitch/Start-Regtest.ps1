#requires -Version 7.3
[CmdletBinding()]
param(
    [ValidateRange(1, 65535)]
    [int] $HttpPort = 14144,
    [ValidateRange(1, 65535)]
    [int] $AdvisoryPort = 8445,
    [switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$core = Join-Path $repository 'submodules/btcpayserver/BTCPayServer'
$compose = Join-Path $repository 'submodules/btcpayserver/BTCPayServer.Tests/docker-compose.yml'
$plugin = Join-Path $repository 'Plugins/BTCPayServer.Plugins.SecSwitch'
$project = "btcpay-secswitch-regtest-$HttpPort"
$state = Join-Path $PSScriptRoot ".local/$HttpPort"
$webRoot = Join-Path $state 'site'
$stagedPlugin = Join-Path $state 'site-plugin'
$composeArgs = @('compose', '-p', $project, '-f', $compose, '-f', (Join-Path $PSScriptRoot 'compose.local.yml'))
$advisoryOrigin = "https://localhost:$AdvisoryPort"
$node = (Get-Command node -CommandType Application | Select-Object -First 1).Source

if (!(Test-Path -LiteralPath $compose -PathType Leaf)) {
    throw 'Initialize the BTCPay Server submodule before starting the regtest lab.'
}
if ($HttpPort -eq $AdvisoryPort) {
    throw 'Use different ports for BTCPay Server and the advisory manager.'
}
foreach ($port in @($HttpPort, $AdvisoryPort)) {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
    try { $probe.Start() }
    catch { throw "Local port $port is already in use. Choose another HttpPort or AdvisoryPort." }
    finally { $probe.Stop() }
}

if (!$SkipBuild) {
    & dotnet build (Join-Path $plugin 'BTCPayServer.Plugins.SecSwitch.csproj') -c Debug -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Security Switch build failed.' }
}

$hostBuild = Join-Path $core 'bin/Debug/net10.0'
$hostAssembly = Join-Path $webRoot 'BTCPayServer.dll'
$pluginAssembly = Join-Path $plugin 'bin/Debug/net10.0/BTCPayServer.Plugins.SecSwitch.dll'
foreach ($assembly in @((Join-Path $hostBuild 'BTCPayServer.dll'), $pluginAssembly)) {
    if (!(Test-Path -LiteralPath $assembly -PathType Leaf)) { throw "Build output missing at $assembly." }
}

New-Item -ItemType Directory -Force -Path $webRoot, $stagedPlugin | Out-Null
Copy-Item -Path (Join-Path $hostBuild '*') -Destination $webRoot -Recurse -Force
$linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
foreach ($directory in @('wwwroot', 'Components')) {
    $link = Join-Path $webRoot $directory
    if (!(Test-Path -LiteralPath $link)) {
        New-Item -ItemType $linkType -Path $link -Target (Join-Path $core $directory) | Out-Null
    }
}
Copy-Item -Path (Join-Path (Split-Path -Parent $pluginAssembly) '*') -Destination $stagedPlugin -Recurse -Force
@{ DEBUG_PLUGINS = Join-Path $stagedPlugin (Split-Path -Leaf $pluginAssembly) } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $webRoot 'appsettings.dev.json') -Encoding utf8

& docker @composeArgs up -d --wait postgres nbxplorer
if ($LASTEXITCODE -ne 0) { throw 'Could not start the regtest containers.' }
$postgresPort = & docker @composeArgs port postgres 5432
if ($LASTEXITCODE -ne 0 -or $postgresPort -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'No loopback port found for regtest PostgreSQL.' }
$postgresPort = $Matches[1]
$nbxplorerPort = & docker @composeArgs port nbxplorer 32838
if ($LASTEXITCODE -ne 0 -or $nbxplorerPort -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'No loopback port found for regtest NBXplorer.' }
$nbxplorerPort = $Matches[1]

$stdout = Join-Path $state 'advisory.stdout.log'
$stderr = Join-Path $state 'advisory.stderr.log'
$advisoryProcessOptions = @{
    FilePath = $node
    ArgumentList = @('local.mts', '--port', $AdvisoryPort, '--state', ".local/$HttpPort/advisories")
    WorkingDirectory = $PSScriptRoot
    RedirectStandardOutput = $stdout
    RedirectStandardError = $stderr
    PassThru = $true
}
if ($IsWindows) { $advisoryProcessOptions.WindowStyle = 'Hidden' }
$advisory = Start-Process @advisoryProcessOptions
try {
    $ready = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    while (!$advisory.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        if (Select-String -Quiet -SimpleMatch -Pattern "Feed: $advisoryOrigin/advisories.json" -LiteralPath $stdout) {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if ($advisory.HasExited -or !$ready) {
        $reason = Get-Content -LiteralPath $stderr -Raw -ErrorAction SilentlyContinue
        throw "The local advisory manager did not start at $advisoryOrigin. $reason"
    }

    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:DOTNET_ENVIRONMENT = 'Development'
    $env:SECSWITCH_DEV_FEED_PORT = "$AdvisoryPort"
    $env:SECSWITCH_DEV_POLL_SECONDS = '5'
    $env:BTCPAY_NETWORK = 'regtest'
    $env:BTCPAY_CHAINS = 'btc'
    $env:BTCPAY_BIND = '127.0.0.1'
    $env:BTCPAY_PORT = "$HttpPort"
    $env:BTCPAY_HttpsUseDefaultCertificate = 'true'
    $env:BTCPAY_DATADIR = Join-Path $state 'data'
    $env:BTCPAY_PLUGINDIR = Join-Path $state 'plugins'
    $env:BTCPAY_POSTGRES = "User ID=postgres;Host=127.0.0.1;Port=$postgresPort;Database=btcpayserver"
    $env:BTCPAY_EXPLORERPOSTGRES = "User ID=postgres;Host=127.0.0.1;Port=$postgresPort;Database=nbxplorer"
    $env:BTCPAY_BTCEXPLORERURL = "http://127.0.0.1:$nbxplorerPort/"
    $env:BTCPAY_BTCEXPLORERCOOKIEFILE = '0'
    $env:BTCPAY_BTCPAYHOSTENABLED = 'false'
    Write-Host "BTCPay regtest https://localhost:$HttpPort/"
    Write-Host "Advisory management $advisoryOrigin/manage/"
    Write-Host "Docker Compose project $project"

    Push-Location -LiteralPath $webRoot
    try {
        & dotnet $hostAssembly
        if ($LASTEXITCODE -ne 0) { throw "BTCPay Server exited with code $LASTEXITCODE." }
    } finally { Pop-Location }
} finally {
    if (!$advisory.HasExited) { $advisory.Kill($true) }
    $advisory.Dispose()
}
