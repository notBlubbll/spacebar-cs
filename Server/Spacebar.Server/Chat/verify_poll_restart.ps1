param(
    [Parameter(Mandatory)][string]$ServerAssembly,
    [string]$SqlServer = '(localdb)\MSSQLLocalDB',
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [switch]$RestartOnly
)
# Exercises the actual host, SQL Server, and WebSockets. Requires dotnet, sqlcmd, Python + websockets.
$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path -LiteralPath $ServerAssembly).ProviderPath
$db = 'SpacebarPollTest_' + [guid]::NewGuid().ToString('N')
$scratch = (New-Item -ItemType Directory -Path (Join-Path $ScratchRoot $db)).FullName
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$origin = "http://127.0.0.1:$port"
$env:ConnectionStrings__Spacebar = "Server=$SqlServer;Initial Catalog=$db;Integrated Security=true;TrustServerCertificate=true"
$env:ASPNETCORE_URLS = $origin
$env:Spacebar__PublicOrigin = $origin
$env:STORAGE_LOCATION = Join-Path $scratch 'files'
$env:Logging__LogLevel__Default = 'Warning'
$hostProcess = $null
$created = $false

function Sql([string]$catalog,[string]$query) {
    & sqlcmd -I -S $SqlServer -d $catalog -b -l 15 -Q $query
    if ($LASTEXITCODE -ne 0) { throw "SQL fixture failed in $catalog" }
}
function Start-TestHost {
    $script:hostProcess = Start-Process dotnet -ArgumentList ('"'+$dll+'"') -WorkingDirectory $scratch -PassThru -NoNewWindow `
        -RedirectStandardError (Join-Path $scratch 'err.txt') -RedirectStandardOutput (Join-Path $scratch 'out.txt')
    $until = [datetime]::UtcNow.AddSeconds(90)
    while ([datetime]::UtcNow -lt $until -and !$hostProcess.HasExited) {
        try { $null = Invoke-WebRequest "$origin/cdn/ping" -TimeoutSec 2 -UseBasicParsing; return }
        catch { Start-Sleep -Milliseconds 200 }
    }
    throw 'Test host did not start'
}
function Stop-TestHost {
    if ($hostProcess -and !$hostProcess.HasExited) { $hostProcess.Kill(); $hostProcess.WaitForExit() }
}
try {
    Sql master "CREATE DATABASE [$db]"
    $created = $true
    Start-TestHost
    $mode = if ($RestartOnly) { '--prepare-restart' } else { "ws://127.0.0.1:$port/gateway" }
    $output = @(python (Join-Path $PSScriptRoot 'verify_polls.py') "$origin/api/v9" $mode)
    $output | Write-Output
    if ($LASTEXITCODE -ne 0 -or $output[-1] -notmatch '^\d{1,19}$') { throw 'Poll/crosspost HTTP fixture failed' }
    $poll = [long]$output[-1]
    Stop-TestHost
    # Only this fixture's poll in its newly-created catalog: move the deadline into the downtime.
    Sql $db "UPDATE dbo.messages SET poll=JSON_MODIFY(poll,'$.expiry',CONVERT(varchar(33),DATEADD(minute,-1,SYSUTCDATETIME()),126)+'Z') WHERE id=$poll AND poll IS NOT NULL; IF @@ROWCOUNT<>1 THROW 51000,'Poll fixture not found',1;"
    Start-TestHost
    $assertFinal = @"
        DECLARE @end datetime2=DATEADD(second,30,SYSUTCDATETIME());
        WHILE NOT EXISTS (SELECT 1 FROM dbo.messages WHERE id=$poll AND JSON_VALUE(poll,'$.results.is_finalized')='true')
        BEGIN
          IF SYSUTCDATETIME()>=@end THROW 51001,'Stored poll was not finalized after restart',1;
          WAITFOR DELAY '00:00:00.250';
        END;
        IF (SELECT COUNT(*) FROM dbo.messages WHERE type=46 AND message_reference_id=$poll)<>1 THROW 51002,'Expected exactly one result message',1;
        IF NOT EXISTS (SELECT 1 FROM dbo.messages m CROSS APPLY OPENJSON(m.embeds,'$[0].fields')
          WITH (name nvarchar(100), value nvarchar(100)) f WHERE m.type=46 AND m.message_reference_id=$poll AND f.name='total_votes' AND f.value='2')
          THROW 51003,'Final tally did not preserve the stored votes',1;
"@
    Sql $db $assertFinal
    Stop-TestHost
    Start-TestHost
    Sql $db $assertFinal
    Write-Output 'Stored deadline recovered, both votes tallied, and exactly one type-46 result survived the second restart.'
}
catch {
    foreach ($file in @('err.txt','out.txt')) { if (Test-Path (Join-Path $scratch $file)) { Get-Content (Join-Path $scratch $file) -Tail 20 | Write-Warning } }
    throw
}
finally {
    Stop-TestHost
    if ($created) { Sql master "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db];" }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
