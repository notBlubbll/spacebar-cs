// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from extra/admin-api/Spacebar.UApi/Controllers/Applications/ApplicationRpcController.cs.
using System.Text.Json.Serialization;

namespace Spacebar.Server;

public static class UApiDisclosures
{
    public static void MapUApiDisclosures(this WebApplication app)
    {
        var route = app.MapGroup("/api/applications/{applicationId:long}/disclosures");
        route.AddEndpointFilter(InstanceEndpoints.RequireSession);
        route.MapGet("", () => new ApplicationDisclosures { Disclosures = [], AckedDisclosures = [], AllAcked = true });
        route.MapPost("", (ApplicationDisclosureAck ack) => ack.Disclosures is null ? Results.BadRequest() : Results.Ok(ack));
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
