# SPDX-License-Identifier: AGPL-3.0-or-later
# Sourced only by Verify-Guilds.ps1 -ExtrasOnly, in its disposable LocalDB/loopback host.
$src = Api POST /guilds $owner @{name='Example server'} 201
$g = $src.id
$general = $src.channels[0].id
$role = Api POST "/guilds/$g/roles" $owner @{name='Library';permissions='1024'} 200
$category = Api POST "/guilds/$g/channels" $owner @{name='Rooms';type=4} 201
$voice = Api POST "/guilds/$g/channels" $owner @{name='Voice';type=2;parent_id=$category.id} 201
$private = Api POST "/guilds/$g/channels" $owner @{name='Unlisted';type=2;permission_overwrites=@(@{id=$g;type=0;deny='1048576';allow='0'},@{id=$role.id;type=0;deny='0';allow='1048576'})} 201
$other = Api POST /guilds $member @{name='Other'} 201
$h = $other.id
$template = Api POST "/guilds/$g/templates" $owner @{name='Rooms';description='first'} 200
$t = $template.code
Check ($template.source_guild_id -eq $g -and $template.serialized_source_guild.roles.id -contains $role.id) 'template source snapshot incomplete'
Check ((Api GET "/guilds/$g/templates" $owner $null 200)[0].code -eq $t) 'template list missing code'
Api GET "/guilds/$g/templates" $outsider $null 403 | Out-Null
Api POST "/guilds/$g/templates" $owner @{name='duplicate'} 400 | Out-Null
Api PATCH "/guilds/$h/templates/$t" $member @{name='not mine'} 404 | Out-Null
Check ((Api PATCH "/guilds/$g/templates/$t" $owner @{name='updated';description='second'} 200).description -eq 'second') 'metadata edit failed'
Api PATCH "/channels/$general" $owner @{topic='synced topic'} 200 | Out-Null
$snapshot = Api PUT "/guilds/$g/templates/$t" $owner $null 200
Check ($snapshot.serialized_source_guild.channels.topic -contains 'synced topic') 'sync failed to refresh snapshot'
Check ((Api GET "/guilds/templates/$t" $outsider $null 200).name -eq 'updated') 'cross-guild code lookup failed'
$clone = Api POST "/guilds/templates/$t" $outsider @{name='Cloned'} 201
$cloneGuild = Api GET "/guilds/$($clone.id)" $outsider $null 200
$cloned = Api GET "/guilds/$($clone.id)/channels" $outsider $null 200
$newVoice = @($cloned | Where-Object name -eq Voice)[0]
$newPrivate = @($cloned | Where-Object name -eq Unlisted)[0]
$newRole = @($cloneGuild.roles | Where-Object name -eq Library)[0]
Check ($newVoice.id -ne $voice.id -and $newVoice.parent_id -eq @($cloned | Where-Object name -eq Rooms)[0].id) 'cloned channel parent points outside new guild'
Check ($newPrivate.permission_overwrites.id -contains $clone.id -and $newPrivate.permission_overwrites.id -contains $newRole.id -and $newRole.id -ne $role.id) 'cloned overwrites did not remap role IDs'
Check ((Api GET "/guilds/templates/$t" $owner $null 200).usage_count -eq 1) 'clone usage counter not updated'
Api GET '/guilds/templates/discord:no-network' $owner $null 403 | Out-Null
Api DELETE "/guilds/$g/templates/$t" $owner $null 200 | Out-Null
Api GET "/guilds/templates/$t" $owner $null 404 | Out-Null

