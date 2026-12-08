# SPDX-License-Identifier: AGPL-3.0-or-later
# PowerShell 7, sqlcmd and SQL Server 2022+ LocalDB. Only touches a new, uniquely named database.
[CmdletBinding()]
param([string]$ServerDll = (Join-Path $PSScriptRoot '../../bin/Debug/net11.0/Spacebar.Server.dll'))
$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path $ServerDll).ProviderPath
$db = 'SpacebarLifecycle_' + [guid]::NewGuid().ToString('N')
$server = '(localdb)\MSSQLLocalDB'
$keyPath = Join-Path $PSScriptRoot ('.' + $db + '.key')
$checks = 0
function Sql([string]$catalog, [string]$query) {
    $text = & sqlcmd -S $server -d $catalog -E -C -b -I -l 90 -t 90 -h -1 -W -Q "SET NOCOUNT ON; $query" | Out-String
    if ($LASTEXITCODE -ne 0) { throw "SQL failed: $text" }
    $text.Trim()
}
function Check([bool]$condition, [string]$description) {
    if (!$condition) { throw $description }
    $script:checks++
}
function Api([string]$method, [string]$path, [int]$status, [string]$token = '', $body = $null) {
    $options = @{Uri="$origin/api/v9$path"; Method=$method; SkipHttpErrorCheck=$true; TimeoutSec=60}
    if ($token) { $options.Headers = @{Authorization=$token} }
    if ($method -in 'POST','PATCH') { $options.ContentType='application/json' } # PowerShell otherwise chooses form encoding, even for an empty POST.
    if ($null -ne $body) { $options.Body=$body | ConvertTo-Json -Depth 8 -Compress }
    $reply = Invoke-WebRequest @options
    Check ($reply.StatusCode -eq $status) "$method $path returned $($reply.StatusCode), expected ${status}: $($reply.Content)"
    if ($reply.Content) { ConvertFrom-Json -AsHashtable $reply.Content }
}
function Register([string]$name, [bool]$claimed=$true) {
    $body = @{consent=$true; date_of_birth='2000-01-01'; username=$name; email="$name@example.invalid"}
    if ($claimed) { $body.password=$password }
    $token = (Api POST '/auth/register' 200 '' $body).token
    @{id=(Api GET '/auth/whoami' 200 $token).id; token=$token}
}
$created = $false
$proc = $null
try {
    $null = Sql master "CREATE DATABASE [$db]"
    $created = $true
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP521)
    try { [IO.File]::WriteAllText($keyPath, $key.ExportECPrivateKeyPem()) } finally { $key.Dispose() }
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.ArgumentList.Add($dll)
    $start.WorkingDirectory = Split-Path $dll
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['ASPNETCORE_URLS']='http://127.0.0.1:0'
    $start.Environment['ConnectionStrings__Spacebar']="Server=$server;Initial Catalog=$db;Integrated Security=true;Encrypt=false;Connect Timeout=90;"
    $start.Environment['Spacebar__Auth__PrivateKeyPath']=$keyPath
    $start.Environment['Logging__LogLevel__Default']='Warning'
    $start.Environment['Logging__LogLevel__Microsoft.Hosting.Lifetime']='Information'
    $proc=[Diagnostics.Process]::Start($start)
    $stderr=$proc.StandardError.ReadToEndAsync()
    do {
        $read=$proc.StandardOutput.ReadLineAsync()
        if (!$read.Wait(120000)) { throw 'Host startup timed out.' }
        $line=$read.Result
        if ($null -eq $line) { throw "Host stopped: $($stderr.GetAwaiter().GetResult())" }
    } until ($line -match 'Now listening on: (http://127\.0\.0\.1:\d+)')
    $origin=$Matches[1]
    $stdout=$proc.StandardOutput.ReadToEndAsync()
    $password=[guid]::NewGuid().ToString('N')
    $actor=Register 'Manager'; $target=Register 'Target'; $peer=Register 'Peer'; $high=Register 'Senior'
    $t=$target.id; $p=$peer.id; $a=$actor.id; $h=$high.id

    $null=Api POST '/users/@me/delete' 400 '' @{}
    $null=Api PATCH "/users/$p/profile" 403 $target.token @{bio='forbidden'}
    $mine=Api PATCH "/users/$t/profile" 200 $target.token @{bio='bio';pronouns='they/them'}
    Check ($mine.bio -eq 'bio' -and $mine.pronouns -eq 'they/them' -and !$mine.Contains('email')) 'Profile projection'
    $null=Api POST "/users/$p/delete" 403 $target.token @{}
    $null=Api POST "/users/$t/delete" 403 $target.token @{}
    $null=Api POST '/users/@me/delete' 400 $target.token
    $null=Api POST '/users/@me/delete' 400 $target.token @{password='wrongpass'}

    $settings=Sql $db "SELECT settings_index FROM dbo.users WHERE id=$t"
    $null=Sql $db @"
