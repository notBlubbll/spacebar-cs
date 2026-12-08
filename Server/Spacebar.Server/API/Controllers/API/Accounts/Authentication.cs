// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
            throw Field("email","REGISTRATION_DISABLED","Registration is disabled on this instance.");
        if (!registrationGrant) await RequireCaptcha(policy, "register_requireCaptcha", true, body, http, ct);
        if (!registrationGrant && (policy.Get("register_enableIpData",false) || policy.Get("register_enableAbuseIpDb",false))) throw Unavailable("Registration IP screening");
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
        if (!registrationGrant && (policy.Get("register_requireInvite",false) || (email is null && policy.Get("register_guestsRequireInvite",true))))
        {
            if (string.IsNullOrWhiteSpace(Text(body,"invite"))) throw Field("email","INVITE_ONLY","An invitation is required to register.");
        }
        if (!string.IsNullOrEmpty(Text(body,"invite"))) throw Unavailable("Registration with a guild invitation");
        var fp = Text(body,"fingerprint",256) ?? Fingerprint(http);
        bool multiple = registrationGrant || policy.Get("register_allowMultipleAccounts",true);
        if (!multiple && string.IsNullOrWhiteSpace(fp)) throw Field("fingerprint","BASE_TYPE_REQUIRED","A fingerprint is required.");
        var hash = password is null ? null : BCrypt.Net.BCrypt.HashPassword(password,12);
        await using var checks = AccountSql.Command(db,"""
            SELECT CASE
              WHEN EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp OR fingerprint=@requestFp)) THEN 1
              WHEN EXISTS(SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE email=@email) THEN 2
              WHEN @multiple=0 AND EXISTS(SELECT 1 FROM dbo.users u CROSS APPLY OPENJSON(u.fingerprints) f WHERE f.[value]=@fp) THEN 2
              WHEN @limitEnabled=1 AND (SELECT COUNT_BIG(*) FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE created_at>DATEADD(millisecond,-@window,SYSUTCDATETIME())) >= @limit THEN 3
              ELSE 0 END;
            """,tx,("email",email),("multiple",multiple),("fp",fp),("requestFp",Fingerprint(http)),("ip",Ip(http)),("ipHash",IpIdentity.Hash(configuration,Ip(http))),("limitEnabled",!registrationGrant && policy.Get("limits_absoluteRate_register_enabled",true)),("window",policy.Get("limits_absoluteRate_register_window",3600000)),("limit",policy.Get("limits_absoluteRate_register_limit",25)));
        switch ((int)(await checks.ExecuteScalarAsync(ct))!)
        {
            case 1: return Error(403,0,"Registration is unavailable.");
            case 2: throw Field("email","EMAIL_ALREADY_REGISTERED","Email is already registered.");
            case 3: throw Field("email","TOO_MANY_REGISTRATIONS","Too many registrations. Try again later.");
        }
        string discriminator = await NewDiscriminator(db,tx,username,policy.Get("register_incrementingDiscriminators",false),ct);
        long id = snowflakes.Next();
        int settingsIndex = await CreateSettings(db,tx,ct);
        // Use SQL UTC for both the validity cutoff and the initial device's issue time.
        await using var create = AccountSql.Command(db,"""
            DECLARE @now datetime2 = SYSUTCDATETIME();
            INSERT INTO dbo.users (id,username,discriminator,email,data,fingerprints,settings_index,created_at,premium_since,rights,premium,premium_type,verified,
              desktop,mobile,bot,bio,system,nsfw_allowed,mfa_enabled,webauthn_enabled,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,
              registration_ip,registration_ip_group)
            VALUES (@id,@name,@tag,@email,(SELECT @hash AS hash,CONVERT(varchar(33),@now,126)+'Z' AS valid_tokens_since FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
              @fps,@settings,@now,CASE WHEN @premium=1 THEN @now END,@rights,@premium,@premiumType,@verified,0,0,0,N'',0,@adult,0,0,0,0,0,0,0,0,@regIp,@regGroup);
            """,tx,("id",id),("settings",settingsIndex),("name",username),("tag",discriminator),("email",email),("hash",hash),("fps",JsonSerializer.Serialize(fp is null ? Array.Empty<string>() : new[] { fp })),
            ("rights",long.Parse(policy.Get("register_defaultRights","875069521787904"),CultureInfo.InvariantCulture)),("premium",policy.Get("defaults_user_premium",true)),("premiumType",policy.Get("defaults_user_premiumType",2)),("verified",policy.Get("defaults_user_verified",true)),("adult",birth <= today.AddYears(-18)),
            ("regIp",IpIdentity.Hash(configuration,Ip(http))),("regGroup",IpIdentity.HashGroup(configuration,Ip(http))));
        await create.ExecuteNonQueryAsync(ct);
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

    private static async Task<string> NewDiscriminator(SqlConnection db, SqlTransaction tx, string username, bool increment, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,"SELECT discriminator FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE username=@name;",tx,("name",username));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var used = new HashSet<int>();
        while (await reader.ReadAsync(ct)) if (int.TryParse(reader.GetString(0),out int tag)) used.Add(tag);
        int start = increment ? used.DefaultIfEmpty(0).Max() + 1 : RandomNumberGenerator.GetInt32(1,10000);
        for (var i=0; i<9999; i++)
        {
            var tag = increment ? start + i : (start - 1 + i) % 9999 + 1;
            if (tag > 9999) break;
            if (!used.Contains(tag)) return tag.ToString("D4",CultureInfo.InvariantCulture);
        }
        throw Field("username","USERNAME_TOO_MANY_USERS","Too many users have this username.");
    }

    private static async Task<IResult> Login(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        string login = Text(body,"login",254,true)!.Trim();
        string password = Text(body,"password",72,true)!;
        bool undelete = Flag(body,"undelete");
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db,configuration,ct);
        await RequireCaptcha(policy, "login_requireCaptcha", false, body, http, ct);
        await using var lookup = AccountSql.Command(db,"SELECT id,JSON_VALUE(data,'$.hash') FROM dbo.users WHERE email=@login OR phone=@login;",null,("login",login));
        long id = 0;
        string? hash = null;
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { id = reader.GetInt64(0); hash = reader.IsDBNull(1) ? null : reader.GetString(1); }
        if (!Matches(password,hash)) return InvalidLogin();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        bool disabled, deleted, mfa, webauthn;
        int? standing = null;
        DateTime? ageUntil = null, suspendedUntil = null;
        string? join = null;
        await using (var check = AccountSql.Command(db,"""
            SELECT u.verified,u.disabled,u.deleted,u.mfa_enabled,u.webauthn_enabled,u.account_standing,u.age_restricted_until,s.suspended_until,s.join_status
            FROM dbo.users u WITH (UPDLOCK,HOLDLOCK)
            LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id
            WHERE u.id=@id AND JSON_VALUE(u.data,'$.hash') COLLATE Latin1_General_100_BIN2=@hash
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """,tx,("id",id),("hash",hash),("ip",Ip(http)),("ipHash",IpIdentity.Hash(configuration,Ip(http))),("fp",Fingerprint(http))))
        await using (var reader = await check.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return InvalidLogin();
            if (policy.Get("login_requireVerification",false) && !reader.GetBoolean(0)) throw Field("login","ACCOUNT_LOGIN_VERIFICATION_EMAIL","Email verification is required.");
            disabled=reader.GetBoolean(1); deleted=reader.GetBoolean(2); mfa=reader.GetBoolean(3); webauthn=reader.GetBoolean(4);
            if (!reader.IsDBNull(5)) standing = reader.GetInt32(5);
            if (!reader.IsDBNull(6)) ageUntil = AccountSql.Utc(reader.GetValue(6)).UtcDateTime;
            if (!reader.IsDBNull(7)) suspendedUntil = AccountSql.Utc(reader.GetValue(7)).UtcDateTime;
            if (!reader.IsDBNull(8)) join = reader.GetString(8);
        }
        // login.ts refuses pending/rejected/age/suspension with field codes before the 20011/20013 disabled path.
        var hint = AppealHint(http);
        if (SignInRefusal(join, ageUntil, suspendedUntil, hint) is { } refusal) return refusal;
        if (deleted && !undelete) return Error(400,20011,"This account is scheduled for deletion.");
        if (standing == AgeVerification.StandingSuspended) return Error(400,20013,"This account is disabled." + hint);
        if (deleted || disabled)
        {
            if (!undelete || mfa || webauthn) return deleted ? Error(400,20011,"This account is scheduled for deletion.") : Error(400,20013,"This account is disabled.");
            // Single-statement restore on the caller's connection and transaction.
            await using (var ef = EfAccountReads.Bound(db, tx))
                await EfAccountReads.RestoreUser(ef, id, ct);
        }
        if (webauthn)
        {
            var challenge = await StartWebAuthn(db, tx, id, http, ct);
            await tx.CommitAsync(ct);
            return challenge;
        }
        if (mfa)
        {
            string ticket = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(40));
            // Single-statement ticket stamp on the caller's connection and transaction.
            await using (var ef = EfAccountReads.Bound(db, tx))
                await EfAccountReads.SetTotpTicket(ef, id, TicketHash(ticket), ct);
            await tx.CommitAsync(ct);
            return Results.Json(new { ticket, mfa = true, sms = false, token = (string?)null });
        }
        string token = await sessions.IssueAsync(db,tx,id,Ip(http),ct);
        var settings = await ReadSettings(db,id,tx,ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { user_id = AccountSql.Id(id), token, settings, user_settings = new { locale = settings["locale"], theme = settings["theme"] } });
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
            UPDATE u SET totp_last_ticket=NULL OUTPUT inserted.id,inserted.totp_secret FROM dbo.users u
            WHERE totp_last_ticket=@ticket AND mfa_enabled=1 AND webauthn_enabled=0 AND disabled=0 AND deleted=0 AND (@verification=0 OR verified=1)
              AND {AgeVerification.SignInOpen}
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """,tx,("ticket",TicketHash(ticket)),("verification",policy.Get("login_requireVerification",false)),("ip",Ip(http)),("ipHash",IpIdentity.Hash(configuration,Ip(http))),("fp",Fingerprint(http)));
        long id; string? secret;
        await using (var reader = await consume.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return invalid;
            id = reader.GetInt64(0); secret = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        if (!await UseFactor(db,tx,id,secret,code,now,ct))
        {
            await tx.CommitAsync(ct); // A failed attempt spends this challenge too.
            return invalid;
        }
        var token = await sessions.IssueAsync(db,tx,id,Ip(http),ct);
        var settings = await ReadSettings(db,id,tx,ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token, settings });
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
