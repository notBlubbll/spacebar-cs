// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
using System.Net.Http.Json;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static async Task<IResult> Register(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        Object(body);
        if (!Flag(body,"consent")) throw Field("consent","CONSENT_REQUIRED","You must agree to the Terms of Service and Privacy Policy.");
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db,configuration,ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        bool registrationGrant = await ConsumeRegistrationGrant(db, tx, http.Request, ct);
        if (!registrationGrant && (!policy.Get("register_allowNewRegistration",true) || policy.Get("register_disabled",false)))
            throw Field("username","REGISTRATION_DISABLED","Registration is disabled on this instance.");
        if (!registrationGrant) await RequireCaptcha(policy, "register_requireCaptcha", true, body, http, ct);
        // register.ts: pride-badge shape, then the AbuseIPDB/IPData screen, before any identity fields.
        var pride = PrideBadges(body);
        if (!registrationGrant) await ScreenRegistrationIp(policy, Ip(http), configuration, ct);
        string username = Username(Text(body,"username",256,true)!,policy.Get("limits_user_maxUsername",32));
        bool verificationRequired = policy.Get("login_requireVerification", false) && !policy.Get("defaults_user_verified", true);
        var email = Text(body,"email",254,policy.Get("register_email_required",false) || verificationRequired);
        if (email is not null) email = Email(email);
        var password = Text(body,"password",72,policy.Get("register_password_required",false));
        if (password is not null) ValidatePassword(password,policy.Get("register_password_minLength",8),"password");
        var dob = Text(body,"date_of_birth",10,policy.Get("register_dateOfBirth_required",true));
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly? birth = null;
        if (dob is not null)
        {
            if (!DateOnly.TryParseExact(dob,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var d) || d > today) throw Field("date_of_birth","DATE_OF_BIRTH_INVALID","Invalid date of birth.");
            if (d > today.AddYears(-policy.Get("register_dateOfBirth_minimum",13))) throw Field("date_of_birth","DATE_OF_BIRTH_UNDERAGE","You do not meet the minimum age.");
            birth = d;
        }
        // register.ts join-reason rules: the error is attached to join_reason when the body has that
        // key, otherwise to username (older clients only send username).
        var reasonField = body.TryGetProperty("join_reason", out _) ? "join_reason" : "username";
        var joinReason = Text(body,"join_reason",4000)?.Trim() ?? "";
        int reasonMin = policy.Get("register_joinReason_minLength",20), reasonMax = policy.Get("register_joinReason_maxLength",1000);
        if (policy.Get("register_joinReason_required",false) && joinReason.Length < reasonMin)
            throw Field(reasonField,"JOIN_REASON_REQUIRED", joinReason.Length > 0
                ? $"Tell us a bit more about why you want to join. Use at least {reasonMin} characters."
                : $"This instance asks why you want to join. Write at least {reasonMin} characters.");
        if (joinReason.Length > reasonMax) throw Field("join_reason","BASE_TYPE_BAD_LENGTH",$"Must be {reasonMax} or fewer in length.");
        // register.ts instanceAutomodMatch(joinReason, true): classify only the join reason, with the
        // same allow list and soft-a switch /api/admin/automod/test uses.
        if (joinReason.Length > 0 && await JoinReasonBlocked(db, tx, joinReason, ct))
            throw Field(reasonField,"JOIN_REASON_NOT_ALLOWED","Your answer contains words that aren't allowed on this instance.");
        // register.ts:395-396: identity-name moderation runs on the trimmed username and on
        // global_name (when sent) before the username blacklist/uniqueness checks.
        await AssertIdentityNameAllowed(db, tx, username, "username", ct);
        if (body.TryGetProperty("global_name", out var globalNameNode) && globalNameNode.ValueKind == JsonValueKind.String)
            await AssertIdentityNameAllowed(db, tx, globalNameNode.GetString()?.Trim(), "global_name", ct);
        var instanceInvite = Text(body,"instance_invite",64)?.Trim();
        bool inviteRequired = !registrationGrant && policy.Get("register_requireInvite",false);
        if (inviteRequired && string.IsNullOrEmpty(instanceInvite))
            throw InstanceInviteError("INVITE_ONLY","This instance is invite-only. Open the invite link a member sent you to sign up.");
        var guildInvite = Text(body,"invite",64)?.Trim();
        var fp = Text(body,"fingerprint",256) ?? Fingerprint(http);
        bool multiple = registrationGrant || policy.Get("register_allowMultipleAccounts",true);
        if (!multiple && string.IsNullOrWhiteSpace(fp)) throw Field("fingerprint","BASE_TYPE_REQUIRED","A fingerprint is required.");
        var hash = password is null ? null : BCrypt.Net.BCrypt.HashPassword(password,12);
        await using var checks = AccountSql.Command(db,"""
            SELECT CASE
              WHEN EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp OR fingerprint=@requestFp)) THEN 1
              WHEN EXISTS(SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE email=@email) THEN 2
              WHEN EXISTS(SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE bot=0 AND LOWER(username)=LOWER(@name)) THEN 4
              WHEN @multiple=0 AND EXISTS(SELECT 1 FROM dbo.users u CROSS APPLY OPENJSON(u.fingerprints) f WHERE f.[value]=@fp) THEN 2
              WHEN @limitEnabled=1 AND (SELECT COUNT_BIG(*) FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE created_at>DATEADD(millisecond,-@window,SYSUTCDATETIME())) >= @limit THEN 3
              ELSE 0 END;
            """,tx,("email",email),("name",username),("multiple",multiple),("fp",fp),("requestFp",Fingerprint(http)),("ip",Ip(http)),("ipHash",IpIdentity.Hash(configuration,Ip(http))),("limitEnabled",!registrationGrant && policy.Get("limits_absoluteRate_register_enabled",true)),("window",policy.Get("limits_absoluteRate_register_window",3600000)),("limit",policy.Get("limits_absoluteRate_register_limit",25)));
        switch ((int)(await checks.ExecuteScalarAsync(ct))!)
        {
            case 1: return Error(403,0,"Registration is unavailable.");
            case 2: throw Field("email","EMAIL_ALREADY_REGISTERED","Email is already registered.");
            case 3: throw Field("username","TOO_MANY_REGISTRATIONS","Too many registrations. Try again later.");
            case 4: throw Field("username","USERNAME_ALREADY_TAKEN","Username is unavailable. Try adding numbers, letters, underscores _ , or periods.");
        }
        // User.register: human accounts are pomelo, discriminator "0"; only bots generate a tag.
        // Legacy 4-digit accounts keep working because login matches username#tag (or email/phone).
        const string discriminator = "0";
        long id = snowflakes.Next();
        int settingsIndex = await CreateSettings(db,tx,ct);
        // Use SQL UTC for both the validity cutoff and the initial device's issue time.
        await using var create = AccountSql.Command(db,"""
            DECLARE @now datetime2 = SYSUTCDATETIME();
            INSERT INTO dbo.users (id,username,discriminator,email,data,fingerprints,settings_index,created_at,premium_since,rights,premium,premium_type,verified,
              desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,
              registration_ip,registration_ip_group,pride_badges)
            VALUES (@id,@name,@tag,@email,(SELECT @hash AS hash,CONVERT(varchar(33),@now,126)+'Z' AS valid_tokens_since FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
              @fps,@settings,@now,CASE WHEN @premium=1 THEN @now END,@rights,@premium,@premiumType,@verified,0,0,0,N'',0,@adult,0,0,0,0,0,0,0,0,@regIp,@regGroup,@pride);
            """,tx,("id",id),("settings",settingsIndex),("name",username),("tag",discriminator),("email",email),("hash",hash),("fps",JsonSerializer.Serialize(fp is null ? Array.Empty<string>() : new[] { fp })),
            ("rights",long.Parse(policy.Get("register_defaultRights","875069521787904"),CultureInfo.InvariantCulture)),("premium",policy.Get("defaults_user_premium",true)),("premiumType",policy.Get("defaults_user_premiumType",2)),("verified",policy.Get("defaults_user_verified",true)),("adult",birth <= today.AddYears(-18)),
            ("regIp",IpIdentity.Hash(configuration,Ip(http))),("regGroup",IpIdentity.HashGroup(configuration,Ip(http))),("pride", pride ?? "[]"));
        // register.ts claims the instance invite just before creating the account and releases it if
        // creation throws. A provided-but-unusable invite is only fatal when the instance requires one.
        string? inviteCode = null; long? inviterId = null;
        if (!string.IsNullOrEmpty(instanceInvite))
        {
            (inviteCode, inviterId) = await ClaimInstanceInvite(db, tx, instanceInvite, ct);
            if (inviteRequired && inviteCode is null)
                throw InstanceInviteError("INVALID_INVITE","This invite is invalid, expired or used up. Ask for a new invite link.");
        }
        try { await create.ExecuteNonQueryAsync(ct); }
        catch { if (inviteCode is not null) await ReleaseInstanceInvite(db, tx, inviteCode, ct); throw; }
        if (inviteCode is not null)
        {
            await using var invited = AccountSql.Command(db, """
                MERGE dbo.instance_invite_users AS target USING (SELECT @id AS user_id) AS source ON target.user_id=source.user_id
                WHEN MATCHED THEN UPDATE SET invite_code=@code, inviter_id=@inviter, joined_at=SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id,invite_code,inviter_id,joined_at,bonus_invites) VALUES (@id,@code,@inviter,SYSUTCDATETIME(),0);
                """, tx, ("id", id), ("code", inviteCode), ("inviter", inviterId));
            await invited.ExecuteNonQueryAsync(ct);
        }
        // register.ts stores join_reason and flips join_status to pending for manual approval.
        bool pending = !registrationGrant && policy.Get("register_requireApproval", false);
        if (joinReason.Length > 0 || pending)
        {
            await using var state = AccountSql.Command(db, """
                MERGE dbo.automod_user_state AS target USING (SELECT @id AS user_id) AS source ON target.user_id=source.user_id
                WHEN MATCHED THEN UPDATE SET join_reason=@reason, join_status=@status, updated_at=SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (user_id,join_reason,join_status) VALUES (@id,@reason,@status);
                """, tx, ("id", id), ("reason", joinReason.Length > 0 ? joinReason : (object)DBNull.Value), ("status", pending ? "pending" : (object)DBNull.Value));
            await state.ExecuteNonQueryAsync(ct);
        }
        if (pending)
        {
            // The account exists (upstream throws after saving), so commit before the field error.
            await tx.CommitAsync(ct);
            throw Field(reasonField,"ACCOUNT_PENDING_APPROVAL","Your account was created. A moderator needs to approve it before you can log in, so try logging in later.");
        }
        // register.ts:436-446: after the account exists, accept the guild invite unless the guild has
        // paused invites. The invite is resolved first so a bad/exhausted code never claims a use.
        GuildRequest? inviteJoin = null;
        if (!string.IsNullOrEmpty(guildInvite))
        {
            var target = await ResolveGuildInvite(db, tx, guildInvite, ct)
                ?? throw new AccountError(Error(404, 10006, "Unknown Invite"));
            if (target.Expired)
            {
                await using var drop = AccountSql.Command(db, "DELETE dbo.invites WHERE code=@code;", tx, ("code", target.Code));
                await drop.ExecuteNonQueryAsync(ct);
                throw new AccountError(Error(404, 10006, "Unknown Invite"));
            }
            inviteJoin = new GuildRequest(http, new GuildStore(db, tx, ct), id, snowflakes);
            await GuildEndpoints.JoinByInvite(inviteJoin, target.Guild, target.Code);
            await using var used = AccountSql.Command(db, "UPDATE dbo.invites SET uses=uses+1 WHERE code=@code;", tx, ("code", target.Code));
            await used.ExecuteNonQueryAsync(ct);
        }
        if (email is not null && !policy.Get("defaults_user_verified",true))
        {
            var mailer = await AccountMailer.Open(db, tx, configuration, ct);
            await SendAction(db, tx, mailer, id, email, false, ct);
        }
        IResult result;
        if (verificationRequired)
        {
            // A fresh registration must not sidestep a required verification step.
            result = Results.Json(new { token=(string?)null, verification_required=true });
        }
        else
        {
            var token = await sessions.IssueAsync(db,tx,id,Ip(http),ct);
            result = Results.Json(new { token });
        }
        await tx.CommitAsync(ct);
        if (inviteJoin is not null)
            foreach (var (recipient, eventName, eventData) in inviteJoin.Events)
                http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(recipient, eventName, eventData);
        var stopping = http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        try { await GuildEndpoints.AutoJoinRegisteredAsync(http, id, false, stopping); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception e)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.Accounts").LogWarning(
                "Post-registration auto-join failed for user {UserId} ({ErrorType}); the account was committed.", id, e.GetType().Name);
        }
        return result;
    }

    // ---- registration helpers (discord-oss register.ts) -----------------------------------------

    // isPrideBadgeSelection checks every slug against the catalog (PrideFlagsEndpoints owns it).
    private const int PrideBadgeCatalogSize = 85;
    private static string? PrideBadges(JsonElement body)
    {
        if (!body.TryGetProperty("pride_badges", out var flags) || flags.ValueKind == JsonValueKind.Null) return null;
        if (flags.ValueKind != JsonValueKind.Array) throw Field("pride_badges","BASE_TYPE_INVALID","Choose flags from the pride badge catalog.");
        var list = new List<string>();
        foreach (var item in flags.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } slug || !PrideFlagsEndpoints.IsCatalogSlug(slug))
                throw Field("pride_badges","BASE_TYPE_INVALID","Choose flags from the pride badge catalog.");
            list.Add(slug);
        }
        if (list.Count > PrideBadgeCatalogSize) throw Field("pride_badges","BASE_TYPE_INVALID","Choose flags from the pride badge catalog.");
        return JsonSerializer.Serialize(list);
    }

    private static async Task<bool> JoinReasonBlocked(SqlConnection db, SqlTransaction tx, string text, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT settings FROM dbo.instance_automod_config WHERE id=1;", tx);
        if (await cmd.ExecuteScalarAsync(ct) is not string json || json.Length == 0) return false;
        // Only the two values the matcher takes; the settings bag also holds sections this
        // registration check does not need (and must not fail on).
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var allow = root.TryGetProperty("allowList", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                : [];
            bool softA = root.TryGetProperty("slurs", out var slurs) && slurs.ValueKind == JsonValueKind.Object
                && slurs.TryGetProperty("includeSoftA", out var flag) && flag.ValueKind == JsonValueKind.True;
            return InstanceAutomod.MatchesSlur(text, allow, softA);
        }
        catch (JsonException) { return false; }
    }

    // register.ts inviteError: the same code is attached to username and instance_invite.
    private static AccountError InstanceInviteError(string code, string message) => new(Fields(["username","instance_invite"], code, message));

    private static async Task<(string? Code, long? Inviter)> ClaimInstanceInvite(SqlConnection db, SqlTransaction tx, string code, CancellationToken ct)
    {
        // isInviteCode: 6..32 alphanumerics (instance_invites.code is varchar(32)).
        if (code.Length is < 6 or > 32 || !code.All(char.IsAsciiLetterOrDigit)) return (null, null);
        await using var claim = AccountSql.Command(db, """
            UPDATE dbo.instance_invites SET uses=uses+1 OUTPUT inserted.code, inserted.creator_id
            WHERE code=@code AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at>SYSUTCDATETIME()) AND (max_uses=0 OR uses<max_uses)
              AND (creator_id IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.users WHERE users.id=instance_invites.creator_id AND (users.disabled=1 OR users.deleted=1)));
            """, tx, ("code", code));
        await using var reader = await claim.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (null, null);
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    private static async Task ReleaseInstanceInvite(SqlConnection db, SqlTransaction tx, string code, CancellationToken ct)
    {
        await using var release = AccountSql.Command(db, "UPDATE dbo.instance_invites SET uses=uses-1 WHERE code=@code AND uses>0;", tx, ("code", code));
        await release.ExecuteNonQueryAsync(ct);
    }

    private sealed record GuildInviteTarget(string Code, long Guild, long? Inviter, bool Expired);

    // Invite.resolveCode: exact code first, then a lowercase vanity URL. Invite.joinGuild deletes an
    // expired/exhausted invite and throws UNKNOWN_INVITE.
    private static async Task<GuildInviteTarget?> ResolveGuildInvite(SqlConnection db, SqlTransaction tx, string code, CancellationToken ct)
    {
        async Task<GuildInviteTarget?> Find(string value, bool vanity)
        {
            await using var cmd = AccountSql.Command(db, """
                SELECT code,guild_id,inviter_id,
                  CASE WHEN expires_at IS NOT NULL AND expires_at<=SYSUTCDATETIME() THEN 1
                       WHEN max_uses<>0 AND uses>=max_uses THEN 1 ELSE 0 END
                FROM dbo.invites WITH (UPDLOCK,HOLDLOCK)
                WHERE code=@code AND (@vanity=0 OR vanity_url=1);
                """, tx, ("code", value), ("vanity", vanity));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new(reader.GetString(0), reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt32(3) == 1);
        }
        var target = await Find(code, false);
        if (target is null && code.ToLowerInvariant() is var lower && lower != code) target = await Find(lower, true);
        return target;
    }

    private static readonly ConcurrentDictionary<string, DateTimeOffset> BlockedRegistrationIps = new(StringComparer.Ordinal);

    // register.ts IP checks: a blocked address is remembered for 24 hours; a failed lookup is treated
    // as "no opinion" (the clients return null). Only runs with a key and third-party requests on.
    private static async Task ScreenRegistrationIp(Policy policy, string? ip, IConfiguration configuration, CancellationToken ct)
    {
        if (ip is null) return;
        bool abuse = policy.Get("register_enableAbuseIpDb", false), ipdata = policy.Get("register_enableIpData", false);
        if (!abuse && !ipdata) return;
        if (!configuration.GetValue("Spacebar:externalRequests:thirdParty", false)) return;
        if (BlockedRegistrationIps.TryGetValue(ip, out var until) && until > DateTimeOffset.UtcNow)
            throw new AccountError(Error(400, 0, "Your IP is blocked from registration"));
        string? reason = null;
        try
        {
            if (abuse && policy.Get<string?>("security_abuseIpDbApiKey", null) is { Length: > 0 } abuseKey)
                reason = await AbuseIpDbReason(abuseKey, ip, policy.Get("register_blockAbuseIpDbAboveScore", 75), ct);
            if (reason is null && ipdata && policy.Get<string?>("security_ipdataApiKey", null) is { Length: > 0 } ipdataKey)
                reason = await IpDataReason(ipdataKey, ip, policy, ct);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested) { return; }
        if (reason is null) return;
        BlockedRegistrationIps[ip] = DateTimeOffset.UtcNow.AddHours(24);
        throw new AccountError(Error(400, 0, "Your IP is blocked from registration"));
    }

    private static async Task<string?> AbuseIpDbReason(string key, string ip, int threshold, CancellationToken ct)
    {
        using (var list = new HttpRequestMessage(HttpMethod.Get, "https://api.abuseipdb.com/api/v2/blacklist"))
        {
            list.Headers.TryAddWithoutValidation("Key", key); list.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var answer = await AccountProvider.SendAsync(list, ct);
            if (answer.IsSuccessStatusCode && await answer.Content.ReadFromJsonAsync<JsonElement>(ct) is var json
                && json.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array)
                foreach (var row in rows.EnumerateArray())
                    if (row.TryGetProperty("ipAddress", out var address) && address.GetString() == ip
                        && row.TryGetProperty("abuseConfidenceScore", out var score) && score.GetInt32() >= threshold)
                        return $"AbuseIPDB score >= {threshold} (BLACKLIST)";
        }
        using (var check = new HttpRequestMessage(HttpMethod.Get, "https://api.abuseipdb.com/api/v2/check?ipAddress=" + Uri.EscapeDataString(ip)))
        {
            check.Headers.TryAddWithoutValidation("Key", key); check.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var answer = await AccountProvider.SendAsync(check, ct);
            if (answer.IsSuccessStatusCode && await answer.Content.ReadFromJsonAsync<JsonElement>(ct) is var json
                && json.TryGetProperty("data", out var data) && data.TryGetProperty("abuseConfidenceScore", out var score) && score.GetInt32() >= threshold)
                return $"AbuseIPDB score >= {threshold} (CHECK)";
        }
        return null;
    }

    private static async Task<string?> IpDataReason(string key, string ip, Policy policy, CancellationToken ct)
    {
        var uri = new Uri("https://eu-api.ipdata.co/" + Uri.EscapeDataString(ip) + "?api-key=" + Uri.EscapeDataString(key));
        using var answer = await AccountProvider.GetAsync(uri, ct);
        if (!answer.IsSuccessStatusCode) return null;
        var info = await answer.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (info.ValueKind != JsonValueKind.Object) return null;
        if (info.TryGetProperty("threat", out var threat) && threat.ValueKind == JsonValueKind.Object)
        {
            var blocked = policy.Get("register_blockIpDataCoThreatTypes", Array.Empty<string>());
            foreach (var property in threat.EnumerateObject())
                if (property.Name.StartsWith("is_", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.True
                    && blocked.Contains(property.Name[3..], StringComparer.OrdinalIgnoreCase))
                    return $"IPData.co threat type {property.Name[3..]}";
        }
        if (info.TryGetProperty("asn", out var asn) && asn.ValueKind == JsonValueKind.Object)
        {
            string? type = asn.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            string? number = asn.TryGetProperty("asn", out var n) ? n.ValueKind == JsonValueKind.String ? n.GetString() : n.ValueKind == JsonValueKind.Number ? n.GetRawText() : null : null;
            if (!string.IsNullOrEmpty(type) && policy.Get("register_blockAsnTypes", Array.Empty<string>()).Contains(type, StringComparer.OrdinalIgnoreCase))
                return $"IPData.co ASN type {type} is blocked";
            if (!string.IsNullOrEmpty(number) && policy.Get("register_blockAsns", Array.Empty<string>()).Contains(number, StringComparer.OrdinalIgnoreCase))
                return $"IPData.co ASN {number} is blocked";
        }
        return null;
    }

    private static async Task<IResult> Login(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        string login = Text(body,"login",254,true)!.Trim();
        string password = Text(body,"password",72,true)!;
        bool undelete = Flag(body,"undelete");
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db,configuration,ct);
        await RequireCaptcha(policy, "login_requireCaptcha", false, body, http, ct);
        // User.loginWhere: phone, email, or a non-bot username with its discriminator ("0" for pomelo).
        // login_allowUsername is a local mod switch (default on): off means email/phone only, while
        // phone numbers stay stored and usable.
        bool allowUsername = policy.Get("login_allowUsername", true);
        string name = login, discriminator = "0";
        int tagAt = login.LastIndexOf('#');
        if (tagAt > 0 && login.Length - tagAt == 5 && login.AsSpan(tagAt + 1).ToString().All(char.IsAsciiDigit))
        { name = login[..tagAt]; discriminator = login[(tagAt + 1)..]; }
        string lookupSql = "SELECT TOP (1) id,JSON_VALUE(data,'$.hash') FROM dbo.users WHERE email=@login OR phone=@login"
            + (allowUsername ? " OR (bot=0 AND username=@name AND discriminator=@discriminator)" : "") + ";";
        await using var lookup = AccountSql.Command(db, lookupSql, null,
            ("login",login),("name",name),("discriminator",discriminator));
        long id = 0;
        string? hash = null;
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { id = reader.GetInt64(0); hash = reader.IsDBNull(1) ? null : reader.GetString(1); }
        var ipHash = IpIdentity.Hash(configuration, Ip(http));
        if (id != 0) await AssertLoginNotLocked(db, id, ipHash, policy, ct);
        if (!Matches(password,hash))
        {
            if (id != 0) await RecordFailedLogin(db, id, ipHash, policy, ct);
            return InvalidLogin();
        }
        if (id != 0) await ClearFailedLogins(db, id, ipHash, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        bool disabled, deleted, mfa, webauthn, totp = false, sms = false; long rights = 0, flags = 0;
        int? standing = null;
        DateTime? ageUntil = null, suspendedUntil = null;
        string? join = null;
        await using (var check = AccountSql.Command(db,"""
            SELECT u.verified,u.disabled,u.deleted,u.mfa_enabled,u.webauthn_enabled,u.account_standing,u.age_restricted_until,s.suspended_until,s.join_status,
              u.totp_secret,JSON_VALUE(u.data,'$.sms_mfa_enabled'),u.rights,u.flags
            FROM dbo.users u WITH (UPDLOCK,HOLDLOCK)
            LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id
            WHERE u.id=@id AND JSON_VALUE(u.data,'$.hash') COLLATE Latin1_General_100_BIN2=@hash;
            """,tx,("id",id),("hash",hash),("ip",Ip(http)),("ipHash",ipHash),("fp",Fingerprint(http))))
        await using (var reader = await check.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return InvalidLogin();
            if (policy.Get("login_requireVerification",false) && !reader.GetBoolean(0)) throw Field("login","ACCOUNT_LOGIN_VERIFICATION_EMAIL","Email verification is required.");
            disabled=reader.GetBoolean(1); deleted=reader.GetBoolean(2); mfa=reader.GetBoolean(3); webauthn=reader.GetBoolean(4);
            if (!reader.IsDBNull(5)) standing = reader.GetInt32(5);
            if (!reader.IsDBNull(6)) ageUntil = AccountSql.Utc(reader.GetValue(6)).UtcDateTime;
            if (!reader.IsDBNull(7)) suspendedUntil = AccountSql.Utc(reader.GetValue(7)).UtcDateTime;
            if (!reader.IsDBNull(8)) join = reader.GetString(8);
            totp = !reader.IsDBNull(9) && !string.IsNullOrEmpty(reader.GetString(9));
            sms = !reader.IsDBNull(10) && reader.GetString(10) == "true";
            rights = reader.GetInt64(11);
            flags = reader.IsDBNull(12) ? 0 : Convert.ToInt64(reader.GetValue(12), CultureInfo.InvariantCulture);
        }
        // login.ts: a staff-disabled account cannot be restored by undelete.
        bool staffDisabled = (flags & UserDisabledFlag) != 0;
        bool needsRestore = undelete && (deleted || disabled) && !staffDisabled;
        // login.ts checks the address ban after the password (403) and before the pending/suspended
        // refusals, except for staff accounts.
        if ((rights & AdminAccess.StaffRights) == 0 && await IsLoginIpBanned(db, tx, id, http, configuration, ct))
            return Error(403, 0, "Sign-in from this network is blocked on this instance");
        // login.ts refuses pending/rejected/age/suspension with field codes before the 20011/20013 disabled path.
        var hint = AppealHint(http);
        if (SignInRefusal(join, ageUntil, suspendedUntil, hint) is { } refusal) return refusal;
        if (deleted && !undelete) return Error(400,20011,"This account is scheduled for deletion.");
        // login.ts:113-116: standing suspension or a disabled account (unless undelete and not
        // staff-disabled) is 20013; the appeal hint only for a suspension/staff disable.
        if (standing == AgeVerification.StandingSuspended || (disabled && (!undelete || staffDisabled)))
            return Error(400,20013,"This account is disabled." + (standing == AgeVerification.StandingSuspended || staffDisabled ? hint : ""));
        if (webauthn)
        {
            // The undelete restore happens after a successful assertion (mfa route), never here.
            var challenge = await StartWebAuthn(db, tx, id, http, totp, sms, needsRestore, ct);
            await tx.CommitAsync(ct);
            return challenge;
        }
        if (mfa)
        {
            string ticket = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(40));
            // Single-statement ticket stamp on the caller's connection and transaction.
            await using (var ef = EfAccountReads.Bound(db, tx))
                await EfAccountReads.SetTotpTicket(ef, id, TicketHash(ticket), ct);
            // mfa/#authenticator_type.ts only un-disables/un-deletes after the factor verifies, so
            // remember that this ticket came from an undelete login.
            if (needsRestore)
            {
                await using var mark = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.undelete_ticket',@ticket) WHERE id=@id;", tx, ("ticket", TicketHash(ticket)), ("id", id));
                await mark.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            // mfa.ts loginMfaResponse: the client reads these flags to pick the challenge form.
            return Results.Json(new {
                user_id = AccountSql.Id(id), token = (string?)null, mfa = true, sms, totp, backup = true,
                webauthn = (object?)null, ticket, login_instance_id = Guid.NewGuid().ToString()
            });
        }
        if (needsRestore)
        {
            // Single-statement restore on the caller's connection and transaction.
            await using (var ef = EfAccountReads.Bound(db, tx))
                await EfAccountReads.RestoreUser(ef, id, ct);
        }
        string token = await sessions.IssueAsync(db,tx,id,Ip(http),ct);
        var settings = await ReadSettings(db,id,tx,ct);
        await tx.CommitAsync(ct);
        // login.ts returns exactly user_id, token and user_settings (no full settings object).
        return Results.Json(new { user_id = AccountSql.Id(id), token, user_settings = new { locale = settings["locale"], theme = settings["theme"] }, grants = AccountGrants, rpc_tokens = Array.Empty<object>() });
    }

    // ---- login attempt counters / lockout (discord-oss instanceAutomod.ts assertLoginNotLocked,
    // recordFailedLogin, clearFailedLogins) -------------------------------------------------------
    // Upstream keeps these counters in its generic RateLimit table. This port has dbo.rate_windows
    // for exactly that shape of window (Database/0029_rate_policy.sql), so the same two keys are
    // used: one per account+address (limit N) and one account-wide (limit N*10) that only locks an
    // unknown address. A successful password clears the per-address key, never the account-wide one.
    private const int LoginAccountWideFactor = 10;
    // UserFlags.FLAGS.DISABLED (1 << 41): only staff accounts are disabled with this bit set.
    private const long UserDisabledFlag = 1L << 41;

    private static string LoginKey(long id, string? ipHash) =>
        ipHash is null ? $"automod-login:{id}" : $"automod-login:{id}:{ipHash}";

    private static async Task<(int Hits, DateTime Expires)?> PeekLoginWindow(SqlConnection db, string key, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT hits,expires_at FROM dbo.rate_windows WHERE [key]=@key;", null, ("key", key));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? (reader.GetInt32(0), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc))
            : null;
    }

    private static async Task HitLoginWindow(SqlConnection db, string key, string executor, int limit, int windowSeconds, CancellationToken ct)
    {
        // Same atomic MERGE the shared limiter uses (Operations/StoredRateWindows.cs): an expired
        // window restarts, an over-budget one only extends its expiry, otherwise one hit is counted.
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.rate_windows AS target
            USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
            WHEN MATCHED THEN
                UPDATE SET
                    hits = CASE WHEN target.expires_at <= SYSUTCDATETIME() THEN 1 WHEN target.blocked = 1 THEN target.hits ELSE target.hits + 1 END,
                    blocked = CASE WHEN target.expires_at <= SYSUTCDATETIME() THEN 0 WHEN target.blocked = 1 THEN 1 WHEN target.hits + 1 > @limit THEN 1 ELSE 0 END,
                    expires_at = CASE WHEN target.expires_at <= SYSUTCDATETIME() THEN DATEADD(second, @window, SYSUTCDATETIME())
                        WHEN target.blocked = 1 THEN DATEADD(second, @window, target.expires_at) ELSE target.expires_at END
            WHEN NOT MATCHED THEN
                INSERT ([key], executor_id, hits, blocked, expires_at)
                VALUES (@key, @executor, 1, 0, DATEADD(second, @window, SYSUTCDATETIME()));
            """, null, ("key", key), ("executor", executor), ("limit", limit), ("window", windowSeconds));
        cmd.CommandTimeout = 15;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> KnownLoginAddress(SqlConnection db, long id, string? ipHash, CancellationToken ct)
    {
        if (ipHash is null) return false;
        await using var cmd = AccountSql.Command(db, """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.sessions WHERE user_id=@id AND last_seen_ip=@hash)
              OR EXISTS(SELECT 1 FROM dbo.users WHERE id=@id AND registration_ip=@hash) THEN 1 ELSE 0 END;
            """, null, ("id", id), ("hash", ipHash));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private static async Task AssertLoginNotLocked(SqlConnection db, long id, string? ipHash, Policy policy, CancellationToken ct)
    {
        int max = policy.Get("automod_login_maxFailedAttemptsPerAccount", 10);
        if (max <= 0) return;
        var now = DateTime.UtcNow;
        (int Hits, DateTime Expires)? locked = null;
        if (await PeekLoginWindow(db, LoginKey(id, ipHash), ct) is { } perAddress && perAddress.Expires > now && perAddress.Hits >= max)
            locked = perAddress;
        else if (await PeekLoginWindow(db, LoginKey(id, null), ct) is { } accountWide && accountWide.Expires > now
                 && accountWide.Hits >= max * LoginAccountWideFactor && !await KnownLoginAddress(db, id, ipHash, ct))
            locked = accountWide;
        if (locked is not { } row) return;
        int minutes = Math.Max(1, (int)Math.Ceiling((row.Expires - now).TotalMinutes));
        throw new AccountError(Fields(["login", "password"], "ACCOUNT_LOGIN_LOCKED",
            $"Too many failed sign-ins for this account. Try again in {minutes} minute{(minutes == 1 ? "" : "s")}."));
    }

    private static async Task RecordFailedLogin(SqlConnection db, long id, string? ipHash, Policy policy, CancellationToken ct)
    {
        int max = policy.Get("automod_login_maxFailedAttemptsPerAccount", 10);
        if (max <= 0) return;
        int window = Math.Max(1, policy.Get("automod_login_lockoutMinutes", 15)) * 60;
        var executor = AccountSql.Id(id);
        if (ipHash is not null) await HitLoginWindow(db, LoginKey(id, ipHash), executor, max, window, ct);
        await HitLoginWindow(db, LoginKey(id, null), executor, max * LoginAccountWideFactor, window, ct);
    }

    private static async Task ClearFailedLogins(SqlConnection db, long id, string? ipHash, CancellationToken ct)
    {
        if (ipHash is null) return;
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.rate_windows WHERE [key]=@key;", null, ("key", LoginKey(id, ipHash)));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // login.ts refuse(): the same code is attached to both login and password. Dates use JS toUTCString's shape.
    private static IResult? SignInRefusal(string? join, DateTime? ageUntil, DateTime? suspendedUntil, string hint)
    {
        if (join == "pending") return Fields(["login", "password"], "ACCOUNT_PENDING_APPROVAL",
            $"Your account is waiting for a moderator to approve it. Try again once it's approved.{hint}");
        if (join == "rejected") return Fields(["login", "password"], "ACCOUNT_NOT_APPROVED", "A moderator didn't approve this account.");
        var now = DateTime.UtcNow;
        if (ageUntil is { } age && age > now) return Fields(["login", "password"], "ACCOUNT_SUSPENDED",
            $"This account is suspended for a minimum age violation.{hint}");
        if (suspendedUntil is { } until && until > now) return Fields(["login", "password"], "ACCOUNT_SUSPENDED",
            $"This account is suspended until {until.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture)} for breaking the rules.{hint}");
        return null;
    }

    private static async Task<bool> IsLoginIpBanned(SqlConnection db, SqlTransaction tx, long id, HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0
              AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp)) THEN 1 ELSE 0 END;
            """, tx, ("id", id), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(configuration, Ip(http))), ("fp", Fingerprint(http)));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private static string AppealHint(HttpContext http)
    {
        var settings = http.RequestServices.GetRequiredService<InstanceSettings>();
        var origin = Uri.TryCreate(settings.Api, UriKind.Absolute, out var configured)
            ? configured.GetLeftPart(UriPartial.Authority)
            : $"{http.Request.Scheme}://{http.Request.Host}";
        return $" To see why or send an appeal, go to {origin}/appeal.";
    }

    private static string TicketHash(string ticket) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));
    private static async Task<IResult> CompleteTotp(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        var ticket = Text(body,"ticket",128,true)!;
        var code = Text(body,"code",16,true)!;
        var invalid = Error(400,60008,"Invalid two-factor code.");
        var pieces = ticket.Split('.');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pieces.Length != 2 || pieces[1].Length != 80 || !long.TryParse(pieces[0], NumberStyles.None,CultureInfo.InvariantCulture,out long issued) || issued > now || issued < now-300) return invalid;
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db,configuration,ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var consume = AccountSql.Command(db,$"""
            DECLARE @out TABLE (id bigint, totp_secret nvarchar(max), undelete int);
            UPDATE u SET totp_last_ticket=NULL, data=JSON_MODIFY(data,'$.undelete_ticket',NULL)
            OUTPUT inserted.id,inserted.totp_secret,
              CASE WHEN JSON_VALUE(deleted.data,'$.undelete_ticket')=@ticket THEN 1 ELSE 0 END INTO @out
            FROM dbo.users u
            WHERE totp_last_ticket=@ticket AND mfa_enabled=1 AND webauthn_enabled=0
              AND (disabled=0 AND deleted=0 OR JSON_VALUE(data,'$.undelete_ticket')=@ticket) AND (@verification=0 OR verified=1)
              AND {AgeVerification.SignInOpen}
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT id, totp_secret, undelete FROM @out;
            """,tx,("ticket",TicketHash(ticket)),("verification",policy.Get("login_requireVerification",false)),("ip",Ip(http)),("ipHash",IpIdentity.Hash(configuration,Ip(http))),("fp",Fingerprint(http)));
        long id; string? secret; bool undelete;
        await using (var reader = await consume.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return invalid;
            id = reader.GetInt64(0); secret = reader.IsDBNull(1) ? null : reader.GetString(1); undelete = reader.GetInt32(2) == 1;
        }
        if (!await UseFactor(db,tx,id,secret,code,now,ct))
        {
            await tx.CommitAsync(ct); // A failed attempt spends this challenge too.
            return invalid;
        }
        if (undelete)
        {
            await using var restore = AccountSql.Command(db,"UPDATE dbo.users SET disabled=0,deleted=0 WHERE id=@id;",tx,("id",id));
            await restore.ExecuteNonQueryAsync(ct);
        }
        var token = await sessions.IssueAsync(db,tx,id,Ip(http),ct);
        var settings = await ReadSettings(db,id,tx,ct);
        await tx.CommitAsync(ct);
        // mfa/#authenticator_type.ts: the completion response shares the login shape.
        return Results.Json(new { user_id = AccountSql.Id(id), token, user_settings = new { locale = settings["locale"], theme = settings["theme"] }, grants = AccountGrants, rpc_tokens = Array.Empty<object>() });
    }

    internal static bool ValidTotp(string? secret, string code, long unixSeconds)
    {
        if (string.IsNullOrWhiteSpace(secret) || code.Length != 6 || !code.All(char.IsAsciiDigit)) return false;
        var key = new List<byte>(); int bits = 0, buffer = 0;
        foreach (char c in secret.TrimEnd('=').ToUpperInvariant())
        {
            int n = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c);
            if (n < 0) return false;
            buffer = (buffer << 5) | n; bits += 5;
            if (bits >= 8) { bits -= 8; key.Add((byte)(buffer >> bits)); }
        }
        if (key.Count < 10) return false;
        Span<byte> step = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(step,unixSeconds/30);
        byte[] digest = HMACSHA1.HashData(key.ToArray(),step);
        var offset = digest[^1] & 15;
        var n32 = BinaryPrimitives.ReadInt32BigEndian(digest.AsSpan(offset)) & int.MaxValue;
        var expected = (n32 % 1_000_000).ToString("D6",CultureInfo.InvariantCulture);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected),Encoding.ASCII.GetBytes(code));
    }
}

