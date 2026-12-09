// SPDX-License-Identifier: AGPL-3.0-or-later
// Activities / application-directory / disclosures / entitlements harvest hook.
//
// Every discord-oss e9d908f3 method+path in this family is already registered by an existing
// native handler, so this partial intentionally adds no endpoints: a second registration for the
// same method+path would be an ambiguous duplicate (route_coverage.py reports duplicates too).
// Owning handlers: Community/EmbeddedActivities.cs (shelf, launch, join, leave),
// Community/ApplicationDirectory.cs (directory application, similar, collections, search),
// StubCosmetics.cs (categories, guild/user entitlements), UApiDisclosures.cs (disclosures),
// ApplicationEndpoints.cs + ApplicationMedia.cs (application entitlements, emojis, reset).
// Depth fixes for those handlers live beside the handlers, not here.
namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    static partial void MapActivitiesExtras(WebApplication app)
    {
    }
}
