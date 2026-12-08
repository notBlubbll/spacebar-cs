#requires -Version 7.4
param([Parameter(Mandatory)][string]$ServerDll)
$ErrorActionPreference = 'Stop'
$ServerDll = (Resolve-Path -LiteralPath $ServerDll).ProviderPath
$name = 'SpacebarAdminTest_' + [Guid]::NewGuid().ToString('N')
$instance = '(localdb)\MSSQLLocalDB'
$temp = New-Item -Type Directory -Path (Join-Path ([IO.Path]::GetTempPath()) $name)
$certs = @()
$clients = @()
$created = $false
$server = $null

function Sql($catalog, $text) {
    & sqlcmd -S $instance -d $catalog -E -C -I -b -l 60 -Q $text | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "SQL fixture failed in $catalog." }
}
function Port {
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $socket.Start(); return $socket.LocalEndpoint.Port } finally { $socket.Stop() }
}
function Client($cert) {
    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.UseProxy = $false
    $policy = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $policy.TrustMode = 'CustomRootTrust'
    $policy.RevocationMode = 'NoCheck'
    $policy.CustomTrustStore.Add($certs[0]) | Out-Null
    $handler.SslOptions.CertificateChainPolicy = $policy
    if ($cert) {
        $handler.SslOptions.ClientCertificates = [Security.Cryptography.X509Certificates.X509CertificateCollection]::new()
        $handler.SslOptions.ClientCertificates.Add($cert) | Out-Null
    }
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(20)
    return $client
}
function Call($client, $method, $address, $expected, $body = $null, $headers = @{}) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($method), $address)
    try {
        foreach ($key in $headers.Keys) { $request.Headers.TryAddWithoutValidation($key,[string]$headers[$key]) | Out-Null }
        if ($null -ne $body) { $request.Content = [Net.Http.StringContent]::new($body,[Text.Encoding]::UTF8,'application/json') }
        try { $response = $client.Send($request) } catch [Net.Http.HttpRequestException] { if ($expected -eq 0) { return }; throw }
        try {
            if ([int]$response.StatusCode -ne $expected) { throw "$method $address returned $([int]$response.StatusCode), expected $expected." }
            return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        } finally { $response.Dispose() }
    } finally { $request.Dispose() }
}
function StartHost($enable, $badPins = $false) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet'); $start.UseShellExecute = $false
    $start.ArgumentList.Add($ServerDll); $start.WorkingDirectory = $temp.FullName
    $start.Environment.Clear()
    foreach ($key in 'PATH','SystemRoot','SystemDrive','USERPROFILE','APPDATA','LOCALAPPDATA','TEMP','TMP','ProgramFiles','ProgramFiles(x86)','CommonProgramFiles','PROCESSOR_ARCHITECTURE') {
        if ($value = [Environment]::GetEnvironmentVariable($key)) { $start.Environment[$key] = $value }
    }
    $start.Environment['ConnectionStrings__Spacebar'] = "Server=$instance;Initial Catalog=$name;Integrated Security=true;TrustServerCertificate=true"
    $start.Environment['ASPNETCORE_URLS'] = $publicUrl; $start.Environment['Spacebar__PublicOrigin'] = $publicUrl
    $start.Environment['Spacebar__Admin__Port'] = [string]$adminPort
    $start.Environment['Spacebar__Admin__ServerCertificateSha256'] = $certs[0].GetCertHashString('SHA256')
    if (!$badPins) { $start.Environment['Spacebar__Admin__ClientCertificateSha256__0'] = $certs[1].GetCertHashString('SHA256') }
    if ($enable) { $start.Environment['Spacebar__Admin__Enabled'] = 'true' }
    $start.Environment['Logging__LogLevel__Default'] = 'Warning'
    $start.Environment['Spacebar__Auth__PrivateKeyPath'] = Join-Path $temp.FullName 'fixture-signing.pem'
    $start.Environment['STORAGE_LOCATION'] = Join-Path $temp.FullName 'storage'
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    $script:server = [Diagnostics.Process]::Start($start)
    $script:stderr = $server.StandardError.ReadToEndAsync(); $script:stdout = $server.StandardOutput.ReadToEndAsync()
    if ($badPins) {
        if (!$server.WaitForExit(30000) -or $server.ExitCode -eq 0) { throw 'Enabled admin without operator pin did not fail startup.' }
        if (($stderr.Result + $stdout.Result) -notmatch 'separate server and operator certificate fingerprints') { throw 'Unexpected startup failure.' }
        return
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($server.HasExited) { throw "Fixture host failed: $($stderr.Result) $($stdout.Result)" }
        try { Call $clients[0] GET "$publicUrl/api/ping" 200 | Out-Null; return } catch [Net.Http.HttpRequestException] { Start-Sleep -Milliseconds 100 }
    }
    throw 'Fixture host did not start.'
}
function StopHost {
    if ($null -ne $server) { if (!$server.HasExited) { $server.Kill($true); $server.WaitForExit() }; $server.Dispose(); $script:server = $null }
}
function Check($value,$message) { if (!$value) { throw $message } }

