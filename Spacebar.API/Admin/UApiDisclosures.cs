// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from extra/admin-api/Spacebar.UApi/Controllers/Applications/ApplicationRpcController.cs.
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static class UApiDisclosures
{
    public static void MapUApiDisclosures(this WebApplication app)
    {
        var route = app.MapGroup("/api/applications/{applicationId:long}/disclosures");
        route.AddEndpointFilter(InstanceEndpoints.RequireSession);
        route.MapGet("", GetDisclosures);
        // discord-oss disclosures.ts acks unconditionally with 204; the body is never read.
        route.MapPost("", () => Results.NoContent());
    }

    // discord-oss checks Application.exists first, so an unknown id is UNKNOWN_APPLICATION.
    private static async Task<IResult> GetDisclosures(long applicationId, SpacebarDbContext db, CancellationToken ct)
    {
        if (!await db.Applications.AsNoTracking().AnyAsync(a => a.Id == applicationId, ct))
            return new GuildError(404, 10002, "Unknown Application");
        return Results.Json(new ApplicationDisclosures { Disclosures = [], AckedDisclosures = [], AllAcked = true });
    }

    internal class ApplicationDisclosureAck
    {
        [JsonPropertyName("disclosures")]
        public required List<ApplicationDisclosureType> Disclosures { get; set; }

        public enum ApplicationDisclosureType { UnspecifiedDisclosure, IpLocation, DisplaysAdvertisements, PartnerSdkDataSharingMessage }
    }

    internal sealed class ApplicationDisclosures : ApplicationDisclosureAck
    {
        [JsonPropertyName("acked_disclosures")]
        public required List<ApplicationDisclosureType> AckedDisclosures { get; set; }
        [JsonPropertyName("all_acked")]
        public bool AllAcked { get; set; }
    }
}