UPDATE dbo.users SET rights=128 WHERE id=$a;
INSERT dbo.guilds(id,name,owner_id,features,large,premium_tier,unavailable,welcome_screen,widget_enabled,nsfw,channel_ordering,member_count)
    VALUES(100,'transfer',$t,'[]',0,0,0,'{}',0,0,'[]',3),(101,'only member',$t,'[]',0,0,0,'{}',0,0,'[]',1);
INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,settings,bio) VALUES
    ($t,100,SYSUTCDATETIME(),0,0,0,'{}',''),($p,100,'2000-01-01',0,0,0,'{}',''),($h,100,SYSUTCDATETIME(),0,0,0,'{}',''),($t,101,SYSUTCDATETIME(),0,0,0,'{}','');
INSERT dbo.roles(id,guild_id,color,hoist,mentionable,name,permissions,position,colors) VALUES (200,100,0,0,0,'senior','0',4,'{}');
INSERT dbo.member_roles SELECT [index],200 FROM dbo.members WHERE id=$h AND guild_id=100;
INSERT dbo.emojis(id,animated,available,guild_id,user_id,managed,name,require_colons,roles) VALUES(300,0,1,100,$t,0,'e',1,'[]');
INSERT dbo.channels(id,created_at,type,nsfw,flags,owner_id) VALUES
    (401,SYSUTCDATETIME(),1,0,0,NULL),(403,SYSUTCDATETIME(),3,0,0,$t),(404,SYSUTCDATETIME(),3,0,0,NULL);
INSERT dbo.recipients(id,channel_id,user_id) VALUES (1,401,$t),(2,401,$p),(3,403,$t),(4,403,$p),(5,403,$h);
INSERT dbo.messages(id,channel_id,author_id,member_id,content,embeds,reactions,type) VALUES(500,403,$p,$t,'peer history','[]','[]',0),(501,403,$t,$t,'target history','[]','[]',0);
UPDATE dbo.channels SET last_message_id=501 WHERE id=403;
INSERT dbo.user_settings_protos(user_id,user_settings) VALUES($t,'{}'),($p,'{}');
INSERT dbo.teams(id,name,owner_user_id) VALUES(600,'team',$t),(601,'invite only',$t);
INSERT dbo.team_members(id,membership_state,permissions,team_id,user_id,role) VALUES
    (1,2,JSON_ARRAY('*'),600,$a,'admin'),(2,1,JSON_ARRAY('*'),601,$p,'admin');
INSERT dbo.applications(id,name,hook,bot_public,bot_require_code_grant,verify_key,flags,owner_id,team_id)
    VALUES(700,'shared application',0,0,0,'fixture',0,$t,600);
