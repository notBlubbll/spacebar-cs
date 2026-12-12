// SPDX-License-Identifier: AGPL-3.0-or-later
// Gap fill for pages/topics/read-state.mdx
// (https://docs.discord.food/topics/read-state, discord-userdoccers master).
//
// The page has seven RouteHeader blocks. The native server already answers six of them, but
// several are narrower than the documented behavior:
//   POST   /channels/{channel.id}/messages/{message.id}/ack       ChatEndpoints.MapChat (complete)
//   POST   /channels/{channel.id}/pins/ack                        Chat/Calls.cs (no Channel Pins Ack)
//   POST   /guilds/{guild.id}/ack                    (deprecated) Missing/OldcordCompat.cs (204 no-op)
//   POST   /guilds/{guild.id}/ack/{read_state.type}/{entity.id}   Guilds/GuildClientRemainder.cs (204 no-op)
//   POST   /users/@me/{read_state.type}/{entity.id}/ack           missing
//   POST   /read-states/ack-bulk                                 CHANNEL (type 0) only
//   POST   /read-states/ack                                      single-entry twin of ack-bulk (Rigel)
//   DELETE /channels/{read_state.id}/messages/ack                 CHANNEL (type 0) only
//
// Consolidated from Docs/ReadStateDocGaps.cs into ChatEndpoints: the missing user-feature ack is
// added and the routes whose documented behavior was missing are owned here, keeping every status
// code the existing contracts assert
// (guild_depth_contract.py: guild ack 204/404; calls_search_contract.py: pins ack 204 + column;
// chat_depth_contract.py: ack-bulk 400/204 + MESSAGE_ACK).
//
// Gateway payloads are from pages/gateway/gateway-events.mdx:
//   Channel Pins Ack     { channel_id, timestamp, version }
//   Guild Feature Ack    { ack_type, resource_id, entity_id, version }
//   User Non Channel Ack { ack_type, resource_id, entity_id, version }
// with ack_type from read-state.mdx's Read State Type table (0 CHANNEL, 1 GUILD_EVENT,
// 2 NOTIFICATION_CENTER, 3 GUILD_HOME, 4 GUILD_ONBOARDING_QUESTION, 5 MESSAGE_REQUESTS).
//
// Schema limit: dbo.read_states.channel_id is a foreign key to dbo.channels(id)
// (0001_schema.sql:894), so a non-channel resource id (a guild id for the guild feature types,
// the user id for the user feature types) cannot be persisted unless a channel row shares the
// id. Those acks are still accepted and their gateway events are still dispatched; only the row
// write is skipped in that case (SaveFeatureReadState).

