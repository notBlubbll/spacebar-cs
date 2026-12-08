param(
    [string]$SqlServer = '(localdb)\MSSQLLocalDB',
    [string]$Database = $(throw "Pass -Database"),
    [string]$ScratchRoot = $env:TEMP
)
$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$scratch = New-Item -ItemType Directory -Force -Path (Join-Path $ScratchRoot ("spacebar-live-" + [guid]::NewGuid().ToString('N')))
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()
$origin = "http://127.0.0.1:$port"
$env:ConnectionStrings__Spacebar = "Server=$SqlServer;Initial Catalog=$Database;Integrated Security=true;TrustServerCertificate=true"
$env:ASPNETCORE_URLS = $origin
$env:Spacebar__PublicOrigin = $origin
$env:STORAGE_LOCATION = Join-Path $scratch 'files'
$env:Logging__LogLevel__Default = 'Warning'
$proc = Start-Process dotnet -ArgumentList @('bin/Debug/net11.0/Spacebar.Server.dll') -WorkingDirectory $repoRoot -PassThru -NoNewWindow `
    -RedirectStandardError (Join-Path $scratch 'err.txt') -RedirectStandardOutput (Join-Path $scratch 'out.txt')
try {
    $until = [datetime]::UtcNow.AddSeconds(150)
    $ready = $false
    while ([datetime]::UtcNow -lt $until -and !$proc.HasExited) {
        try { $null = Invoke-WebRequest "$origin/cdn/ping" -TimeoutSec 2 -UseBasicParsing; $ready = $true; break } catch { Start-Sleep -Milliseconds 250 }
    }
    if ($proc.HasExited -or !$ready) {
        Write-Warning '--- stdout ---'; Get-Content (Join-Path $scratch 'out.txt') -ErrorAction SilentlyContinue
        Write-Warning '--- stderr ---'; Get-Content (Join-Path $scratch 'err.txt') -ErrorAction SilentlyContinue
        throw 'Host did not start in time'
    }
    python (Join-Path $PSScriptRoot 'verify_chat.py') "$origin/api/v9" "ws://127.0.0.1:$port/gateway"
    if ($LASTEXITCODE -ne 0) { Get-Content (Join-Path $scratch 'out.txt') -Tail 60; throw 'verify_chat failed' }
    python (Join-Path $PSScriptRoot 'verify_polls.py') "$origin/api/v9" "ws://127.0.0.1:$port/gateway"
    if ($LASTEXITCODE -ne 0) { Get-Content (Join-Path $scratch 'out.txt') -Tail 60; throw 'verify_polls failed' }
    python (Join-Path $PSScriptRoot 'verify_fidelity.py') "$origin/api/v9"
    if ($LASTEXITCODE -ne 0) { Get-Content (Join-Path $scratch 'out.txt') -Tail 60; throw 'verify_fidelity failed' }
}
finally {
    if (!$proc.HasExited) { $proc.Kill(); $proc.WaitForExit() }
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