public static partial class AccountEndpoints
{
    // ---- documented "already authenticated" bootstrap responses -------------------------------

    // Client account grants (accounts.ts): Phoenix's access gate needs the integrated storage
    // grant to unlock the new client.
    private static readonly string[] AccountGrants = ["com.discord.libdiscord.storage.integrated"];

    // The token the caller presented, as the client sent it.
    private static string? PresentedToken(HttpContext http)
    {
        var value = http.Request.Headers.Authorization.ToString().Trim();
        if (value.Length == 0) return null;
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : value;
    }

    // The login-completed body the docs link to from the passwordless/conditional notes.
    private static async Task<IResult> Bootstrap(HttpContext http, long userId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var settings = await ReadSettings(db, userId, null, ct);
        return Results.Json(new
        {
            user_id = AccountSql.Id(userId),
            token = PresentedToken(http),
            user_settings = new { locale = settings["locale"], theme = settings["theme"] },
            grants = AccountGrants,
            rpc_tokens = Array.Empty<object>()
        });
    }

    // Optional authentication: an unusable token is anonymous instead of an error.
    private static Task<long?> CurrentUser(HttpContext http, SpacebarSessions sessions, CancellationToken ct) =>
        sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);

    // authentication.mdx /auth/login: "If this endpoint is requested with a valid authentication
    // token, a success response will be returned irrespective of the request body."
    private static async Task<IResult> LoginOrCurrentSession(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        if (await CurrentUser(http, sessions, ct) is long current) return await Bootstrap(http, current, database, ct);
        return await Login(body, http, database, sessions, configuration, ct);
    }

    // authentication.mdx /auth/register: same short circuit (response is {token, show_verification_form?}).
    private static async Task<IResult> RegisterOrCurrentSession(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        if (await CurrentUser(http, sessions, ct) is long)
            return Results.Json(new { token = PresentedToken(http) });
        return await Register(body, http, database, sessions, snowflakes, configuration, ct);
    }

    // authentication.mdx /auth/{passwordless,conditional}/start: with a valid token the login is
    // already complete, so generating a WebAuthn challenge would be pointless.
    private static async Task<IResult> PasswordlessStartOrCurrentSession(HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        if (await CurrentUser(http, sessions, ct) is long current) return await Bootstrap(http, current, database, ct);
        return await PasswordlessStart(http, database, ct);
    }

    // ---- POST /auth/handoff/exchange: add the documented partial `user` -----------------------

    private static async Task<IResult> ExchangeHandoffWithUser(JsonElement? body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var handoffBody = body ?? JsonSerializer.SerializeToElement(new { });
        var result = await ExchangeHandoff(handoffBody, http, database, sessions, ct);
        // Invalid, replayed and wrong-key exchanges keep their documented error body.
        if (result is not IValueHttpResult { Value: { } value }) return result;
        if (JsonSerializer.SerializeToNode(value, value.GetType()) is not JsonObject json || json["token"] is null) return result;
        var token = Text(handoffBody, "handoff_token", 256);
        if (token is null || !long.TryParse(token.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out long user) || user <= 0)
            return result;
        await using var db = await database.OpenAsync(ct);
        json["user"] = JsonSerializer.SerializeToNode(await ReadUser(db, user, false, null, ct));
        return Results.Json(json, statusCode: (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK);
    }

    // ---- GET /auth/sessions: the documented cap ------------------------------------------------

    private static async Task<IResult> ListSessionsCapped(HttpContext http, CancellationToken ct)
    {
        var result = await ListSessions(http, ct);
        if (result is not IValueHttpResult { Value: { } value }) return result;
        if (JsonSerializer.SerializeToNode(value, value.GetType()) is not JsonObject json) return result;
        // authentication.mdx: "Returns up to 50 of the user's active authentication sessions."
        // The native list is oldest-first, so dropping from the front keeps the newest 50.
        if (json["user_sessions"] is JsonArray sessions)
            while (sessions.Count > 50) sessions.RemoveAt(0);
        return Results.Json(json);
    }

    // ---- POST /auth/register/phone: actually start the phone verification ---------------------
    // The response shape stays the native one pinned by missing_misc_contract.py
    // ({phone, verification_required, registered, token}); the documented part that was missing is
    // that a verification code is really created (and sent when an SMS transport is configured).

    internal static async Task<IResult> RegisterPhoneGap(JsonElement? body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var raw = Text(body, "phone", 32);
        if (raw is null) throw Field("phone", "BASE_TYPE_REQUIRED", "This field is required.");
        var phone = NormalizePhone(raw);
        await using var db = await database.OpenAsync(ct);
        // No account exists yet, so the verification row is keyed by the number alone.
        await SendPhoneCode(db, phone, null, config, ct);
        return Results.Json(new
        {
            phone = "+" + new string('*', Math.Max(phone.Length - 5, 0)) + phone[^4..],
            verification_required = true,
            registered = false,
            token = (string?)null
        });
    }

    // ---- POST /auth/authorize-ip: record the address ------------------------------------------
    // There is no new-location login gate here, so no login is waiting on this call; when the
    // token resolves to an account the address is still recorded on it. The response keeps the
    // native {authorized, ip} shape (missing_misc_contract.py) instead of the documented 204.

    internal static async Task<IResult> AuthorizeIpGap(JsonElement? body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var token = Text(body, "token", 4096);
        if (token is null) throw Field("token", "BASE_TYPE_REQUIRED", "This field is required.");
        await using var db = await database.OpenAsync(ct);
        if (await ResolveVerificationToken(db, token, ct) is long user)
        {
            var record = JsonSerializer.Serialize(new { ip = Ip(http), at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            await using var save = AccountSql.Command(db,
                "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.authorized_ip',JSON_QUERY(@record)) WHERE id=@id;",
                null, ("id", user), ("record", record));
            await save.ExecuteNonQueryAsync(ct);
        }
        return Results.Json(new { authorized = true, ip = Ip(http) });
    }

    // A verification token is either the mailed "<user id>.<64 hex>" action token or the signed
    // phone_verify ticket.
    private static async Task<long?> ResolveVerificationToken(SqlConnection db, string token, CancellationToken ct)
    {
        var pieces = token.Split('.');
        if (pieces.Length == 2 && pieces[1].Length == 64 && pieces[1].All(char.IsAsciiHexDigit)
            && long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0)
        {
            await using var find = AccountSql.Command(db, """
                SELECT id FROM dbo.users
                WHERE id=@id AND (JSON_VALUE(data,'$.verify_mail.hash')=@hash OR JSON_VALUE(data,'$.reset_mail.hash')=@hash);
                """, null, ("id", id), ("hash", TicketHash(token)));
            if (await find.ExecuteScalarAsync(ct) is long found) return found;
        }
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "phone_verify", token);
        if (claims is not null && claims.TryGetValue("uid", out var uid)
            && long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out long user) && user > 0)
            return user;
        return null;
    }

    // ---- POST /auth/one-time-login: documented unauthenticated ticket exchange ----------------
    // The existing authenticated route rotates the caller's session; that branch is unchanged
    // (missing_misc_contract.py pins it). Without a session the `ticket` is exchanged instead:
    // the password-reset link token is a one-time proof of email ownership, so consuming it
    // issues a session instead of a password change (the documented one_time_login method).

    internal static async Task<IResult> OneTimeLoginGap(JsonElement? body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, CancellationToken ct)
    {
        var token = Text(body, "ticket", 4096) ?? Text(body, "token", 4096);
        if (token is null) throw Field("ticket", "BASE_TYPE_REQUIRED", "This field is required.");
        await using var db = await database.OpenAsync(ct);
        if (await CurrentUser(http, sessions, ct) is long caller)
        {
            await using var rotate = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var issued = await sessions.IssueAsync(db, rotate, caller, Ip(http), ct);
            await rotate.CommitAsync(ct);
            return Results.Json(new { token = issued, user_id = AccountSql.Id(caller), mfa = false });
        }
        var pieces = token.Split('.');
        if (pieces.Length != 2 || pieces[1].Length != 64 || !pieces[1].All(char.IsAsciiHexDigit)
            || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            throw Field("ticket", "INVALID_TOKEN", "The link is invalid or expired.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long? user;
        await using (var consume = AccountSql.Command(db, """
            DECLARE @out TABLE (id bigint);
            UPDATE u SET data=JSON_MODIFY(data,'$.reset_mail',NULL)
            OUTPUT inserted.id INTO @out
            FROM dbo.users u
            WHERE u.id=@id AND JSON_VALUE(u.data,'$.reset_mail.hash') COLLATE Latin1_General_100_BIN2=@hash
              AND JSON_VALUE(u.data,'$.reset_mail.email')=u.email
              AND TRY_CONVERT(bigint,JSON_VALUE(u.data,'$.reset_mail.expires'))>@now
              AND u.disabled=0 AND u.deleted=0
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0
                AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT id FROM @out;
            """, tx, ("id", id), ("hash", TicketHash(token)), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http))))
            user = await consume.ExecuteScalarAsync(ct) as long?;
        if (user is not long account)
        {
            await tx.CommitAsync(ct);
            throw Field("ticket", "INVALID_TOKEN", "The link is invalid or expired.");
        }
        var sessionToken = await sessions.IssueAsync(db, tx, account, Ip(http), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token = sessionToken });
    }
}