try {
    $publicPort = Port; do { $adminPort = Port } until ($adminPort -ne $publicPort)
    $publicUrl = "http://127.0.0.1:$publicPort"; $admin = "https://localhost:$adminPort/_spacebar/admin"
    $common = @{ CertStoreLocation='Cert:\CurrentUser\My'; NotAfter=(Get-Date).AddHours(1); KeyExportPolicy='NonExportable'; KeyAlgorithm='RSA'; KeyLength=2048 }
    $certs += New-SelfSignedCertificate @common -Type SSLServerAuthentication -DnsName localhost
    foreach ($kind in 'allowed','unlisted') {
        $certs += New-SelfSignedCertificate @common -Type Custom -Subject "CN=$name-$kind" -KeyUsage DigitalSignature -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2'
    }
    $clients += Client $null; $clients += Client $certs[1]; $clients += Client $certs[2]
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP521)
    try { [IO.File]::WriteAllText((Join-Path $temp.FullName 'fixture-signing.pem'),$key.ExportECPrivateKeyPem()) } finally { $key.Dispose() }
    Sql master "CREATE DATABASE [$name]"; $created = $true
    StartHost $false
    Call $clients[1] GET "$admin/ping" 0
    Call $clients[0] GET "$publicUrl/_spacebar/admin/ping" 404 | Out-Null
    StopHost; StartHost $true $true; StopHost; StartHost $true

    $registration = Call $clients[0] POST "$publicUrl/api/v9/auth/register" 200 '{"username":"admin_fixture_user","email":"admin-fixture@example.test","consent":true,"date_of_birth":"1990-01-01"}'
    $userAuth = @{Authorization=($registration | ConvertFrom-Json).token}
    Check ($userAuth.Authorization.Length -gt 20) 'Registration did not issue a session.'
    Call $clients[0] GET "$admin/users" 0 $null $userAuth
    Call $clients[2] GET "$admin/users" 0
    Call $clients[0] GET "$publicUrl/_spacebar/admin/users" 404 $null $userAuth | Out-Null
    Check ((Call $clients[1] GET "$admin/ping" 200 | ConvertFrom-Json).ok) 'Operator ping failed.'
    Check ((Call $clients[1] GET "$admin/whoami" 200 | ConvertFrom-Json).role -eq 'operator') 'Wrong identity.'
    Call $clients[1] GET "$admin/users" 403 $null @{Origin='https://fixture.invalid'} | Out-Null
    $action = @{'X-Spacebar-Admin-Action'='1'}
    $route = "$publicUrl/api/v9/applications/201/disclosures"
    Check ((Call $clients[0] GET $route 400 | ConvertFrom-Json).code -eq 40001) 'Missing-session response mismatch.'
    Check ((Call $clients[0] GET $route 200 $null $userAuth | ConvertFrom-Json).all_acked) 'Wrong disclosures.'
    Check (((Call $clients[0] POST $route 200 '{"disclosures":[1,3]}' $userAuth | ConvertFrom-Json).disclosures -join ',') -eq '1,3') 'Wrong disclosure ACK.'

    & sqlcmd -S $instance -d $name -E -C -I -b -i (Join-Path $PSScriptRoot 'fixture.sql') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to seed fixture.' }
    $users = Call $clients[1] GET "$admin/users?orderBy=username&ascending=true&limit=2" 200 | ConvertFrom-Json
    Check ($users.Count -eq 2 -and $users[1].id -eq '101') 'Paged sort mismatch.'
    $report = Call $clients[1] GET "$admin/users/102" 200
    Check ($report -notmatch 'fixture-private-value' -and ($report | ConvertFrom-Json).flags -ceq '18446744073709551615') 'User projection mismatch.'
    Check ((Call $clients[1] GET "$admin/guilds" 200 | ConvertFrom-Json)[0].channelOrdering[0] -eq '301') 'Guild ordering mismatch.'
    Check ((Call $clients[1] GET "$admin/media/sticker" 200 | ConvertFrom-Json)[0].id -eq '601') 'Sticker missing.'
    Check ((Call $clients[1] GET "$admin/media/user/102/attachments" 200 | ConvertFrom-Json)[0].messageId -eq '402') 'Attachment missing.'
    Call $clients[1] GET "$admin/emptydms" 404 | Out-Null
    Call $clients[1] GET "$admin/guilds/102/delete" 404 | Out-Null

    Call $clients[1] PATCH "$admin/discovery/guilds/201" 403 '{"discovery_excluded":true}' | Out-Null
    $changed = Call $clients[1] PATCH "$admin/discovery/guilds/201" 200 '{"discovery_excluded":true,"discovery_weight":7}' $action | ConvertFrom-Json
    Check ($changed.discovery_excluded -and $changed.discovery_weight -eq 7) 'Discovery patch failed.'
    Call $clients[1] GET "$admin/discovery/guilds/201" 404 | Out-Null
    Call $clients[1] GET "$admin/discovery/guilds/201?includeExcluded=true" 200 | Out-Null
    Call $clients[1] POST "$admin/Configuration" 400 '{"register":{"disabled":true},"security":{"fixtureSecret":"new"}}' $action | Out-Null
    Check ((Call $clients[1] GET "$admin/Configuration" 200) -notmatch 'fixture-private-value|disabled') 'Config leaked or partially updated.'
    Call $clients[1] POST "$admin/Configuration" 200 '{"register":{"disabled":true}}' $action | Out-Null
    Check ((Call $clients[1] GET "$admin/Configuration" 200 | ConvertFrom-Json).register.disabled) 'Config round trip failed.'
    Call $clients[1] POST "$admin/Configuration/ReloadConfig" 200 $null $action | Out-Null
    Call $clients[0] POST "$publicUrl/api/v9/auth/register" 400 '{"username":"fixture_after","email":"after@example.test","consent":true,"date_of_birth":"1990-01-01"}' | Out-Null
    Call $clients[1] POST "$admin/guilds/201/force_join" 400 '{}' $action | Out-Null
    foreach ($i in 1..2) { Call $clients[1] POST "$admin/guilds/201/force_join" 200 '{"user_id":"102","make_admin":true}' $action | Out-Null }
    Sql $name "IF (SELECT member_count FROM dbo.guilds WHERE id=201)<>1 OR (SELECT COUNT(*) FROM dbo.member_roles)<>2 OR (SELECT COUNT(*) FROM dbo.roles WHERE guild_id=201)<>2 THROW 52000,'Bad force join retry',1;"
    Call $clients[1] POST "$admin/guilds/201/force_join" 200 '{"user_id":"102","make_owner":true}' $action | Out-Null
    Sql $name "IF (SELECT owner_id FROM dbo.guilds WHERE id=201)<>102 THROW 52000,'Ownership transfer failed',1;"
    Call $clients[1] POST "$admin/guilds/201/force_join" 200 '{"user_id":"101","make_owner":true}' $action | Out-Null
    Call $clients[1] DELETE "$admin/users/102?ban=true" 409 $null $action | Out-Null
    Sql $name "IF EXISTS(SELECT 1 FROM dbo.instance_bans) OR (SELECT COUNT(*) FROM dbo.messages WHERE author_id=102)<>2 THROW 52000,'Partial user delete',1; DELETE dbo.teams WHERE id=701;"
    Call $clients[1] DELETE "$admin/users/102?ban=true" 204 $null $action | Out-Null
    Call $clients[1] GET "$admin/users/102" 404 | Out-Null
    Sql $name "IF EXISTS(SELECT 1 FROM dbo.messages WHERE author_id=102) OR EXISTS(SELECT 1 FROM dbo.attachments WHERE id=501) OR EXISTS(SELECT 1 FROM dbo.user_settings WHERE [index]=502) OR (SELECT COUNT(*) FROM dbo.instance_bans WHERE origin_instance_ban_id IS NOT NULL)<>2 OR (SELECT member_count FROM dbo.guilds WHERE id=201)<>1 OR EXISTS(SELECT 1 FROM dbo.channels WHERE id=302 AND last_message_id IS NOT NULL) THROW 52000,'Bad delete cascade',1;"
    Call $clients[1] DELETE "$admin/channels/301" 204 $null $action | Out-Null
    Sql $name "IF EXISTS(SELECT 1 FROM dbo.channels WHERE id=301) OR EXISTS(SELECT 1 FROM dbo.guilds WHERE id=201 AND (channel_ordering<>N'[]' OR system_channel_id IS NOT NULL)) THROW 52000,'Bad channel delete',1;"
    'PASS: disabled mode, invalid pins, mutual TLS and user isolation, UApi disclosures, reports, configuration, discovery, force join, transactional deletes and bans.'
} finally {
    StopHost
    foreach ($client in $clients) { $client.Dispose() }
    foreach ($cert in $certs) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey }
    if ($created) { Sql master "ALTER DATABASE [$name] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$name]" }
    Remove-Item -LiteralPath $temp.FullName -Recurse -Force
}