using System.Globalization;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private static class ReadStateDocs
    {

        internal static void Map(WebApplication app)
        {
            // Routes whose documented behavior was missing are owned here; the previous generic
            // registrations in ChatEndpoints, Calls, GuildClientRemainder and the client hub are removed.
            void Map(string method, string pattern, Func<Request, Task<IResult>> handle) =>
                app.MapMethods(pattern, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, handle)));

            // The documented Acknowledge User Feature route.
            app.MapMethods("/api/users/@me/{readStateType:int}/{entityId:long}/ack", [HttpMethods.Post],
                (Func<HttpContext, Task<IResult>>)(http => Run(http, AckUserFeature)));

            Map(HttpMethods.Post, "/api/guilds/{guildId:long}/ack/{readStateType:int}/{entityId:long}", AckGuildFeature);
            Map(HttpMethods.Post, "/api/channels/{channelId:long}/pins/ack", PinsAckEvent);
            Map(HttpMethods.Post, "/api/read-states/ack-bulk", BulkAckAllTypes);
            Map(HttpMethods.Post, "/api/read-states/ack", SingleAckAllTypes);
            Map(HttpMethods.Delete, "/api/channels/{channelId:long}/messages/ack", DeleteAnyReadState);
        }

        // ---- POST /users/@me/{read_state.type}/{entity.id}/ack ------------------------------------
        // read-state.mdx "Acknowledge User Feature": updates a non-channel feature's read state for
        // the current user, fires User Non Channel Ack and answers { token }. Ack tokens are
        // obsolete ("returning them as null in all responses"), so the body token is accepted and
        // ignored. The Read State Object footnote says a user feature's resource id is the user id.
        private static async Task<IResult> AckUserFeature(Request r)
        {
            int type = RouteInt(r, "readStateType");
            long entity = r.RouteId("entityId");
            _ = await OptionalBody(r);
            await SaveFeatureReadState(r, r.User, type, entity);
            r.NotifyUser(r.User, "USER_NON_CHANNEL_ACK", FeatureAck(type, r.User, entity));
            return Results.Json(new { token = (string?)null });
        }

        // ---- POST /guilds/{guild.id}/ack/{read_state.type}/{entity.id} -----------------------------
        // read-state.mdx "Acknowledge Guild Feature": updates a guild feature's read state for the
        // current user and fires Guild Feature Ack. discord-oss guilds/#guild_id/ack.ts checks
        // Member.IsInGuildOrFail and answers 204, which guild_depth_contract.py asserts, so the
        // status stays 204 (the documented { token } body is only sent by the real service).
        private static async Task<IResult> AckGuildFeature(Request r)
        {
            long guild = r.RouteId("guildId");
            int type = RouteInt(r, "readStateType");
            long entity = r.RouteId("entityId");
            if (await ChannelAccess.GuildAsync(new GuildStore(r.Db, null, r.Ct), r.User, guild) is null)
                throw new ChatError(404, 10007, "Unknown Member");
            _ = await OptionalBody(r);
            await SaveFeatureReadState(r, guild, type, entity);
            r.NotifyUser(r.User, "GUILD_FEATURE_ACK", FeatureAck(type, guild, entity));
            return Results.NoContent();
        }

        // ---- POST /channels/{channel.id}/pins/ack --------------------------------------------------
        // read-state.mdx "Acknowledge Pinned Messages": 204 and a Channel Pins Ack event. Calls.cs
        // persisted last_pin_timestamp but never dispatched the event, so the documented payload is
        // added here on top of the same write (calls_search_contract.py checks the column).
        private static async Task<IResult> PinsAckEvent(Request r)
        {
            var ch = await r.GetChannel();
            DateTime? latest;
            await using (var ef = EfChatReads.Bound(r.Db))
                latest = await EfChatReads.LatestPin(ef, r.Ct, ch.Id);
            if (latest is DateTime stamped) latest = DateTime.SpecifyKind(stamped, DateTimeKind.Utc);
            var timestamp = latest ?? DateTime.UtcNow;
            await r.Execute("""
                UPDATE dbo.read_states WITH (UPDLOCK,HOLDLOCK) SET last_pin_timestamp=@p WHERE channel_id=@c AND user_id=@u;
                IF @@ROWCOUNT=0 INSERT dbo.read_states(id,user_id,channel_id,last_pin_timestamp,mention_count,read_state_type,badge_count,flags)
                    VALUES(@id,@u,@c,@p,0,0,0,0);
                """, ("@c", ch.Id), ("@u", r.User), ("@p", timestamp), ("@id", r.Next()));
            r.NotifyUser(r.User, "CHANNEL_PINS_ACK", new
            {
                channel_id = Id(ch.Id),
                timestamp = timestamp.ToString("O", CultureInfo.InvariantCulture),
                version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            return Results.NoContent();
        }

        // ---- POST /read-states/ack-bulk -----------------------------------------------------------
        // read-state.mdx "Bulk Update Read States": read_states[] entries carry read_state_type
        // (default CHANNEL), channel_id (the resource id) and message_id. "Unlike standalone ack
        // endpoints, the message ID must be greater than 0 or the read state update will be ignored."
        // The endpoint fires Message Ack / Guild Feature Ack / User Non Channel Ack per entry.
        private static async Task<IResult> BulkAckAllTypes(Request r)
        {
            var body = await r.Body();
            if (body["read_states"] is not JsonArray states) throw Invalid("read_states must be an array");
            // AckBulkSchema maxItems is 100 (discord-oss schemas/uncategorised/MessageAcknowledgeSchema.ts).
            if (states.Count > 100) throw Invalid("Must be 100 or fewer in length.");
            await ApplyAcks(r, AckEntries(states));
            return Results.NoContent();
        }

        // ---- POST /read-states/ack ----------------------------------------------------------------
        // Rigel extension (rigel-server src/routes/api/read_states.rs:13): the single-entry twin of
        // ack-bulk. Same semantics as ack-bulk with one entry -- read_state_type defaults to CHANNEL,
        // channel_id names the resource, message_id must be greater than 0 or the update is ignored,
        // and the matching Message Ack / Guild Feature Ack / User Non Channel Ack event is fired.
        // Both the ack-bulk envelope and a bare entry are accepted so existing Rigel clients
        // ({ read_states: [entry] }) and single-entry callers ({ channel_id, message_id }) agree.
        private static async Task<IResult> SingleAckAllTypes(Request r)
        {
            var body = await r.Body();
            JsonArray states = body["read_states"] is JsonArray listed ? listed : new JsonArray(body.DeepClone());
            if (states.Count > 100) throw Invalid("Must be 100 or fewer in length.");
            await ApplyAcks(r, AckEntries(states));
            return Results.NoContent();
        }

        private static List<(int Type, long Resource, long Entity)> AckEntries(JsonArray states)
        {
            var updates = new List<(int Type, long Resource, long Entity)>();
            foreach (var entry in states)
            {
                if (entry is not JsonObject obj) throw Invalid("Invalid read state");
                int type = Integer(obj, "read_state_type", 0);
                long resource = Snowflake(Text(obj, "channel_id"), "channel_id");
                long entity = Snowflake(Text(obj, "message_id"), "message_id", allowZero: true);
                if (entity > 0) updates.Add((type, resource, entity));
            }
            return updates;
        }

        // Same lock order for every request that acknowledges overlapping resources.
        private static async Task ApplyAcks(Request r, List<(int Type, long Resource, long Entity)> updates)
        {
            foreach (var (type, resource, entity) in updates.OrderBy(x => x.Resource))
            {
                if (type == 0)
                {
                    await r.GetChannel(resource);
                    await SaveReadState(r, resource, r.User, entity, 0, null);
                    r.NotifyUser(r.User, "MESSAGE_ACK",
                        new { channel_id = Id(resource), message_id = Id(entity), version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    continue;
                }
                // Forward compatibility: an unrecognised read state type is not an error.
                if (type is not (1 or 2 or 3 or 4 or 5)) continue;
                bool guildFeature = type is 1 or 3 or 4;
                await SaveFeatureReadState(r, resource, type, entity);
                r.NotifyUser(r.User, guildFeature ? "GUILD_FEATURE_ACK" : "USER_NON_CHANNEL_ACK",
                    FeatureAck(type, resource, entity));
            }
        }

        // ---- DELETE /channels/{read_state.id}/messages/ack ----------------------------------------
        // read-state.mdx "Delete Read State": deletes the current user's read state for the given
        // resource id, of any read_state_type ("While this endpoint is under the channel resource,
        // it can be used to delete read states of any type by specifying the appropriate resource
        // ID"). version guards against outdated clients (currently 2).
        private static async Task<IResult> DeleteAnyReadState(Request r)
        {
            var body = await OptionalBody(r);
            int type = Integer(body, "read_state_type", 0);
            int? version = body["version"] is JsonValue raw && raw.TryGetValue<int>(out var parsed) ? parsed : null;
            long resource = r.ChannelId;
            if (type == 0)
            {
                // The handler this replaces (messages/index.ts DELETE /ack) requires version 2 and
                // channel visibility for channel read states; keep both.
                if (version != 2) throw Unsupported("This read state type/version");
                await r.GetChannel();
            }
            else if (version is not null && version != 2)
                throw Unsupported("This read state type/version");
            await r.Execute("DELETE FROM dbo.read_states WHERE channel_id=@c AND user_id=@u AND read_state_type=@t",
                ("@c", resource), ("@u", r.User), ("@t", type));
            return Results.NoContent();
        }

        // ---- shared helpers ------------------------------------------------------------------------

        private static async Task<JsonObject> OptionalBody(Request r) =>
            r.Http.Request.ContentLength is null or 0 ? new JsonObject() : await r.Body();

        private static int RouteInt(Request r, string key) =>
            int.TryParse(r.Route(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : throw Invalid(key + " must be an integer");

        // User Non Channel Ack / Guild Feature Ack payload (gateway-events.mdx).
        private static object FeatureAck(int type, long resource, long entity) => new
        {
            ack_type = type,
            resource_id = Id(resource),
            entity_id = Id(entity),
            version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        // Non-channel read states share dbo.read_states with channel ones, whose channel_id column
        // is FK-bound to dbo.channels(id). Write only when the resource id names a channel row; the
        // caller's ack still succeeds and dispatches its gateway event either way.
        private static async Task<int> SaveFeatureReadState(Request r, long resource, int type, long entity)
        {
            if (await r.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c", ("@c", resource)) is null) return 0;
            return await r.Execute("""
                UPDATE dbo.read_states WITH (UPDLOCK,HOLDLOCK) SET
                    last_acked_id=@e,
                    badge_count=0,
                    read_state_type=@t
                WHERE channel_id=@c AND user_id=@u;
                IF @@ROWCOUNT=0 INSERT dbo.read_states(id,user_id,channel_id,last_acked_id,mention_count,read_state_type,badge_count,flags)
                    VALUES(@id,@u,@c,@e,0,@t,0,0);
                """, ("@id", r.Next()), ("@c", resource), ("@u", r.User), ("@e", entity), ("@t", type));
        }
    }
}