public static class CaptchaChallenge
{
    public static void Map(WebApplication app) => app.Use(Handle);

    private static readonly HashSet<string> ChallengedRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/auth/login", "/api/auth/register", "/api/auth/forgot", "/api/auth/reset"
    };

    private static bool IsChallengedRoute(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method) && ChallengedRoutes.Contains(http.Request.Path.Value ?? "");

    private static async Task Handle(HttpContext http, RequestDelegate next)
    {
        if (!IsChallengedRoute(http))
        {
            await next(http);
            return;
        }
        await FoldSolutionHeaders(http);
        // Buffer the response so a challenge can be completed after the endpoint decided it.
        Stream original = http.Response.Body;
        await using var captured = new MemoryStream();
        http.Response.Body = captured;
        try { await next(http); }
        finally { http.Response.Body = original; }
        await CompleteChallenge(http, captured, original);
    }

    // ---- header solutions ---------------------------------------------------------------

    private static async Task FoldSolutionHeaders(HttpContext http)
    {
        string key = Header(http, "X-Captcha-Key");
        string session = Header(http, "X-Captcha-Session-Id");
        string token = Header(http, "X-Captcha-Rqtoken");
        if (key.Length == 0 && session.Length == 0 && token.Length == 0) return;
        if (!http.Request.HasJsonContentType()) return;
        string raw;
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
            raw = await reader.ReadToEndAsync(http.RequestAborted);
        // Whatever happens next, the handler must still see the original body.
        byte[] original = Encoding.UTF8.GetBytes(raw);
        http.Request.Body = new MemoryStream(original);
        http.Request.ContentLength = original.Length;
        if (raw.Length == 0) return;
        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return; }
        if (body is null) return;
        if (key.Length > 0) body["captcha_key"] = key;
        if (session.Length > 0) body["captcha_session_id"] = session;
        if (token.Length > 0) body["captcha_rqtoken"] = token;
        byte[] rewritten = JsonSerializer.SerializeToUtf8Bytes(body);
        http.Request.Body = new MemoryStream(rewritten);
        http.Request.ContentLength = rewritten.Length;
    }

    private static string Header(HttpContext http, string name) => http.Request.Headers[name].ToString().Trim();

    // ---- CAPTCHA response structure -----------------------------------------------------

    private static async Task CompleteChallenge(HttpContext http, MemoryStream captured, Stream output)
    {
        JsonObject? challenge = null;
        if (http.Response.StatusCode == StatusCodes.Status400BadRequest && captured.Length > 0)
        {
            try { challenge = JsonNode.Parse(captured.ToArray()) as JsonObject; }
            catch (JsonException) { challenge = null; }
        }
        if (challenge is null || !challenge.ContainsKey("captcha_key"))
        {
            captured.Position = 0;
            await captured.CopyToAsync(output);
            return;
        }
        Complete(challenge, http);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(challenge);
        if (!http.Response.HasStarted) http.Response.ContentLength = bytes.Length;
        http.Response.ContentType = "application/json; charset=utf-8";
        await output.WriteAsync(bytes, http.RequestAborted);
    }

    private static void Complete(JsonObject challenge, HttpContext http)
    {
        challenge.TryAdd("should_serve_invisible", false);
        if (Text(challenge, "captcha_service") != "hcaptcha") return;
        string session = SessionId(challenge, http);
        challenge.TryAdd("captcha_session_id", session);
        if (!http.RequestServices.GetRequiredService<IConfiguration>().GetValue("Spacebar:Captcha:Enterprise", false)) return;
        challenge.TryAdd("captcha_rqdata", Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("captcha-rqdata:" + session))));
        challenge.TryAdd("captcha_rqtoken", RqToken(session));
    }

    // Deterministic for the same challenge content, client address and route, so a stub
    // deployment answers reproducibly while each distinct challenge gets its own id.
    private static string SessionId(JsonObject challenge, HttpContext http)
    {
        string keys = challenge["captcha_key"] is JsonArray array
            ? string.Join(",", array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : ""))
            : "";
        string material = string.Join('|', Text(challenge, "captcha_service"), Text(challenge, "captcha_sitekey"), keys,
            http.Connection.RemoteIpAddress?.ToString() ?? "", http.Request.Path.Value ?? "");
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes("captcha-session:" + material));
        return new Guid(digest.AsSpan(0, 16)).ToString();
    }

    private static string RqToken(string session)
    {
        string payload = Base64Url(Encoding.UTF8.GetBytes("{\"session_id\":\"" + session + "\"}"));
        string signature = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes("captcha-rqtoken:" + session)).AsSpan(0, 16));
        return payload + "." + signature;
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Text(JsonObject body, string name) =>
        body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}