CREATE TABLE dbo.deletion_guard(user_id bigint REFERENCES dbo.users(id)); INSERT dbo.deletion_guard VALUES($t);
"@
    $null=Api POST '/users/@me/delete' 403 $target.token @{password=$password}
    $null=Api POST "/users/$a/delete" 403 $actor.token @{}
    $null=Api PATCH "/users/$t/profile" 403 $actor.token @{bio='forbidden'}
    $blocked=Api POST "/users/$t/delete" 409 $actor.token @{}
    Check ($blocked.message -like '*team*' -and (Sql $db "SELECT COUNT(*) FROM dbo.teams WHERE owner_user_id=$t") -eq '2') 'Pending team invitation cannot confer ownership'
    $null=Sql $db 'DELETE FROM dbo.teams WHERE id=601'
    $null=Api POST "/users/$t/delete" 409 $actor.token @{reason='rollback'}
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.instance_bans WHERE user_id=$t") -eq '0') 'Rolled back ban'
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.guilds WHERE owner_id=$t") -eq '2') 'Rolled back ownership and guild deletion'
    Check ((Sql $db 'SELECT COUNT(*) FROM dbo.channels WHERE id IN (401,403,404)') -eq '3') 'Rolled back DM deletion'
    $null=Api GET '/auth/whoami' 200 $target.token
    $null=Sql $db 'DROP TABLE dbo.deletion_guard'
    $null=Api POST "/users/$t/delete" 204 $actor.token @{reason='fixture'}
    $null=Api POST "/users/$t/delete" 404 $actor.token @{}
    $null=Api GET '/auth/whoami' 400 $target.token
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.users WHERE id=$t") -eq '0') 'Hard-deleted target'
    Check ((Sql $db 'SELECT owner_user_id FROM dbo.teams WHERE id=600') -eq $a) 'Accepted team administrator retained ownership'
    Check ((Sql $db 'SELECT owner_id FROM dbo.applications WHERE id=700 AND team_id=600') -eq $a) 'Team application was not cascaded away'
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.user_settings WHERE [index]=$settings") -eq '0') 'Removed legacy settings'
    Check ((Sql $db "SELECT user_id FROM dbo.user_settings_protos") -eq $p) 'Only target proto settings removed'
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.instance_bans WHERE user_id=$t AND reason='fixture'") -eq '1') 'One persistent ban'
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.guilds WHERE id=100 AND owner_id=$h AND member_count=2") -eq '1') 'Highest eligible role receives guild'
    Check ((Sql $db "SELECT user_id FROM dbo.emojis WHERE id=300") -eq $h) 'Transferred guild emoji'
    Check ((Sql $db 'SELECT COUNT(*) FROM dbo.guilds WHERE id=101') -eq '0') 'Deleted sole-member guild'
    Check ((Sql $db 'SELECT COUNT(*) FROM dbo.channels WHERE id=401') -eq '0') 'Removed managed paired DM'
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.channels WHERE id=403 AND owner_id IN ($p,$h) AND last_message_id=500") -eq '1') 'Preserved group DM with surviving owner and message'
    Check ((Sql $db 'SELECT COUNT(*) FROM dbo.channels WHERE id=404') -eq '1') 'Unrelated empty group untouched'
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.messages WHERE id=500 AND author_id=$p AND member_id IS NULL") -eq '1') 'Preserved peer-authored history'

    $guest=Register 'Guest' $false
    $null=Api POST '/users/@me/delete' 204 $guest.token
    $null=Api GET '/auth/whoami' 400 $guest.token
    $null=Sql $db @"
INSERT dbo.channels(id,created_at,type,nsfw,flags) VALUES(410,SYSUTCDATETIME(),1,0,0);
INSERT dbo.recipients(id,channel_id,user_id) VALUES(10,410,$a),(11,410,$p);
INSERT dbo.messages(id,channel_id,author_id,embeds,reactions,type) VALUES(510,410,$a,'[]','[]',0);
"@
    $null=Api POST '/users/@me/delete' 204 $peer.token @{password=$password}
    $null=Api GET '/auth/whoami' 400 $peer.token
    Check ((Sql $db "SELECT COUNT(*) FROM dbo.messages WHERE id=510 AND channel_id=410 AND author_id=$a") -eq '1') 'Self deletion retains the other participant and DM history'
    $null=Sql $db "UPDATE dbo.users SET rights=1 WHERE id=$a"
    $null=Api POST "/users/$h/delete" 204 $actor.token @{persistInstanceBan=$false}
    Check ((Sql $db 'SELECT COUNT(*) FROM dbo.instance_bans') -eq '1') 'Self and opted-out managed deletions did not add bans'
    $null=Api GET '/auth/whoami' 200 $actor.token
    Write-Output "Passed $checks lifecycle checks against a disposable SQL Server database."
} catch {
    if ($proc -and !$proc.HasExited) { $proc.Kill($true); $proc.WaitForExit() }
    if ($stdout) { Write-Warning (($stdout.GetAwaiter().GetResult() -split '\r?\n' | Select-Object -Last 24) -join "`n") }
    throw
} finally {
    if ($proc -and !$proc.HasExited) { $proc.Kill($true); $proc.WaitForExit() }
    if ($created) { $null=Sql master "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db]" }
    if (Test-Path -LiteralPath $keyPath) { Remove-Item -LiteralPath $keyPath }
}