$welcome = @{enabled=$true; description='Hello'; welcome_channels=@(@{channel_id=$general;description='Start here';emoji_name='wave'})}
Api PATCH "/guilds/$g/welcome-screen" $owner $welcome 200 | Out-Null
Api PATCH "/guilds/$g/welcome-screen" $owner @{welcome_channels=@(@{channel_id=$other.channels[0].id;description='wrong guild'})} 404 | Out-Null
Check ((Api GET "/guilds/$g/welcome-screen" $owner $null 200).welcome_channels[0].channel_id -eq $general) 'welcome screen failed to persist/rollback'
Check ((Api GET "/guilds/$g/profile" $outsider $null 200).tag -eq 'EXAM') 'guild profile tag projection incorrect'
Api GET "/guilds/$g/widget" $owner $null 200 | Out-Null
Api PATCH "/guilds/$g/widget" $outsider @{enabled=$true;channel_id=$general} 403 | Out-Null
Api PATCH "/guilds/$g/widget" $owner @{enabled=$true;channel_id=$general} 200 | Out-Null
$widget = Api GET "/guilds/$g/widget.json" $null $null 200
Check ($widget.channels.id -contains $voice.id -and $widget.channels.id -notcontains $private.id -and $widget.members.username -contains 'owner' -and $widget.member_count -eq 1) 'incorrect public widget audience or channel visibility'
Check ($widget.instant_invite.Length -eq 6 -and (Api GET "/guilds/$g/widget.json" $null $null 200).instant_invite -eq $widget.instant_invite) 'widget invite was not reused'
Sql GuildSpec "IF (SELECT COUNT(*) FROM dbo.invites WHERE guild_id=$g AND inviter_id IS NULL AND max_age=86400 AND expires_at>SYSUTCDATETIME())<>1 THROW 51004,'incorrect widget invite',1;" | Out-Null
$svg = Invoke-WebRequest -Uri "$base/api/guilds/$g/shield.svg"
$svgText = if ($svg.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($svg.Content) } else { $svg.Content }
Check ($svg.StatusCode -eq 200 -and $svg.Headers['Content-Type'] -like 'image/svg+xml*' -and ([xml]$svgText).svg.title -eq 'Spacebar: 1 online') 'public shield is not valid SVG with recent presence'
Check ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($svgText))) -eq '77683d954cd14b6a5ad8a8fb6018bd993e36d8a646ac62945f808680a75b3bd1') 'public shield differs from badge-maker 6.0.0 + pinned logo output'
Check ((Api GET "/guilds/$g/widget.png?style=banner4" $null $null 400).message -eq 'Widget template does not exist.') 'missing pinned PNG template response differs'
Api GET "/guilds/$g/widget.png?style=invalid" $null $null 400 | Out-Null
Api PATCH "/guilds/$g/widget" $owner @{enabled=$false;channel_id=$general} 200 | Out-Null
Check ((Api GET "/guilds/$g/widget.json" $null $null 400).code -eq 50004) 'disabled widget publicly accessible'
Api GET "/guilds/$g/shield.svg" $null $null 400 | Out-Null
Api GET "/guilds/$g/widget.png" $null $null 400 | Out-Null
Check ((Api GET "/guilds/$g/member-verification" $owner $null 404).code -eq 10068) 'verification form response differs'
foreach ($path in "/guilds/$g/premium/subscriptions",'/users/@me/guilds/premium/subscription-slots',"/channels/$general/directory-entries","/guilds/$g/integrations") {
    $items = Api GET $path $owner $null 200
    Check ($items -is [array] -and $items.Length -eq 0) "unexpected upstream list response: $path"
}
Api GET "/guilds/$g/integrations" $outsider $null 403 | Out-Null
$domain = '/guilds/automations/email-domain-lookup'
Check ((Api POST $domain $owner @{email='test@GMAIL.COM';allow_multiple_guilds=$false;use_verification_code=$true} 400).errors.name._errors[0].code -eq 'EMAIL_IS_UNOFFICIAL') 'provider lookup did not match personal email'
Check ((Api POST $domain $owner @{email='test@research.example.edu';allow_multiple_guilds=$false;use_verification_code=$true} 200).has_matching_guild -eq $false) 'campus domain result differs'
Api POST "$domain/verify-code" $owner @{email='test@gmail.com';guild_id=$g;code='test'} 400 | Out-Null
Api POST "$domain/verify-code" $owner @{email='test@research.example.edu';guild_id=$g;code='test'} 501 | Out-Null
Api DELETE "/guilds/$g" $owner $null 204 | Out-Null
Api DELETE "/guilds/$h" $member $null 204 | Out-Null
Api DELETE "/guilds/$($clone.id)" $outsider $null 204 | Out-Null
Sql GuildSpec "IF EXISTS(SELECT 1 FROM dbo.templates) OR EXISTS(SELECT 1 FROM dbo.invites) THROW 51005,'orphaned template/invite',1;" | Out-Null
