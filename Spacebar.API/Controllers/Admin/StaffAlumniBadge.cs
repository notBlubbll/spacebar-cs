// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/api/util/utility/moderatorBadge.ts syncModeratorAlumni and
// src/util/util/BadgeCatalog.ts LEGACY_BADGES (certified_moderator). A user carries the
// CERTIFIED_MODERATOR flag while they hold a moderation-only staff role or an alumni badge.
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class StaffAlumniBadge
{
    // Discord UserFlags CERTIFIED_MODERATOR.
    internal const long CertifiedModeratorFlag = 1L << 18;
    // LEGACY_BADGES certified_moderator.icon.
    internal const string ModeratorAlumniIcon = "fee1624003e2fee35cb398e125dc479b";

    internal const long ModerationRights = AdminAccess.ModerateUsers | AdminAccess.ManageMessages;
    internal const long AdministrationRights = AdminAccess.Operator | AdminAccess.ManageUsers | AdminAccess.ManageGuilds
        | AdminAccess.ManageStaff | AdminAccess.BypassRateLimits | AdminAccess.SendBackdatedEvents | AdminAccess.CreateRegistrationTokens;

    internal static bool IsModeratorRole(long rights) =>
        (rights & ModerationRights) != 0 && (rights & AdministrationRights) == 0;

    /// <summary>Recomputes the flag for the given users and writes only rows whose stored flags differ.</summary>
    internal static async Task<int> SyncAsync(SqlConnection db, SqlTransaction? tx, IEnumerable<long> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0) return 0;
        var json = "[" + string.Join(",", ids) + "]";
        await using var cmd = AccountSql.Command(db, """
            WITH wanted AS (
                SELECT u.id,
                    CASE WHEN EXISTS (
                            SELECT 1 FROM dbo.staff_role_members m JOIN dbo.staff_roles r ON r.id = m.role_id
                            WHERE m.user_id = u.id AND (r.rights & @modMask) <> 0 AND (r.rights & @adminMask) = 0)
                        OR EXISTS (
                            SELECT 1 FROM OPENJSON(u.badge_ids) j JOIN dbo.badges b ON b.id = CAST(j.value AS nvarchar(850))
                            WHERE b.icon = @icon)
                    THEN 1 ELSE 0 END AS want
                FROM dbo.users u WHERE u.id IN (SELECT CAST(value AS bigint) FROM OPENJSON(@ids))
            )
            UPDATE u SET
                public_flags = CASE WHEN w.want = 1 THEN u.public_flags | @flag ELSE u.public_flags & ~@flag END,
                flags = CASE WHEN w.want = 1 THEN u.flags | @flag ELSE u.flags & ~@flag END
            FROM dbo.users u JOIN wanted w ON w.id = u.id
            WHERE (w.want = 1 AND ((u.public_flags & @flag) = 0 OR (u.flags & @flag) = 0))
               OR (w.want = 0 AND ((u.public_flags & @flag) <> 0 OR (u.flags & @flag) <> 0));
            """, tx,
            ("ids", json), ("flag", CertifiedModeratorFlag), ("icon", ModeratorAlumniIcon),
            ("modMask", ModerationRights), ("adminMask", AdministrationRights));
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
