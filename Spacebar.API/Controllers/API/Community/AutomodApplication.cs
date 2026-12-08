// SPDX-License-Identifier: AGPL-3.0-or-later
// Automod APPLICATION trigger (trigger_type 8) evaluation.
//
// trigger_type 8 does not match a message against keywords, presets or mention limits: it hands
// the message to the guild's installed application and lets the application answer. Everything in
// the automod path that leaves the instance lives in this one file so the guarantees stay visible:
//
//   * the application must be installed in the guild -- its bot must be a member of it;
//   * requests only leave when the external-requests gate is enabled;
//   * the interactions endpoint is resolved from configuration first (local stub / single-purpose
//     deployment override) and from dbo.applications.interactions_endpoint_url second;
//   * the payload is signed with an Ed25519 key read from a configured PEM path when one exists --
//     no key material, secret or connection string is ever written into this source;
//   * the response is read under a hard byte cap and the call carries a 1.5 second budget;
//   * every failure mode (timeout, transport error, non-2xx status, unreadable or oversized body,
//     closed gate, application not installed) is NON-BLOCKING: the message is allowed through.
//
// Blocking needs an explicit { "action": "block" } answer; any other answer or no answer allows.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

internal static class AutomodApplication
{
    /// <summary>Trigger type: an installed application decides, not a local keyword list.</summary>
    internal const int TriggerApplication = 8;

    /// <summary>Interaction payload type carrying a moderation decision in this revision.</summary>
    internal const int ModerationInteractionType = 8;

    // The whole decision must fit comfortably inside one message write: 1500ms for the round trip.
    private static readonly TimeSpan DecisionTimeout = TimeSpan.FromMilliseconds(1500);

    // Bound the answer before parsing it: upstream caps the moderation answer at 4 KB
    // (automodApplication.ts maxBytes: 4096), so an application cannot stream a large body at us.
    private const int MaxResponseBytes = 4096;
    private const int MaxCustomMessage = 150;

