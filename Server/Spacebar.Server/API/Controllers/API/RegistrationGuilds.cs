using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // The pinned User.register auto-joins configured guilds after saving the user. A
    // stale deployment guild ID does not invalidate an otherwise valid registration.
    internal static async Task AutoJoinRegisteredAsync(HttpContext http, long userId, bool bot, CancellationToken ct)
    {
        var services = http.RequestServices;
        var database = services.GetRequiredService<SpacebarDatabase>();
        var snowflake = services.GetRequiredService<SpacebarSnowflake>();
        var events = services.GetRequiredService<SpacebarEvents>();
        await using var db = await database.OpenAsync(ct);
        var initial = new GuildRequest(http, new GuildStore(db, null, ct), userId, snowflake);
        if (!await Setting(initial, "guild_autoJoin_enabled", true) || bot && !await Setting(initial, "guild_autoJoin_bots", false)) return;
        foreach (var guild in await ConfiguredAutoJoinGuilds(initial))
        {
            try
            {
                await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var request = new GuildRequest(http, new GuildStore(db, tx, ct), userId, snowflake);
                if (await request.Db.Scalar("SELECT id FROM dbo.guilds WITH (UPDLOCK,HOLDLOCK) WHERE id=@g", ("g", guild)) is null) continue;
                await using (var members = EfProtocolReads.Bound(db, tx))
                    if (await members.Members.AsNoTracking().AnyAsync(m => m.GuildId == guild && m.Id == userId, ct)) continue;
                await AddMember(request, guild);
                await JoinedGuild(request, guild);
                await tx.CommitAsync(ct);
                foreach (var (recipient, name, data) in request.Events) events.PublishToUser(recipient, name, data);
            }
            catch (Exception error) when (error is SqlException or GuildError)
            {
                services.GetRequiredService<ILogger<GuildRequest>>().LogWarning("Auto-join did not complete for guild {GuildId}, reason {ErrorType}.", guild, error.GetType().Name);
            }
        }
    }

    internal static async Task<HashSet<long>> ConfiguredAutoJoinGuilds(GuildRequest request)
    {
        var ids = new HashSet<long>();
        var configured = request.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:Guild:AutoJoin:Guilds");
        if (configured.Exists())
        {
            foreach (var item in configured.GetChildren()) Add(item.Value);
            return ids;
        }
        var rows = await request.Db.Rows("SELECT [value] FROM dbo.config WHERE [key]=N'guild_autoJoin_guilds' OR [key] LIKE N'guild[_]autoJoin[_]guilds[_]%' ");
        foreach (var row in rows)
        {
            if (row["value"] is not string json) continue;
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var value in document.RootElement.EnumerateArray()) Add(value.ToString());
            else Add(document.RootElement.ToString());
        }
        return ids;

        void Add(string? candidate)
        {
            if (long.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) ids.Add(id);
        }
    }
}
