# SPDX-License-Identifier: AGPL-3.0-or-later
# Run with PowerShell 7 and a built Spacebar.Server.dll. Creates and drops its own LocalDB database.
[CmdletBinding()]
param([string]$ServerDll = (Join-Path $PSScriptRoot '../bin/Debug/net11.0/Spacebar.Server.dll'))
$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path $ServerDll).ProviderPath
$db = 'SpacebarAccountsCheck_' + [guid]::NewGuid().ToString('N')
$server = '(localdb)\MSSQLLocalDB'
$checkDir = (New-Item -ItemType Directory (Join-Path $PSScriptRoot ('.check-' + $db))).FullName
$created = $false
$process = $null
$inbox = $null
$assertions = 0
function Sql([string]$database, [string]$query) {
    $output = & sqlcmd -S $server -d $database -E -b -I -l 90 -t 120 -Q $query | Out-String
    if ($LASTEXITCODE -ne 0) { throw "SQL command failed in ${database}: $output" }
}
function Assert([bool]$condition, [string]$description) {
    if (!$condition) { throw "Check failed: $description" }
    $script:assertions++
}
function Api([string]$method, [string]$path, [int]$status, [string]$token = '', [object]$body = $null, [hashtable]$headers = @{}) {
    $options = @{ Method=$method; Uri=($script:origin + '/api/v9' + $path); SkipHttpErrorCheck=$true; MaximumRedirection=0 }
    $options.Headers=$headers.Clone()
    if ($token) { $options.Headers.Authorization=$token }
    if ($null -ne $body) { $options.ContentType='application/json'; $options.Body=ConvertTo-Json $body -Depth 12 -Compress }
    $response = Invoke-WebRequest @options
    $detail=''
    if($response.StatusCode -ne $status -and $response.Content) {
        try { $errorBody = ConvertFrom-Json -AsHashtable $response.Content; $detail=" (code $($errorBody.code); fields $($errorBody.errors.Keys -join ','))" } catch { }
    }
    Assert ($response.StatusCode -eq $status) "$method $path expected $status, got $($response.StatusCode)$detail"
    if ($response.Content) { return ConvertFrom-Json -AsHashtable -NoEnumerate $response.Content }
}
function Setting([string]$name, $value) {
    $json=ConvertTo-Json -InputObject $value -Compress
    $encoded=[Convert]::ToHexString([Text.Encoding]::Unicode.GetBytes($json))
    Sql $db "DECLARE @value nvarchar(max)=CONVERT(nvarchar(max),0x$encoded); UPDATE dbo.config SET [value]=@value WHERE [key]=N'$name'; IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(N'$name',@value);"
}
function Mail([string]$subject, [string]$to) {
    $pending=$inbox.StandardOutput.ReadLineAsync()
    if (!$pending.Wait(20000)) {throw "No $subject message received by loopback SMTP"}
    $mail=ConvertFrom-Json $pending.Result
    Assert ($mail.subject -eq $subject -and $mail.to -eq $to) 'SMTP subject and recipient'
    return $mail.text
}
function Factor([byte[]]$secretBytes, [long]$afterStep=-1) {
    $now=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $step=[long][Math]::Floor($now/30)
    # Use a genuinely fresh authenticator step, with time for the HTTP round trip.
    if ($step -le $afterStep -or ($now % 30) -ge 27) { Start-Sleep -Seconds (31-($now%30)); $step=[long][Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds()/30) }
    $digest=[Security.Cryptography.HMACSHA1]::HashData($secretBytes,[BitConverter]::GetBytes([Net.IPAddress]::HostToNetworkOrder($step)))
    $offset=$digest[-1] -band 15
    $code=(([Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($digest,$offset)) -band 0x7fffffff) % 1000000).ToString('D6')
    return @{step=$step;code=$code}
}
try {
    Sql master "CREATE DATABASE [$db];"
    $created = $true
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP521)
    try { [IO.File]::WriteAllText((Join-Path $checkDir 'jwt.key'), $key.ExportECPrivateKeyPem()) } finally { $key.Dispose() }
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory=$checkDir
    $start.UseShellExecute=$false
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    $start.ArgumentList.Add($dll)
    $start.Environment['ConnectionStrings__Spacebar']="Server=$server;Initial Catalog=$db;Integrated Security=true;Encrypt=false;TrustServerCertificate=true;Connect Timeout=90;"
    $start.Environment['Spacebar__Auth__PrivateKeyPath']=(Join-Path $checkDir 'jwt.key')
    $start.Environment['ASPNETCORE_URLS']='http://127.0.0.1:0'
    $start.Environment['Logging__LogLevel__Default']='Warning'
    $start.Environment['Logging__LogLevel__Microsoft.Hosting.Lifetime']='Information'
    $process=[Diagnostics.Process]::Start($start)
    $stderr=$process.StandardError.ReadToEndAsync()
    do {
        $read=$process.StandardOutput.ReadLineAsync()
        if (!$read.Wait(120000)) { throw 'Timed out waiting for account check host.' }
        $line=$read.Result
        if ($null -eq $line) { throw ('Host stopped: ' + $stderr.GetAwaiter().GetResult()) }
    } until ($line -match 'Now listening on:\s*(http://127\.0\.0\.1:\d+)')
    $script:origin=$Matches[1]
    $stdout=$process.StandardOutput.ReadToEndAsync()
    $pw=[guid]::NewGuid().ToString('N'); $next=[guid]::NewGuid().ToString('N')
    $a=@{username='Alice';email='alice@example.invalid';password=$pw;consent=$true;date_of_birth='2000-01-01'}
    $b=@{username='Bob';email='bob@example.invalid';password=$pw;consent=$true;date_of_birth='2000-01-01'}
    $unauth=Api GET '/users/@me' 400
    Assert ($unauth.code -eq 40001 -and $unauth.request -eq 'GET /api/v9/users/@me') 'mounted upstream unauthorized envelope'
    $noConsent=$a.Clone(); $noConsent.consent=$false
    $null=Api POST '/auth/register' 400 '' $noConsent
    $alice=(Api POST '/auth/register' 200 '' $a).token
    $bob=(Api POST '/auth/register' 200 '' $b).token
    $null=Api POST '/auth/register' 400 '' $a
    $aliceInfo=Api GET '/auth/whoami' 200 $alice
    $parts=$alice.Split('.')
    function Decode([string]$s) { [Convert]::FromBase64String($s.Replace('-','+').Replace('_','/') + ('=' * ((4-$s.Length%4)%4))) }
    $verify=[Security.Cryptography.ECDsa]::Create()
    try {
        $verify.ImportFromPem([IO.File]::ReadAllText((Join-Path $checkDir 'jwt.key')))
        Assert ($verify.VerifyData([Text.Encoding]::ASCII.GetBytes($parts[0]+'.'+$parts[1]), [byte[]](Decode $parts[2]), 'SHA512', [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) 'ES512 signature independently verified'
    } finally { $verify.Dispose() }
    $claims=ConvertFrom-Json ([Text.Encoding]::UTF8.GetString([byte[]](Decode $parts[1])))
    Assert ($claims.id -eq $aliceInfo.id -and $claims.did -eq $aliceInfo.device_id -and $claims.ver -eq 3) 'version 3 token claims'
    $bobInfo=Api GET '/auth/whoami' 200 $bob
    $me=Api GET '/users/@me' 200 "Bearer $alice"
    Assert ($me.email -eq $a.email -and !$me.Contains('data')) 'private account projection'
    $public=Api GET "/users/$($aliceInfo.id)" 200 $bob
    Assert (!$public.Contains('email') -and !$public.Contains('phone') -and !$public.Contains('data')) 'public account projection'
    $null=Api POST '/auth/login' 400 '' @{login=$a.email;password=$next}
    $login=(Api POST '/auth/login' 200 '' @{login=$a.email;password=$pw}).token
    Assert ((Api GET '/auth/sessions?extended=true' 200 $alice).user_sessions.Count -eq 2) 'multiple persisted sessions'
    $session=(Api GET '/auth/sessions?extended=true' 200 $alice).user_sessions | Where-Object id -eq $aliceInfo.device_id
    $null=Api POST '/auth/sessions/logout' 204 $bob @{session_ids=@($session.id)}
    $null=Api GET '/users/@me' 200 $alice
    $null=Api POST '/auth/sessions/logout' 204 $login @{session_id_hashes=@($session.id_hash)}
    $null=Api GET '/auth/whoami' 400 $alice
    $null=Api PUT "/users/@me/relationships/$($bobInfo.id)" 204 $login @{}
    Assert ((Api GET '/users/@me/relationships' 200 $bob)[0].type -eq 3) 'paired incoming request'
    $null=Api PUT "/users/@me/relationships/$($aliceInfo.id)" 204 $bob @{}
    Assert ((Api GET '/users/@me/relationships' 200 $login)[0].type -eq 1) 'bilateral acceptance'
    $null=Api PUT "/users/@me/relationships/$($bobInfo.id)" 204 $login @{type=2}
    $null=Api PUT "/users/@me/relationships/$($aliceInfo.id)" 400 $bob @{}
    $null=Api DELETE "/users/@me/relationships/$($bobInfo.id)" 204 $login
    $null=Api PATCH '/users/@me/settings' 200 $login @{theme='light';locale='en'}
    Assert ((Api GET '/users/@me/settings' 200 $login).theme -eq 'light') 'persisted settings'
    $null=Api PATCH '/users/@me/profile' 200 $bob @{bio='hello';theme_colors=@(1,2)}
    Assert ((Api GET "/users/$($bobInfo.id)/profile" 200 $login).user_profile.bio -eq 'hello') 'profile projection'
    $pixel='data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/u3sAAAAASUVORK5CYII='
    $portrait=(Api PATCH '/users/@me' 200 $bob @{avatar=$pixel}).avatar
    $asset=Invoke-WebRequest -Uri "$script:origin/cdn/avatars/$($bobInfo.id)/$portrait.png" -SkipHttpErrorCheck
    Assert ($asset.StatusCode -eq 200 -and $asset.Headers.'Content-Type'[0] -eq 'image/png') 'account avatar is readable at its CDN content ID'
    $null=Api PATCH '/users/@me' 200 $bob @{avatar=$null}
    $null=Api PUT "/users/@me/notes/$($bobInfo.id)" 204 $login @{note='my note'}
    Assert ((Api GET "/users/@me/notes/$($bobInfo.id)" 200 $login).note -eq 'my note') 'owned note'
    $null=Api PATCH '/users/@me' 400 $login @{email='other@example.invalid'}
    $rotated=(Api PATCH '/users/@me' 200 $login @{password=$pw;new_password=$next}).newToken
    $null=Api GET '/auth/whoami' 400 $login
    $null=Api GET '/auth/whoami' 200 $rotated
    $null=Api POST '/auth/login' 400 '' @{login=$a.email;password=$pw}
    $null=Api POST '/auth/logout' 204 $rotated @{}
    $null=Api GET '/auth/whoami' 400 $rotated
    $null=Api POST '/users/@me/disable' 204 $bob @{password=$pw}
    $null=Api GET '/auth/whoami' 400 $bob
    $null=Api POST '/auth/login' 400 '' @{login=$b.email;password=$pw}
    # Exercise an MFA account imported from upstream; fixtures are generated per run.
    $backup=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(4)).ToLowerInvariant()
    Sql $db "UPDATE dbo.users SET mfa_enabled=1 WHERE id=$($aliceInfo.id); INSERT dbo.backup_codes(id,user_id,code,consumed,expired) VALUES(1,$($aliceInfo.id),'$backup',0,0);"
    $challenge=Api POST '/auth/login' 200 '' @{login=$a.email;password=$next}
    Assert ($challenge.mfa -and !$challenge.token) 'MFA gates token issuance'
    $mfa=(Api POST '/auth/mfa/totp' 200 '' @{code=$backup;ticket=$challenge.ticket}).token
    $null=Api GET '/auth/whoami' 200 $mfa
    $null=Api POST '/auth/mfa/totp' 400 '' @{code=$backup;ticket=$challenge.ticket}
    $challenge=Api POST '/auth/login' 200 '' @{login=$a.email;password=$next}
    $null=Api POST '/auth/mfa/totp' 400 '' @{code=$backup;ticket=$challenge.ticket}
    Sql $db "INSERT dbo.instance_bans(id,user_id,reason) VALUES(1,$($aliceInfo.id),'test');"
    $null=Api GET '/auth/whoami' 400 $mfa

    $null=Api POST '/auth/forgot' 503 '' @{login=$b.email}
    $mailStart=[Diagnostics.ProcessStartInfo]::new((Get-Command python).Source)
    $mailStart.UseShellExecute=$false; $mailStart.RedirectStandardOutput=$true
    $mailStart.ArgumentList.Add((Join-Path $PSScriptRoot 'Checks/smtp_inbox.py'))
    $inbox=[Diagnostics.Process]::Start($mailStart)
    $port=[int]$inbox.StandardOutput.ReadLine()
    Setting email_provider 'smtp'; Setting email_senderAddress 'sender@example.invalid'; Setting email_smtp_host '127.0.0.1'
    Setting email_smtp_port $port; Setting email_smtp_starttls $false; Setting email_smtp_secure $false

    $restored=(Api POST '/auth/login' 200 '' @{login=$b.email;password=$pw;undelete=$true}).token
    # Generate an independent authenticator and register it via the HTTP API.
    $secretBytes=[Security.Cryptography.RandomNumberGenerator]::GetBytes(20)
    $bits=($secretBytes | ForEach-Object { [Convert]::ToString($_,2).PadLeft(8,'0') }) -join ''
    $secret=($([regex]::Matches($bits,'.{5}')) | ForEach-Object { 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'[[Convert]::ToInt32($_.Value,2)] }) -join ''
    $firstFactor=Factor $secretBytes
    $enrolled=Api POST '/users/@me/mfa/totp/enable' 200 $restored @{code=$firstFactor.code;secret=$secret;password=$pw}
    Assert ($enrolled.backup_codes.Count -eq 10) 'backup codes returned only on enrollment'
    $null=Api GET '/auth/whoami' 400 $restored
    $challenge=Api POST '/auth/login' 200 '' @{login=$b.email;password=$pw}
    $confirmed=(Api POST '/auth/mfa/totp' 200 '' @{ticket=$challenge.ticket;code=$enrolled.backup_codes[0].code}).token
    $listed=Api POST '/users/@me/mfa/codes' 200 $confirmed @{password=$pw}
    Assert ($listed.backup_codes[0].code -eq $enrolled.backup_codes[0].code -and $listed.backup_codes[0].consumed) 'backup display copy and consumption state'
    $challenge=Api POST '/auth/verify/view-backup-codes-challenge' 200 $confirmed @{password=$pw}
    $message=Mail 'Confirm access to Spacebar backup codes' $b.email
    $pin=[regex]::Match($message,'\b\d{8}\b').Value
    $view=Api POST '/users/@me/mfa/codes-verification' 200 $confirmed @{nonce=$challenge.nonce;key=$pin;regenerate=$false}
    Assert ($view.backup_codes[1].code -eq $enrolled.backup_codes[1].code) 'mail challenge reveals the existing codes'
    $null=Api POST '/users/@me/mfa/codes-verification' 400 $confirmed @{nonce=$challenge.nonce;key=$pin}
    $null=Api POST '/users/@me/mfa/totp/disable' 400 $confirmed @{code=$enrolled.backup_codes[0].code}
    $secondFactor=Factor $secretBytes $firstFactor.step
    $disabled=(Api POST '/users/@me/mfa/totp/disable' 200 $confirmed @{code=$secondFactor.code}).token
    $null=Api GET '/auth/whoami' 400 $confirmed
    Assert (!(Api GET '/users/@me' 200 $disabled).mfa_enabled) 'MFA disable rotates all sessions'
    $null=Api GET '/auth/location-metadata' 200
    $null=Api GET '/auth/generate-registration-tokens' 403 $disabled
    Sql $db "UPDATE dbo.users SET rights=rights|CAST(1125899906842624 AS bigint) WHERE id=$($bobInfo.id);"
    $grant=(Api GET '/auth/generate-registration-tokens?length=48' 200 $disabled).tokens[0]
    Setting register_disabled $true; Setting defaults_user_verified $false; Setting login_requireVerification $true
    $c=@{username='Claire';email='claire@example.invalid';password=$pw;consent=$true;date_of_birth='1999-06-20'}
    $null=Api POST '/auth/register' 400 '' $c
    $approved=Api POST '/auth/register' 200 '' $c @{Referer="https://example.invalid/register?token=$grant"}
    Assert (!$approved.token -and $approved.verification_required) 'approved registration still requires email verification'
    $link=([regex]::Match((Mail 'Verify your Spacebar email address' $c.email),'#token=([\w.\-]+)')).Groups[1].Value
    $null=Api POST '/auth/register' 400 '' $c @{Referer="https://example.invalid/register?token=$grant"}
    $null=Api POST '/auth/reset' 400 '' @{password=$next;token=$link}
    $verified=(Api POST '/auth/verify' 200 '' @{token=$link}).token
    Assert ((Api GET '/users/@me' 200 $verified).verified) 'verified email unlocks original account'
    $null=Api POST '/auth/verify' 400 '' @{token=$link}
    $null=Api POST '/auth/verify/resend' 400 $verified @{}
    $null=Api POST '/auth/forgot' 204 '' @{login=$c.email}
    $reset=([regex]::Match((Mail 'Reset your Spacebar password' $c.email),'#token=([\w.\-]+)')).Groups[1].Value
    $null=Api POST '/auth/verify' 400 '' @{token=$reset}
    $changed=(Api POST '/auth/reset' 200 '' @{token=$reset;password=$next}).token
    $null=Mail 'Your Spacebar password was changed' $c.email
    $null=Api GET '/auth/whoami' 400 $verified
    $null=Api GET '/auth/whoami' 200 $changed
    $null=Api POST '/auth/reset' 400 '' @{token=$reset;password=$pw}
    $null=Api POST '/auth/login' 400 '' @{login=$c.email;password=$pw}
    $null=Api POST '/auth/login' 200 '' @{login=$c.email;password=$next}
    Sql $db "INSERT dbo.instance_bans(id,ip_address,reason) VALUES(2,N'127.0.0.1',N'test');"
    $null=Api GET '/auth/whoami' 400 $disabled
    Write-Output "Passed $assertions account checks against a disposable SQL Server database."
}
catch {
    if ($process -and !$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    if ($stdout) { Write-Warning (($stdout.GetAwaiter().GetResult() -split '\r?\n' | Select-Object -Last 32) -join "`n") }
    if ($stderr) { Write-Warning $stderr.GetAwaiter().GetResult() }
    throw
}
finally {
    if ($inbox -and !$inbox.HasExited) { $inbox.Kill($true); $inbox.WaitForExit() }
    if ($process -and !$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    if ($created) { Sql master "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db];" }
    if (Test-Path (Join-Path $checkDir 'jwt.key')) { Remove-Item -LiteralPath (Join-Path $checkDir 'jwt.key') }
    if ((Split-Path -Leaf $checkDir) -eq ('.check-' + $db) -and (Split-Path -Parent $checkDir) -eq $PSScriptRoot) { Remove-Item -Recurse -Force -LiteralPath $checkDir }
}