public static class AuthorizedVerifyTokenEcho
{
    private const string VerifyPath = "/api/auth/verify";

    public static void Map(WebApplication app) => app.Use(async (http, next) => await EchoAuthorizedVerifyToken(http, next));

    private static async Task EchoAuthorizedVerifyToken(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        var authorization = request.Headers.Authorization.ToString();
        if (!HttpMethods.IsPost(request.Method) || request.Path.Value?.TrimEnd('/') != VerifyPath || string.IsNullOrWhiteSpace(authorization))
        {
            await next(http);
            return;
        }
        // Optional authentication, like upstream's `authentication: "optional"`: an unusable
        // token simply means the caller is anonymous and gets the existing response unchanged.
        long? caller = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(authorization, http.RequestAborted);
        if (caller is null)
        {
            await next(http);
            return;
        }
        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try
        {
            await next(http);
            buffer.Position = 0;
            JsonNode? payload = null;
            try { payload = await JsonNode.ParseAsync(buffer, cancellationToken: http.RequestAborted); }
            catch (JsonException) { }
            buffer.Position = 0;
            if (http.Response.StatusCode == StatusCodes.Status200OK && payload is JsonObject body
                && body["user_id"] is JsonValue id && id.TryGetValue<string>(out var userId) && userId == AccountSql.Id(caller.Value)
                && !body.ContainsKey("token"))
            {
                body["token"] = authorization;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
                http.Response.ContentLength = bytes.Length;
                await original.WriteAsync(bytes, http.RequestAborted);
            }
            else
            {
                await buffer.CopyToAsync(original, http.RequestAborted);
            }
            await original.FlushAsync(http.RequestAborted);
        }
        finally
        {
            http.Response.Body = original;
        }
    }
}