    private static readonly HttpClient Decisions = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = DecisionTimeout,
        MaxResponseContentBufferSize = MaxResponseBytes
    };

    /// <summary>
    /// Outcome of one moderation call. <see cref="Called"/> is false whenever the instance chose
    /// (or was unable) to talk to the application; a rule that was never called never fires.
    /// </summary>
    internal sealed record Decision(bool Called, bool Block, string? CustomMessage, string? Reason);

    /// <summary>
    /// Reads the application id out of a trigger-8 rule's trigger metadata. Null means the row is
    /// not a usable application rule, and such a rule never blocks anything.
    /// </summary>
    internal static long? RuleApplicationId(string? triggerMetadata)
    {
        if (string.IsNullOrWhiteSpace(triggerMetadata)) return null;
        try
        {
            using var document = JsonDocument.Parse(triggerMetadata);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("application_id", out var id)) return null;
            // A snowflake arrives either as a JSON string or a JSON number; both are accepted.
            string? text = id.ValueKind switch
            {
                JsonValueKind.String => id.GetString(),
                JsonValueKind.Number => id.GetRawText(),
                _ => null
            };
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Asks the installed application whether this message should be blocked. Never throws for
    /// anything the application can do wrong; only a real request-scope cancellation propagates.
    /// </summary>
    internal static async Task<Decision> ModerateAsync(
        IServiceProvider services, SqlConnection db, long applicationId,
        long guildId, long channelId, long userId, long ruleId, string content, int attachmentCount,
        CancellationToken ct)
    {
        if (applicationId <= 0) return new Decision(false, false, null, "application_id is not a valid snowflake");

        var installed = await InstalledAsync(db, applicationId, guildId, ct);
        if (installed == null) return new Decision(false, false, null, "application is not installed in this guild");

        // e9d908f automodApplication.ts applicationBlocksMessage: an application never moderates
        // its own message, and the decision is gated by the application's OWN effective channel
        // permissions (getPermission): VIEW_CHANNEL, READ_MESSAGE_HISTORY and MANAGE_MESSAGES.
        if (userId == applicationId || userId == installed.Value.BotUserId)
            return new Decision(false, false, null, "application authored the message");
        var store = new GuildStore(db, null, ct);
        ulong bits = await ChannelAccess.BitsAsync(store, installed.Value.BotUserId, channelId);
        const ulong required = GuildPerm.View | GuildPerm.History | GuildPerm.ManageMessages;
        if ((bits & required) != required) return new Decision(false, false, null, "application lacks the required channel permissions");

        var configuration = services.GetRequiredService<IConfiguration>();
        if (!configuration.GetValue("Spacebar:Automod:Application:ExternalRequests", false))
            return new Decision(false, false, null, "external application requests are disabled");
        // The configuration seam comes first: it is how a local stub or a dedicated regulatory
        // endpoint is reached without touching dbo.applications.
        var endpoint = configuration["Spacebar:Automod:Application:InteractionsUrl"] ?? installed.Value.Endpoint;
        if (!Uri.TryCreate(endpoint ?? "", UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            return new Decision(false, false, null, "application has no usable interactions endpoint");

        var key = SigningKey.Load(configuration["Spacebar:Automod:Application:SigningKeyPath"]);
        if (key == null && configuration["Spacebar:Automod:Application:SigningKeyPath"] is { Length: > 0 } configured)
            // A configured but unusable key is a hard no: the request is dropped rather than
            // silently downgraded to an unsigned one.
            return new Decision(false, false, null, $"moderation signing key could not be loaded from {configured}");

        return await SendAsync(url, key, applicationId, guildId, channelId, userId, ruleId, content, attachmentCount, ct);
    }

    /// <summary>
    /// Resolves the application and proves its bot is installed in the guild, i.e. the same
    /// installed-bot probe the activity launcher uses (applications.bot_user_id -> members.id).
    /// </summary>
    private static async Task<(long BotUserId, string? Endpoint)?> InstalledAsync(
        System.Data.Common.DbConnection db, long applicationId, long guildId, CancellationToken ct)
    {
        // Same-connection EF read: enforcement runs inside the message-write request's ambient
        // connection, so a second connection would promote the request transaction to MSDTC.
        await using var ctx = EfChatReads.Bound(db);
        var application = await ctx.Applications
            .Where(a => a.Id == applicationId)
            .Select(a => new { a.BotUserId, a.InteractionsEndpointUrl })
            .FirstOrDefaultAsync(ct);
        if (application?.BotUserId is not long botUserId) return null;
        if (!await ctx.Members.AnyAsync(m => m.GuildId == guildId && m.Id == botUserId, ct)) return null;
        return (botUserId, application.InteractionsEndpointUrl);
    }

    private static async Task<Decision> SendAsync(
        Uri url, SigningKey? key, long applicationId, long guildId, long channelId,
        long userId, long ruleId, string content, int attachmentCount, CancellationToken ct)
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var token = RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 32);
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = ModerationInteractionType,
            version = 1,
            application_id = applicationId.ToString(CultureInfo.InvariantCulture),
            guild_id = guildId.ToString(CultureInfo.InvariantCulture),
            channel_id = channelId.ToString(CultureInfo.InvariantCulture),
            // A correlation token for the application's own logs; it grants nothing on this instance.
            token,
            data = new
            {
                user_id = userId.ToString(CultureInfo.InvariantCulture),
                rule_id = ruleId.ToString(CultureInfo.InvariantCulture),
                content,
                attachment_count = attachmentCount
            }
        });

        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Version = HttpVersion.Version11, Content = new ByteArrayContent(body) };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        message.Headers.Add("X-Signature-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        if (key != null) message.Headers.Add("X-Signature-Ed25519", key.Sign(timestamp, body));

        try
        {
            using var response = await Decisions.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return new Decision(true, false, null, $"application responded {response.StatusCode}");
            if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
                return new Decision(true, false, null, "moderation response exceeds the size cap");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = await ReadBoundedAsync(stream, MaxResponseBytes, ct);
            return Parse(buffer);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or TaskCanceledException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            if (ct.IsCancellationRequested) throw;
            return new Decision(e is not (TaskCanceledException or OperationCanceledException), false, null, e.GetType().Name);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > max) throw new IOException("Moderation response exceeds the size cap");
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// Blocks only on an explicit { "action": "block" } object. Everything else -- another action,
    /// no action, a JSON scalar, an empty body -- allows the message.
    /// </summary>
    private static Decision Parse(byte[] buffer)
    {
        var text = Encoding.UTF8.GetString(buffer).Trim();
        if (text.Length == 0) return new Decision(true, false, null, "empty response body");
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new Decision(true, false, null, "response is not an object");
        if (!root.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
            return new Decision(true, false, null, "response carries no action");
        if (!string.Equals(action.GetString(), "block", StringComparison.Ordinal))
            return new Decision(true, false, null, $"action {action.GetString()} is not a block");
        var custom = root.TryGetProperty("custom_message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString()
            : null;
        // An over-long custom message is truncated, never a reason to allow the block.
        if (custom is { Length: 0 }) custom = null;
        else if (custom is { Length: > MaxCustomMessage }) custom = custom[..MaxCustomMessage];
        return new Decision(true, true, custom, null);
    }

    /// <summary>
    /// The Ed25519 half of an interaction signature pair. The private key is read from a PEM path
    /// supplied by configuration; this source contains no key material and no default location.
    /// </summary>
    private sealed record SigningKey(ECDsa Key)
    {
        private static readonly Dictionary<string, SigningKey?> Cache = new(StringComparer.Ordinal);
        private static readonly Lock Gate = new();

        internal static SigningKey? Load(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            lock (Gate)
            {
                if (!Cache.TryGetValue(path, out var cached))
                    Cache[path] = cached = Read(path);
                return cached;
            }
        }

        private static SigningKey? Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var key = ECDsa.Create();
                key.ImportFromPem(File.ReadAllText(path));
                // Ed25519 (OID 1.3.132.0.11) only; the JWT session key is P-521 and must never
                // be reused to sign an outbound interaction.
                if (key.ExportParameters(false).Curve.Oid?.Value != "1.3.132.0.11") return null;
                return new(key);
            }
            catch (CryptographicException) { return null; }
            catch (IOException) { return null; }
        }

        internal string Sign(long timestamp, byte[] body)
        {
            // Discord's shape: the signature covers the timestamp concatenated with the raw body.
            var signed = Encoding.UTF8.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture)).Concat(body).ToArray();
            byte[] signature;
            lock (Gate) signature = Key.SignData(signed, HashAlgorithmName.SHA512, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return Convert.ToHexStringLower(signature);
        }
    }
}