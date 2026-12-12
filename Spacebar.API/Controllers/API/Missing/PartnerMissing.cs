// SPDX-License-Identifier: AGPL-3.0-or-later
// Canary-client routes: partner SDK storefront, conference mode, game-organization invites,
// networking tokens and layouts (spacebarchat/missing-routes batch "partner").
//
// Local behavior:
//  - conference-mode rooms/channels/events and game organizations/invites are process-local rows
//    (the schema has no tables for them);
//  - partner storefront responses are empty projections scoped to a real application/guild row;
//  - networking tokens are opaque, short-lived values kept in process memory;
//  - layouts are stored per (id, id2) pair.
//
// unverified: the storefront, conference, networking and game-organization payloads are
// client-internal canary preview shapes. Discord's partner/storefront back end is not reachable
// from this host, so provider decisions (pricing, eligibility, entitlements, announcements) are
// represented by empty values instead of fetched data.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // ---- registration --------------------------------------------------------------------

    static partial void RegisterPartnerMissing()
    {
        // conference-mode
        Handle("/api/conference-mode/{id}/channels", PartnerStore.ConferenceChannelsRoute);
        Handle("/api/conference-mode/channels/{id}", PartnerStore.ConferenceChannelRoute);
        Handle("/api/conference-mode/channels/{id}/users", PartnerStore.ConferenceChannelUsersRoute);
        Handle("/api/conference-mode/conference", PartnerStore.ConferenceRoute);
        Handle("/api/conference-mode/events", PartnerStore.ConferenceEventsRoute);
        Handle("/api/conference-mode/guilds", PartnerStore.ConferenceGuildsRoute);
        // game organizations and invites
        Handle("/api/game-organization-invites/{id}", PartnerStore.GameInviteRoute);
        Handle("/api/game-organization-invites/{id}/characters", PartnerStore.GameInviteCharactersRoute);
        Handle("/api/game-organization-invites/{id}/join", PartnerStore.GameInviteJoinRoute);
        // networking and layouts
        Handle("/api/networking/token", PartnerStore.NetworkingTokenRoute);
        Handle("/api/layouts/{id}/{id2}", PartnerStore.LayoutRoute);
        // partner SDK storefront (unverified provider surface)
        Handle("/api/partner-sdk/applications/{id}/application-storefront", PartnerStore.ApplicationStorefront);
        Handle("/api/partner-sdk/applications/{id}/storefront/{id2}/preview", PartnerStore.ApplicationStorefrontPreview);        Handle("/api/partner-sdk/applications/{id}/storefronts/preview", PartnerStore.ApplicationStorefrontsPreview);
        Handle("/api/partner-sdk/guilds/{id}/application-storefront", PartnerStore.GuildStorefront);
        Handle("/api/partner-sdk/guilds/{id}/application-storefront/announcement", PartnerStore.GuildStorefrontAnnouncement);        Handle("/api/partner-sdk/storefront-launch-announcement", PartnerStore.StorefrontLaunchAnnouncement);
        // partners
        Handle("/api/partners/apply", PartnerStore.PartnersApply);
        Handle("/api/partners/connections", PartnerStore.PartnersConnections);
    }

    // All state and handlers live in a nested type so concurrently developed partial files
    // cannot collide on private member names.
    internal static class PartnerStore
    {
    // ---- process-local state -------------------------------------------------------------

    internal static readonly object PartnerGate = new();
    internal static readonly Dictionary<long, ConferenceRow> Conferences = new();
    internal static readonly Dictionary<long, ConferenceChannelRow> ConferenceChannels = new();
    internal static readonly Dictionary<long, List<long>> ConferenceChannelUsers = new();
    internal static readonly List<ConferenceEventRow> ConferenceEvents = new();
    internal static readonly Dictionary<long, ConferenceGuildRow> ConferenceGuilds = new();
    internal static readonly Dictionary<long, GameOrganizationRow> GameOrganizations = new();
    internal static readonly Dictionary<long, GameInviteRow> GameInvites = new();
    internal static readonly Dictionary<(long, long), LayoutRow> Layouts = new();
    internal static readonly Dictionary<string, NetworkingTokenRow> NetworkingTokens = new(StringComparer.Ordinal);
    internal static readonly Dictionary<long, PartnerApplicationRow> PartnerApplications = new();
    internal static readonly Dictionary<long, string> GuildAnnouncements = new();
    internal static readonly HashSet<long> LaunchAnnouncementsDismissed = new();
    internal static readonly Dictionary<long, List<PartnerConnectionRow>> PartnerConnections = new();

    internal sealed class ConferenceRow
    {
        public long Id;
        public string Name = "";
        public long? GuildId;
        public long? ChannelId;
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    internal sealed class ConferenceChannelRow
    {
        public long Id;
        public long ConferenceId;
        public string Name = "";
        public int Type;
        public int Position;
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    internal sealed class ConferenceEventRow
    {
        public long Id;
        public long ConferenceId;
        public string Type = "unknown";
        public JsonElement? Data;
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    internal sealed class ConferenceGuildRow
    {
        public long GuildId;
        public long? ConferenceId;
        public string Name = "";
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    internal sealed class GameOrganizationRow
    {
        public long Id;
        public string Name = "";
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    internal sealed class GameInviteRow
    {
        public long Id;
        public long OrganizationId;
        public string Code = "";
        public string Status = "pending";
        public long? InviterId;
        public long? TargetUserId;
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
        public DateTimeOffset? ExpiresAt;
        public readonly List<Dictionary<string, object?>> Characters = new();
    }

    internal sealed class LayoutRow
    {
        public JsonElement? Layout;
        public int Revision;
        public DateTimeOffset UpdatedAt;
    }

    internal sealed class NetworkingTokenRow
    {
        public string Token = "";
        public DateTimeOffset ExpiresAt;
    }

    internal sealed class PartnerApplicationRow
    {
        public long Id;
        public long UserId;
        public string Status = "pending";
        public string? ApplicationType;
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedAt = DateTimeOffset.UtcNow;
    }

    internal sealed class PartnerConnectionRow
    {
        public long Id;
        public long PartnerId;
        public string Type = "partner";
        public string Status = "pending";
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    // ---- shared helpers ------------------------------------------------------------------

    internal static long NextId(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();

    internal static long RouteId(HttpContext http, string key)
    {
        if (!http.Request.RouteValues.TryGetValue(key, out var value)) return 0;
        return long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.None,
            CultureInfo.InvariantCulture, out var id) ? id : 0;
    }

    internal static async Task<JsonElement?> ReadBody(HttpContext http)
    {
        if (http.Request.ContentLength is 0) return null;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    internal static bool TryProperty(JsonElement? body, string name, out JsonElement value)
    {
        value = default;
        if (body is not JsonElement element || element.ValueKind != JsonValueKind.Object) return false;
        return element.TryGetProperty(name, out value);
    }

    internal static string? Text(JsonElement? body, string name) =>
        TryProperty(body, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static int Int(JsonElement? body, string name, int fallback = 0) =>
        TryProperty(body, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : fallback;

    internal static long? Snowflake(JsonElement? body, string name)
    {
        if (!TryProperty(body, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text)) return text;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
    }

    internal static long? QueryId(HttpContext http, string name) =>
        long.TryParse(http.Request.Query[name], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    internal static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    internal static string? IdString(long? value) => value is long id ? AccountSql.Id(id) : null;

    internal static IResult Error(HttpContext http, int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    // ---- conference-mode -----------------------------------------------------------------

    internal static Dictionary<string, object?> ConferenceChannelJson(long id, ConferenceChannelRow? row)
    {
        long[] users;
        lock (PartnerGate) users = ConferenceChannelUsers.TryGetValue(id, out var list) ? list.ToArray() : [];
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(id),
            ["conference_id"] = row is null ? null : AccountSql.Id(row.ConferenceId),
            ["name"] = row?.Name ?? "",
            ["type"] = row?.Type ?? 0,
            ["position"] = row?.Position ?? 0,
            ["users"] = users.Select(AccountSql.Id).ToArray(),
            ["created_at"] = Timestamp(row?.CreatedAt ?? DateTimeOffset.UtcNow)
        };
    }

    internal static Dictionary<string, object?> ConferenceJson(ConferenceRow row)
    {
        long[] channelIds, userIds;
        lock (PartnerGate)
        {
            channelIds = ConferenceChannels.Values.Where(c => c.ConferenceId == row.Id).Select(c => c.Id).ToArray();
            userIds = ConferenceChannelUsers.Where(pair => channelIds.Contains(pair.Key))
                .SelectMany(pair => pair.Value).Distinct().ToArray();
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(row.Id),
            ["name"] = row.Name,
            ["guild_id"] = IdString(row.GuildId),
            ["channel_id"] = IdString(row.ChannelId),
            ["channels"] = channelIds.Select(AccountSql.Id).ToArray(),
            ["users"] = userIds.Select(AccountSql.Id).ToArray(),
            ["created_at"] = Timestamp(row.CreatedAt)
        };
    }

    internal static Dictionary<string, object?> ConferenceEventJson(ConferenceEventRow row) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(row.Id),
            ["conference_id"] = AccountSql.Id(row.ConferenceId),
            ["type"] = row.Type,
            ["data"] = row.Data is JsonElement data ? data : null,
            ["accepted"] = true,
            ["created_at"] = Timestamp(row.CreatedAt)
        };

    internal static Dictionary<string, object?> ConferenceGuildJson(ConferenceGuildRow row) =>
        new(StringComparer.Ordinal)
        {
            ["guild_id"] = AccountSql.Id(row.GuildId),
            ["id"] = AccountSql.Id(row.GuildId),
            ["conference_id"] = IdString(row.ConferenceId),
            ["name"] = row.Name,
            ["created_at"] = Timestamp(row.CreatedAt)
        };

    internal static async Task<IResult> ConferenceChannelsRoute(HttpContext http)
    {
        long conferenceId = RouteId(http, "id");
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
                return Results.Json(ConferenceChannels.Values.Where(row => row.ConferenceId == conferenceId)
                    .OrderBy(row => row.Position).ThenBy(row => row.Id)
                    .Select(row => ConferenceChannelJson(row.Id, row)).ToArray());
        }
        if (http.Request.Method == "POST")
        {
            var body = await ReadBody(http);
            long id = NextId(http);
            var row = new ConferenceChannelRow
            {
                Id = id,
                ConferenceId = conferenceId,
                Name = Text(body, "name") ?? "",
                Type = Int(body, "type"),
                Position = Int(body, "position")
            };
            lock (PartnerGate)
            {
                ConferenceChannels[id] = row;
                ConferenceChannelUsers[id] = [];
            }
            return Results.Json(ConferenceChannelJson(id, row));
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate)
            {
                foreach (var row in ConferenceChannels.Values.Where(row => row.ConferenceId == conferenceId).ToArray())
                {
                    ConferenceChannels.Remove(row.Id);
                    ConferenceChannelUsers.Remove(row.Id);
                }
            }
            return Results.NoContent();
        }
        lock (PartnerGate)
            return Results.Json(ConferenceChannels.Values.Where(row => row.ConferenceId == conferenceId)
                .OrderBy(row => row.Position).ThenBy(row => row.Id)
                .Select(row => ConferenceChannelJson(row.Id, row)).ToArray());
    }

    internal static async Task<IResult> ConferenceChannelRoute(HttpContext http)
    {
        long id = RouteId(http, "id");
        if (http.Request.Method == "GET")
        {
            ConferenceChannelRow? row;
            lock (PartnerGate) ConferenceChannels.TryGetValue(id, out row);
            return Results.Json(ConferenceChannelJson(id, row));
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            ConferenceChannelRow? row;
            lock (PartnerGate)
            {
                if (!ConferenceChannels.TryGetValue(id, out row))
                {
                    row = new ConferenceChannelRow { Id = id };
                    ConferenceChannels[id] = row;
                    ConferenceChannelUsers[id] = [];
                }
                if (Text(body, "name") is { } name) row.Name = name;
                if (TryProperty(body, "type", out _)) row.Type = Int(body, "type", row.Type);
                if (TryProperty(body, "position", out _)) row.Position = Int(body, "position", row.Position);
            }
            return Results.Json(ConferenceChannelJson(id, row));
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate)
            {
                ConferenceChannels.Remove(id);
                ConferenceChannelUsers.Remove(id);
            }
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static Dictionary<string, object?> ConferenceChannelUserJson(long channelId, long userId) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(userId),
            ["user_id"] = AccountSql.Id(userId),
            ["channel_id"] = AccountSql.Id(channelId)
        };

    internal static async Task<IResult> ConferenceChannelUsersRoute(HttpContext http)
    {
        long channelId = RouteId(http, "id");
        if (http.Request.Method == "GET")
        {
            long[] users;
            lock (PartnerGate)
                users = ConferenceChannelUsers.TryGetValue(channelId, out var list) ? list.ToArray() : [];
            return Results.Json(users.Select(user => ConferenceChannelUserJson(channelId, user)).ToArray());
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            long userId = Snowflake(body, "user_id") ?? await MissingClientRoutes.User(http) ?? 0;
            lock (PartnerGate)
            {
                if (!ConferenceChannelUsers.TryGetValue(channelId, out var list))
                    ConferenceChannelUsers[channelId] = list = [];
                if (!list.Contains(userId)) list.Add(userId);
            }
            return Results.Json(ConferenceChannelUserJson(channelId, userId));
        }
        if (http.Request.Method == "DELETE")
        {
            var body = await ReadBody(http);
            long userId = Snowflake(body, "user_id") ?? await MissingClientRoutes.User(http) ?? 0;
            lock (PartnerGate)
                if (ConferenceChannelUsers.TryGetValue(channelId, out var list)) list.Remove(userId);
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> ConferenceRoute(HttpContext http)
    {
        if (http.Request.Method == "GET")
        {
            long? id = QueryId(http, "id");
            lock (PartnerGate)
            {
                if (id is long single && Conferences.TryGetValue(single, out var row)) return Results.Json(ConferenceJson(row));
                return Results.Json(Conferences.Values.OrderBy(row => row.Id).Select(ConferenceJson).ToArray());
            }
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            long id = Snowflake(body, "id") ?? NextId(http);
            ConferenceRow row;
            lock (PartnerGate)
            {
                if (!Conferences.TryGetValue(id, out var existing))
                {
                    existing = new ConferenceRow { Id = id };
                    Conferences[id] = existing;
                }
                existing.Name = Text(body, "name") ?? existing.Name;
                existing.GuildId = Snowflake(body, "guild_id") ?? existing.GuildId;
                existing.ChannelId = Snowflake(body, "channel_id") ?? existing.ChannelId;
                row = existing;
            }
            return Results.Json(ConferenceJson(row));
        }
        if (http.Request.Method == "DELETE")
        {
            var body = await ReadBody(http);
            long? id = Snowflake(body, "id") ?? QueryId(http, "id");
            lock (PartnerGate)
            {
                if (id is long one) Conferences.Remove(one);
                else Conferences.Clear();
            }
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> ConferenceEventsRoute(HttpContext http)
    {
        if (http.Request.Method == "GET")
        {
            long? conference = QueryId(http, "conference_id");
            lock (PartnerGate)
                return Results.Json(ConferenceEvents
                    .Where(row => conference is null || row.ConferenceId == conference)
                    .OrderBy(row => row.Id).Select(ConferenceEventJson).ToArray());
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            var row = new ConferenceEventRow
            {
                Id = NextId(http),
                ConferenceId = Snowflake(body, "conference_id") ?? RouteId(http, "id"),
                Type = Text(body, "type") ?? Text(body, "event") ?? "unknown",
                Data = TryProperty(body, "data", out var data) ? data.Clone() : null
            };
            lock (PartnerGate)
            {
                ConferenceEvents.Add(row);
                if (ConferenceEvents.Count > 1000) ConferenceEvents.RemoveAt(0);
            }
            return Results.Json(ConferenceEventJson(row));
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate) ConferenceEvents.Clear();
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> ConferenceGuildsRoute(HttpContext http)
    {
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
                return Results.Json(ConferenceGuilds.Values.OrderBy(row => row.GuildId).Select(ConferenceGuildJson).ToArray());
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            long guildId = Snowflake(body, "guild_id") ?? Snowflake(body, "id") ?? 0;
            ConferenceGuildRow row;
            lock (PartnerGate)
            {
                if (!ConferenceGuilds.TryGetValue(guildId, out var existing))
                {
                    existing = new ConferenceGuildRow { GuildId = guildId };
                    ConferenceGuilds[guildId] = existing;
                }
                existing.ConferenceId = Snowflake(body, "conference_id") ?? existing.ConferenceId;
                existing.Name = Text(body, "name") ?? existing.Name;
                row = existing;
            }
            return Results.Json(ConferenceGuildJson(row));
        }
        if (http.Request.Method == "DELETE")
        {
            var body = await ReadBody(http);
            long? guildId = Snowflake(body, "guild_id") ?? QueryId(http, "guild_id");
            lock (PartnerGate)
            {
                if (guildId is long one) ConferenceGuilds.Remove(one);
                else ConferenceGuilds.Clear();
            }
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    // ---- game organizations and invites --------------------------------------------------

    internal static GameInviteRow NewInvite(long id, long organizationId) =>
        new()
        {
            Id = id,
            OrganizationId = organizationId,
            Code = "INV" + id.ToString(CultureInfo.InvariantCulture),
            Status = "pending"
        };

    internal static Dictionary<string, object?> GameInviteJson(GameInviteRow row) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(row.Id),
            ["organization_id"] = AccountSql.Id(row.OrganizationId),
            ["code"] = row.Code,
            ["status"] = row.Status,
            ["inviter_id"] = IdString(row.InviterId),
            ["target_user_id"] = IdString(row.TargetUserId),
            ["created_at"] = Timestamp(row.CreatedAt),
            ["expires_at"] = row.ExpiresAt is { } expires ? Timestamp(expires) : null,
            ["characters"] = row.Characters.ToArray()
        };

    internal static async Task<IResult> GameInviteRoute(HttpContext http)
    {
        long id = RouteId(http, "id");
        if (http.Request.Method == "GET")
        {
            GameInviteRow row;
            lock (PartnerGate)
            {
                if (!GameInvites.TryGetValue(id, out var existing))
                {
                    existing = NewInvite(id, 0);
                    GameInvites[id] = existing;
                }
                row = existing;
            }
            return Results.Json(GameInviteJson(row));
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            long organizationId = Snowflake(body, "organization_id") ?? 0;
            GameInviteRow row;
            lock (PartnerGate)
            {
                if (!GameInvites.TryGetValue(id, out var existing))
                {
                    existing = NewInvite(id, organizationId);
                    GameInvites[id] = existing;
                }
                if (organizationId != 0) existing.OrganizationId = organizationId;
                if (Text(body, "code") is { } code) existing.Code = code;
                if (Text(body, "status") is { } status) existing.Status = status;
                existing.InviterId = Snowflake(body, "inviter_id") ?? existing.InviterId;
                existing.TargetUserId = Snowflake(body, "target_user_id") ?? existing.TargetUserId;
                if (existing.OrganizationId != 0 && !GameOrganizations.ContainsKey(existing.OrganizationId))
                    GameOrganizations[existing.OrganizationId] = new GameOrganizationRow
                    {
                        Id = existing.OrganizationId,
                        Name = Text(body, "organization_name") ?? ""
                    };
                row = existing;
            }
            return Results.Json(GameInviteJson(row));
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate) GameInvites.Remove(id);
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> GameInviteCharactersRoute(HttpContext http)
    {
        long inviteId = RouteId(http, "id");
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
                return Results.Json(GameInvites.TryGetValue(inviteId, out var row)
                    ? row.Characters.ToArray() : System.Array.Empty<object>());
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            var character = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(NextId(http)),
                ["name"] = Text(body, "name") ?? "Character",
                ["level"] = TryProperty(body, "level", out var level) ? level.Clone() : null,
                ["class"] = Text(body, "class"),
                ["created_at"] = Timestamp(DateTimeOffset.UtcNow)
            };
            lock (PartnerGate)
            {
                if (!GameInvites.TryGetValue(inviteId, out var row))
                    GameInvites[inviteId] = row = NewInvite(inviteId, 0);
                row.Characters.Add(character);
            }
            return Results.Json(character);
        }
        if (http.Request.Method == "DELETE")
        {
            var body = await ReadBody(http);
            long? characterId = Snowflake(body, "character_id") ?? Snowflake(body, "id");
            lock (PartnerGate)
            {
                if (GameInvites.TryGetValue(inviteId, out var row))
                {
                    if (characterId is long id)
                        row.Characters.RemoveAll(character =>
                            character.TryGetValue("id", out var value) && value is string text &&
                            text == AccountSql.Id(id));
                    else row.Characters.Clear();
                }
            }
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> GameInviteJoinRoute(HttpContext http)
    {
        long inviteId = RouteId(http, "id");
        var body = await ReadBody(http);
        long? target = Snowflake(body, "user_id") ?? await MissingClientRoutes.User(http);
        GameInviteRow row;
        bool joined;
        GameOrganizationRow? organization;
        lock (PartnerGate)
        {
            if (!GameInvites.TryGetValue(inviteId, out var existing))
            {
                existing = NewInvite(inviteId, 0);
                GameInvites[inviteId] = existing;
            }
            joined = existing.Status != "accepted";
            if (joined) existing.Status = "accepted";
            existing.TargetUserId = target ?? existing.TargetUserId;
            row = existing;
            organization = GameOrganizations.TryGetValue(row.OrganizationId, out var org) ? org : null;
        }
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["invite_id"] = AccountSql.Id(row.Id),
            ["organization_id"] = AccountSql.Id(row.OrganizationId),
            ["organization"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(row.OrganizationId),
                ["name"] = organization?.Name ?? ""
            },
            ["joined"] = joined,
            ["status"] = row.Status
        });
    }

    // ---- networking and layouts ----------------------------------------------------------

    internal static async Task<IResult> NetworkingTokenRoute(HttpContext http)
    {
        if (http.Request.Method is "GET" or "POST" or "PUT" or "PATCH")
        {
            var row = new NetworkingTokenRow
            {
                Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            };
            lock (PartnerGate) NetworkingTokens[row.Token] = row;
            return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["token"] = row.Token,
                ["expires_at"] = Timestamp(row.ExpiresAt),
                ["expires_in"] = 3600,
                ["url"] = null,
                ["endpoint"] = null,
                ["scopes"] = System.Array.Empty<object>()
            });
        }
        if (http.Request.Method == "DELETE")
        {
            var body = await ReadBody(http);
            string? token = Text(body, "token") ?? http.Request.Query["token"];
            lock (PartnerGate)
            {
                if (token is not null) NetworkingTokens.Remove(token);
                else NetworkingTokens.Clear();
            }
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> LayoutRoute(HttpContext http)
    {
        long id = RouteId(http, "id"), id2 = RouteId(http, "id2");
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
            {
                if (Layouts.TryGetValue((id, id2), out var stored))
                    return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["id"] = AccountSql.Id(id),
                        ["type"] = AccountSql.Id(id2),
                        ["revision"] = stored.Revision,
                        ["widgets"] = System.Array.Empty<object>(),
                        ["layout"] = stored.Layout is JsonElement layout ? layout : null,
                        ["updated_at"] = Timestamp(stored.UpdatedAt)
                    });
            }
            return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(id),
                ["type"] = AccountSql.Id(id2),
                ["revision"] = 0,
                ["widgets"] = System.Array.Empty<object>(),
                ["layout"] = null,
                ["updated_at"] = null
            });
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            LayoutRow row;
            lock (PartnerGate)
            {
                Layouts.TryGetValue((id, id2), out var existing);
                row = new LayoutRow
                {
                    Layout = body ?? existing?.Layout,
                    Revision = (existing?.Revision ?? 0) + 1,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                Layouts[(id, id2)] = row;
            }
            return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(id),
                ["type"] = AccountSql.Id(id2),
                ["revision"] = row.Revision,
                ["widgets"] = System.Array.Empty<object>(),
                ["layout"] = row.Layout is JsonElement layout ? layout : null,
                ["updated_at"] = Timestamp(row.UpdatedAt)
            });
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate) Layouts.Remove((id, id2));
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    // ---- partner SDK storefront (unverified provider shapes) -----------------------------

    internal static async Task<(long Caller, IResult? Error)> PartnerCaller(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        return user is long id ? (id, null) : (0, SpacebarHttp.Unauthenticated(http.Request));
    }

    internal static async Task<IResult?> RequireApplication(HttpContext http, long applicationId, long caller)
    {
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(http.RequestAborted);
        await using var command = AccountSql.Command(db,
            "SELECT owner_id,bot_user_id FROM dbo.applications WHERE id=@id", null, ("id", applicationId));
        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted)) return Error(http, 404, 10002, "Unknown Application");
        long owner = reader.GetInt64(0);
        long? bot = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        if (caller != owner && caller != bot) return Error(http, 403, 50001, "Missing Access");
        return null;
    }

    internal static async Task<IResult?> RequireGuild(HttpContext http, long guildId, long caller)
    {
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(http.RequestAborted);
        await using var command = AccountSql.Command(db, """
            SELECT g.owner_id,
                CASE WHEN EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@caller) THEN 1 ELSE 0 END
            FROM dbo.guilds g WHERE g.id=@id;
            """, null, ("id", guildId), ("caller", caller));
        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted)) return Error(http, 404, 10004, "Unknown Guild");
        long owner = reader.GetInt64(0);
        bool member = reader.GetInt32(1) == 1;
        if (caller != owner && !member) return Error(http, 403, 50001, "Missing Access");
        return null;
    }

    internal static Dictionary<string, object?> StorefrontJson(long? applicationId, long? guildId) =>
        new(StringComparer.Ordinal)
        {
            ["application_id"] = IdString(applicationId),
            ["guild_id"] = IdString(guildId),
            ["published"] = false,
            ["storefront"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = IdString(applicationId ?? guildId),
                ["application_id"] = IdString(applicationId),
                ["guild_id"] = IdString(guildId),
                ["name"] = null,
                ["description"] = null,
                ["published"] = false,
                ["preview"] = false,
                ["announcement"] = null,
                ["skus"] = System.Array.Empty<object>()
            },
            ["skus"] = System.Array.Empty<object>(),
            ["entitlements"] = System.Array.Empty<object>()
        };

    internal static Dictionary<string, object?> SkuJson(long applicationId, long skuId, long? guildId) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(skuId),
            ["application_id"] = AccountSql.Id(applicationId),
            ["guild_id"] = IdString(guildId),
            ["name"] = null,
            ["description"] = null,
            ["price"] = null,
            ["currency"] = null,
            ["available"] = false,
            ["eligible"] = false,
            ["premium"] = false,
            ["entitlements"] = System.Array.Empty<object>(),
            ["sku"] = null
        };

    internal static async Task<IResult> ApplicationStorefront(HttpContext http)
    {
        long applicationId = RouteId(http, "id");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireApplication(http, applicationId, caller) is { } denied) return denied;
        return Results.Json(StorefrontJson(applicationId, null));
    }

    internal static async Task<IResult> ApplicationStorefrontPreview(HttpContext http)
    {
        long applicationId = RouteId(http, "id"), previewId = RouteId(http, "id2");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireApplication(http, applicationId, caller) is { } denied) return denied;
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["application_id"] = AccountSql.Id(applicationId),
            ["preview"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(previewId),
                ["application_id"] = AccountSql.Id(applicationId),
                ["name"] = null,
                ["description"] = null,
                ["published"] = false,
                ["announcement"] = null,
                ["skus"] = System.Array.Empty<object>()
            }
        });
    }

    internal static async Task<IResult> ApplicationStorefrontSku(HttpContext http)
    {
        long applicationId = RouteId(http, "id"), skuId = RouteId(http, "id2");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireApplication(http, applicationId, caller) is { } denied) return denied;
        return Results.Json(SkuJson(applicationId, skuId, null));
    }

    internal static async Task<IResult> ApplicationStorefrontSkuEligibility(HttpContext http)
    {
        long applicationId = RouteId(http, "id"), skuId = RouteId(http, "id2");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireApplication(http, applicationId, caller) is { } denied) return denied;
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sku_id"] = AccountSql.Id(skuId),
            ["application_id"] = AccountSql.Id(applicationId),
            ["guild_id"] = null,
            ["eligible"] = false,
            ["reasons"] = System.Array.Empty<object>(),
            ["entitlement"] = null
        });
    }

    internal static async Task<IResult> ApplicationStorefrontsPreview(HttpContext http)
    {
        long applicationId = RouteId(http, "id");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireApplication(http, applicationId, caller) is { } denied) return denied;
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["application_id"] = AccountSql.Id(applicationId),
            ["storefronts"] = System.Array.Empty<object>(),
            ["previews"] = System.Array.Empty<object>(),
            ["skus"] = System.Array.Empty<object>()
        });
    }

    internal static async Task<IResult> GuildStorefront(HttpContext http)
    {
        long guildId = RouteId(http, "id");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireGuild(http, guildId, caller) is { } denied) return denied;
        return Results.Json(StorefrontJson(null, guildId));
    }

    internal static Dictionary<string, object?> AnnouncementJson(long guildId, string? announcement) =>
        new(StringComparer.Ordinal)
        {
            ["guild_id"] = AccountSql.Id(guildId),
            ["announcement"] = announcement,
            ["enabled"] = announcement is not null,
            ["updated_at"] = announcement is null ? null : Timestamp(DateTimeOffset.UtcNow)
        };

    internal static async Task<IResult> GuildStorefrontAnnouncement(HttpContext http)
    {
        long guildId = RouteId(http, "id");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireGuild(http, guildId, caller) is { } denied) return denied;
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
                return Results.Json(AnnouncementJson(guildId,
                    GuildAnnouncements.TryGetValue(guildId, out var text) ? text : null));
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            lock (PartnerGate)
            {
                if (TryProperty(body, "announcement", out var value))
                {
                    if (value.ValueKind == JsonValueKind.String) GuildAnnouncements[guildId] = value.GetString()!;
                    else if (value.ValueKind == JsonValueKind.Null) GuildAnnouncements.Remove(guildId);
                }
                if (TryProperty(body, "enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
                    GuildAnnouncements.Remove(guildId);
                return Results.Json(AnnouncementJson(guildId,
                    GuildAnnouncements.TryGetValue(guildId, out var current) ? current : null));
            }
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate) GuildAnnouncements.Remove(guildId);
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> GuildStorefrontSku(HttpContext http)
    {
        long guildId = RouteId(http, "id"), skuId = RouteId(http, "id2");
        var (caller, authError) = await PartnerCaller(http);
        if (authError is not null) return authError;
        if (await RequireGuild(http, guildId, caller) is { } denied) return denied;
        return Results.Json(SkuJson(0, skuId, guildId));
    }

    internal static Dictionary<string, object?> LaunchAnnouncementJson(bool dismissed) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = null,
            ["announcement"] = null,
            ["dismissed"] = dismissed,
            ["acknowledged"] = dismissed
        };

    internal static async Task<IResult> StorefrontLaunchAnnouncement(HttpContext http)
    {
        long caller = await MissingClientRoutes.User(http) ?? 0;
        bool dismissed;
        lock (PartnerGate) dismissed = LaunchAnnouncementsDismissed.Contains(caller);
        if (http.Request.Method == "GET") return Results.Json(LaunchAnnouncementJson(dismissed));
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            bool dismiss = !TryProperty(body, "dismissed", out var value) || value.ValueKind != JsonValueKind.False;
            lock (PartnerGate)
            {
                if (dismiss) LaunchAnnouncementsDismissed.Add(caller);
                else LaunchAnnouncementsDismissed.Remove(caller);
            }
            return Results.Json(LaunchAnnouncementJson(dismiss));
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate) LaunchAnnouncementsDismissed.Remove(caller);
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    // ---- partners ------------------------------------------------------------------------

    internal static Dictionary<string, object?> PartnerApplicationJson(PartnerApplicationRow row) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(row.Id),
            ["user_id"] = AccountSql.Id(row.UserId),
            ["status"] = row.Status,
            ["application_type"] = row.ApplicationType,
            ["created_at"] = Timestamp(row.CreatedAt),
            ["updated_at"] = Timestamp(row.UpdatedAt)
        };

    internal static async Task<IResult> PartnersApply(HttpContext http)
    {
        long caller = await MissingClientRoutes.User(http) ?? 0;
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
            {
                if (PartnerApplications.TryGetValue(caller, out var existing))
                    return Results.Json(PartnerApplicationJson(existing));
                return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = null,
                    ["user_id"] = AccountSql.Id(caller),
                    ["status"] = "not_applied",
                    ["application_type"] = null,
                    ["created_at"] = null,
                    ["updated_at"] = null
                });
            }
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            PartnerApplicationRow row;
            lock (PartnerGate)
            {
                if (!PartnerApplications.TryGetValue(caller, out var existing))
                {
                    existing = new PartnerApplicationRow { Id = NextId(http), UserId = caller };
                    PartnerApplications[caller] = existing;
                }
                existing.ApplicationType = Text(body, "application_type") ?? Text(body, "type") ?? existing.ApplicationType;
                existing.Status = Text(body, "status") ?? "pending";
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                row = existing;
            }
            return Results.Json(PartnerApplicationJson(row));
        }
        if (http.Request.Method == "DELETE")
        {
            lock (PartnerGate) PartnerApplications.Remove(caller);
            return Results.NoContent();
        }
        return Results.NoContent();
    }

    internal static Dictionary<string, object?> PartnerConnectionJson(PartnerConnectionRow row) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(row.Id),
            ["partner_id"] = AccountSql.Id(row.PartnerId),
            ["type"] = row.Type,
            ["status"] = row.Status,
            ["created_at"] = Timestamp(row.CreatedAt)
        };

    internal static async Task<IResult> PartnersConnections(HttpContext http)
    {
        long caller = await MissingClientRoutes.User(http) ?? 0;
        if (http.Request.Method == "GET")
        {
            lock (PartnerGate)
                return Results.Json(PartnerConnections.TryGetValue(caller, out var list)
                    ? list.Select(PartnerConnectionJson).ToArray() : System.Array.Empty<object>());
        }
        if (http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ReadBody(http);
            var row = new PartnerConnectionRow
            {
                Id = NextId(http),
                PartnerId = Snowflake(body, "partner_id") ?? Snowflake(body, "id") ?? 0,
                Type = Text(body, "type") ?? Text(body, "connection_type") ?? "partner"
            };
            lock (PartnerGate)
            {
                if (!PartnerConnections.TryGetValue(caller, out var list))
                    PartnerConnections[caller] = list = [];
                list.Add(row);
            }
            return Results.Json(PartnerConnectionJson(row));
        }
        if (http.Request.Method == "DELETE")
        {
            var body = await ReadBody(http);
            long? id = Snowflake(body, "id") ?? QueryId(http, "id");
            lock (PartnerGate)
            {
                if (!PartnerConnections.TryGetValue(caller, out var list)) return Results.NoContent();
                if (id is long one) list.RemoveAll(row => row.Id == one);
                else list.Clear();
            }
            return Results.NoContent();
        }
        return Results.NoContent();
    }
    }
}
