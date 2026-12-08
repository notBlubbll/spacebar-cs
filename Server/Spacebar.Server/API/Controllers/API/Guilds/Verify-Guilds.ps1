#requires -version 7
# SPDX-License-Identifier: AGPL-3.0-or-later
# Run after building the server. Uses an isolated LocalDB instance, a loopback listener,
# fresh signing key and only generated fixture accounts. No connection string argument.
param([string]$ServerDll = (Join-Path $PSScriptRoot '../bin/Debug/net11.0/Spacebar.Server.dll'), [switch]$ExtrasOnly)
$ErrorActionPreference = 'Stop'
$ServerDll = (Resolve-Path $ServerDll).ProviderPath
$suffix = [Guid]::NewGuid().ToString('N')
$instance = 'GuildSpec' + $suffix.Substring(0, 12)
$work = Join-Path $env:LOCALAPPDATA "Temp/opencode/guild-spec-$suffix"
$db = "(localdb)\$instance"
$checks = 0
$hostProcess = $null
$instanceCreated = $false
function Check($condition, [string]$description) {
    if (!$condition) { throw $description }
    $script:checks++
}
function Sql([string]$catalog, [string]$query) {
    $text = sqlcmd -S $db -d $catalog -E -C -b -Q $query
    if ($LASTEXITCODE) { throw ($text -join "`n") }
    return $text
}
function Api($method, $path, $token, $body, [int]$status) {
    $options = @{ Uri = "$base/api$path"; Method = $method; SkipHttpErrorCheck = $true; TimeoutSec = 30 }
    if ($token) { $options.Headers = @{Authorization = $token} }
    if ($null -ne $body) { $options.ContentType = 'application/json'; $options.Body = ConvertTo-Json -InputObject $body -Depth 12 -Compress }
    $response = Invoke-WebRequest @options
    Check ($response.StatusCode -eq $status) "$method $path : expected $status; got $($response.StatusCode) $($response.Content)"
    if ($response.Content) { return ,(ConvertFrom-Json -InputObject $response.Content -NoEnumerate) }
}
try {
    $null = New-Item -ItemType Directory -Path $work
    sqllocaldb create $instance 17.0 -s
    if ($LASTEXITCODE) { throw 'Cannot start SQL Server 2025 LocalDB test instance' }
    $instanceCreated = $true
    Sql master 'CREATE DATABASE GuildSpec' | Out-Null
    $signer = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve]::CreateFromValue('1.3.132.0.35'))
    try { [IO.File]::WriteAllText((Join-Path $work 'test.key'), $signer.ExportECPrivateKeyPem()) } finally { $signer.Dispose() }
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.WorkingDirectory = $work
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.ArgumentList.Add($ServerDll)
    $info.Environment['ASPNETCORE_URLS'] = 'http://127.0.0.1:0'
    $info.Environment['ConnectionStrings__Spacebar'] = "Server=$db;Initial Catalog=GuildSpec;Integrated Security=True;Encrypt=False;Pooling=False"
    $info.Environment['Spacebar__Auth__PrivateKeyPath'] = Join-Path $work 'test.key'
    $info.Environment['Spacebar__templates__allowDiscordTemplates'] = 'false'
    $info.Environment['Logging__LogLevel__Default'] = 'Warning'
    $info.Environment['Logging__LogLevel__Microsoft.Hosting.Lifetime'] = 'Information'
    $hostProcess = [Diagnostics.Process]::Start($info)
    do {
        $line = $hostProcess.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(60)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'Server exited during startup' }
    } until ($line -match 'Now listening on: (http://127\.0\.0\.1:[0-9]+)')
    $base = $Matches[1]
    $drain = $hostProcess.StandardOutput.ReadToEndAsync()

    $users = @(foreach ($name in 'owner', 'member', 'outsider') {
        (Api POST /auth/register $null @{username=$name; email="$name@example.test"; consent=$true; date_of_birth='1990-01-01'} 200).token
    })
    $owner, $member, $outsider = $users
    if ($ExtrasOnly) {
        . (Join-Path $PSScriptRoot 'Verify-GuildExtras.fixture.ps1')
        Write-Host "PASS: $checks supplemental HTTP/status/data assertions and SQL invite/cascade checks."
        return
    }
    $memberId = (Api GET /auth/whoami $member $null 200).id
    $guild = Api POST /guilds $owner @{name='guild-test'; channels=@(@{id='0'; name='category'; type=4},@{id='1';name='general';type=0;parent_id='0'})} 201
    $g = $guild.id
    $general = @($guild.channels | Where-Object name -eq general)[0].id
    Check ($g -is [string] -and $guild.roles[0].id -eq $g -and $guild.member_count -eq 1) 'guild, owner membership or everyone role incorrect'
    Check ($guild.channels.Count -eq 2 -and $guild.channels[1].parent_id -eq $guild.channels[0].id) 'temporary channel references not remapped'
    Api GET "/guilds/$g" $null $null 401 | Out-Null
    Api GET "/guilds/$g" $outsider $null 404 | Out-Null
    Api PUT "/guilds/$g/members/@me" $member $null 404 | Out-Null
    Api PATCH "/guilds/$g" $owner @{name='renamed'; features=@('DISCOVERABLE')} 200 | Out-Null
    $joined = Api PUT "/guilds/$g/members/@me" $member $null 200
    Check ($joined.member_count -eq 2 -and $joined.members[0].user.id -eq $memberId) 'join did not materialize membership'
    Api PATCH "/guilds/$g" $member @{name='forbidden'} 403 | Out-Null
    $role = Api POST "/guilds/$g/roles" $owner @{name='Readers';permissions='1024';color=123} 200
    Check ($role.colors.primary_color -eq 123 -and $role.permissions -ceq '1024') 'role colors / permissions mismatch'
    $cid = (Api POST "/guilds/$g/channels" $owner @{name='private'; type=0; permission_overwrites=@(@{id=$g;type=0;allow='0';deny='1024'},@{id=$role.id;type=0;allow='1024';deny='0'})} 201).id
    Api GET "/channels/$cid" $member $null 404 | Out-Null
    $visible = Api GET "/guilds/$g/channels" $member $null 200
    Check ($visible.id -notcontains $cid) 'guild list disclosed a hidden channel'
    Api PUT "/guilds/$g/members/$memberId/roles/$($role.id)" $owner $null 204 | Out-Null
    Api GET "/channels/$cid" $member $null 200 | Out-Null
    Api PUT "/channels/$cid/permissions/$memberId" $owner @{type=1;allow='0';deny='1024'} 204 | Out-Null
    Api GET "/channels/$cid" $member $null 404 | Out-Null
    Api DELETE "/channels/$cid/permissions/$memberId" $owner $null 204 | Out-Null
    Api GET "/channels/$cid" $member $null 200 | Out-Null
    Api GET "/channels/$cid" $outsider $null 404 | Out-Null
    Api PATCH "/guilds/$g/members/@me/nick" $member @{nick='Lookup Nick'} 200 | Out-Null
    $search = Api GET "/guilds/$g/members/search?query=lookup&limit=2" $owner $null 200
    Check ($search.Count -eq 1 -and $search[0].id -eq $memberId -and $search[0].roles -contains $role.id -and !$search[0].user.PSObject.Properties['email']) 'member search, role projection or user privacy mismatch'
    Api PATCH "/guilds/$g/channels" $owner @(@{id=$cid;position=1}) 204 | Out-Null
    Check ((Api GET "/channels/$cid" $owner $null 200).position -eq 1) 'channel position not persisted'
    $second = Api POST /guilds $owner @{name='second'} 201
    Api PATCH "/guilds/$g/channels" $owner @(@{id=$cid;position=0},@{id=$second.channels[0].id;position=0}) 400 | Out-Null
    Check ((Api GET "/channels/$cid" $owner $null 200).position -eq 1) 'failed bulk update was not rolled back'
    Api PUT "/channels/$cid/permissions/$($second.id)" $owner @{type=0;allow='1024';deny='0'} 404 | Out-Null
    Api PATCH "/guilds/$g/roles/$($role.id)" $owner @{name='renamed-role'} 200 | Out-Null
    Check ((Api GET "/guilds/$g/roles/$($role.id)" $owner $null 200).permissions -ceq '1024') 'unrelated role patch erased grants'
    Api DELETE "/guilds/$g/roles/$g" $owner $null 403 | Out-Null
    Api DELETE "/guilds/$g/roles/$($role.id)" $owner $null 204 | Out-Null
    Api GET "/channels/$cid" $member $null 404 | Out-Null
    Api DELETE "/users/@me/guilds/$g" $owner $null 400 | Out-Null
    Api DELETE "/users/@me/guilds/$g" $member $null 204 | Out-Null
    Api GET "/channels/$general" $member $null 404 | Out-Null
    Api DELETE "/channels/$cid" $owner $null 200 | Out-Null
    Api POST "/guilds/$g/delete" $owner $null 204 | Out-Null
    Api DELETE "/guilds/$($second.id)" $owner $null 204 | Out-Null
    Sql GuildSpec "IF EXISTS(SELECT 1 FROM dbo.members) OR EXISTS(SELECT 1 FROM dbo.roles) OR EXISTS(SELECT 1 FROM dbo.channels) OR EXISTS(SELECT 1 FROM dbo.member_roles) THROW 51001,'Orphaned guild data',1;" | Out-Null
    Write-Host "PASS: $checks HTTP/status/data assertions and SQL cascade check."
}
catch {
    if ($hostProcess -and !$hostProcess.HasExited) { $hostProcess.Kill($true); $hostProcess.WaitForExit() }
    if ($drain) { Write-Host ($drain.GetAwaiter().GetResult()) }
    throw
}
finally {
    if ($hostProcess -and !$hostProcess.HasExited) { $hostProcess.Kill($true); $hostProcess.WaitForExit() }
    if ($instanceCreated) {
        Sql master "IF DB_ID('GuildSpec') IS NOT NULL DROP DATABASE GuildSpec" | Out-Null
        sqllocaldb stop $instance -k
        sqllocaldb delete $instance
    }
    if (Test-Path (Join-Path $work 'test.key')) { Remove-Item -LiteralPath (Join-Path $work 'test.key') }
    if ((Test-Path $work) -and !(Get-ChildItem -LiteralPath $work -Force)) { Remove-Item -LiteralPath $work }
}
