// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/interactions/receiving-and-responding.mdx
// (https://docs.discord.food/interactions/receiving-and-responding, discord-userdoccers master).
//
// Every RouteHeader on that page is already served by the native server:
//   POST   /interactions/{interaction.id}/{interaction.token}/callback     Applications/ApplicationEndpoints.cs (+ InteractionCallbacks.cs)
//   GET    /webhooks/{application.id}/{interaction.token}/messages/@original   Applications/WebhookMessages.cs (via {messageId})
//   PATCH  /webhooks/{application.id}/{interaction.token}/messages/@original   Applications/WebhookMessages.cs (via {messageId})
//   DELETE /webhooks/{application.id}/{interaction.token}/messages/@original   Applications/WebhookMessages.cs (via {messageId})
//   POST   /webhooks/{application.id}/{interaction.token}                  Applications/WebhookMessages.cs
//   GET    /webhooks/{application.id}/{interaction.token}/messages/{message.id}   Applications/WebhookMessages.cs
//   PATCH  /webhooks/{application.id}/{interaction.token}/messages/{message.id}   Applications/WebhookMessages.cs
//   DELETE /webhooks/{application.id}/{interaction.token}/messages/{message.id}   Applications/WebhookMessages.cs
//   POST   /interactions                                                   Applications/Interactions.cs
//
// The callback handler's allowed map follows the pinned discord-oss Interaction.ts
// processInteractionCallback (types 1-9 and 12), so the documented IFRAME_MODAL callback
// (type 11) is rejected as invalid even though the docs define it and the gateway event it
// produces. This file overrides only that route with Order = -1, handles type 11, and hands
// every other callback straight back to InteractionCallback, so the existing behaviour is
// unchanged for the rest of the page.
//
// Skipped, with reasons:
//   * Interaction type 6 SOCIAL_LAYER_SKU_PURCHASE_ELIGIBILITY and callback type 13: the docs
//     footnote says type-6 interactions are created by the partner-SDK storefront eligibility
//     endpoint, and that handler (Missing/PartnerMissing.cs ApplicationStorefrontSkuEligibility)
//     answers the eligibility object directly. No type-6 interaction ever reaches the registry,
//     so a type-13 callback would be unreachable.
//   * Callback type 10 PREMIUM_REQUIRED is deprecated (docs point at premium buttons instead).
//   * POST /interactions file uploads stay 501: the pinned upstream handler rejects them too
//     (documented intentional gap in .opencode-findings/gap-inventory.md).
using System.Text.Json;
using Microsoft.AspNetCore.Routing;

namespace Spacebar.Server;

public static class InteractionResponsesDocGapsEndpoints
{
    /// <summary>Host wiring: call once from Program.cs next to MapApplications.</summary>
    public static void Map(WebApplication app) => ApplicationEndpoints.MapInteractionResponsesDocGaps(app);
}

public static partial class ApplicationEndpoints
{
    // IFRAME_MODAL application flag (pages/resources/application.mdx: 1 << 26).
    private const int IframeModalFlag = 1 << 26;
    private const string CallbackPath = "/api/interactions/{interactionId:long}/{interactionToken}/callback";

    internal static void MapInteractionResponsesDocGaps(WebApplication app)
    {
        // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins
        // (same override pattern as EmojiDocGaps/CheckpointDocGaps).
        app.MapMethods(CallbackPath, ["POST"],
            (Func<HttpContext, Task<IResult>>)(context => Run(context, CallbackWithIframeModal))).Add(builder =>
        {
            if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
        });
    }

    // Peek the callback type, then either handle IFRAME_MODAL here or rewind and let the
    // existing InteractionCallback run unchanged.
    private static async Task<IResult> CallbackWithIframeModal(Request r)
    {
        int? type = await PeekCallbackType(r);
        return type == 11 ? await IframeModalResponse(r) : await InteractionCallback(r, Registry!);
    }

    private static async Task<int?> PeekCallbackType(Request r)
    {
        if (r.Http.Request.HasFormContentType)
        {
            // The parsed form is cached on the request, so the delegate can read it again.
            var form = await r.Http.Request.ReadFormAsync(r.Ct);
            if (form["payload_json"].Count > 1) throw GuildError.Invalid("payload_json");
            if (form["payload_json"].FirstOrDefault() is not string json) return null;
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("type", out var value) && value.TryGetInt32(out int parsed) ? parsed : null;
        }
        r.Http.Request.EnableBuffering();
        using var body = await JsonDocument.ParseAsync(r.Http.Request.Body, cancellationToken: r.Ct);
        r.Http.Request.Body.Position = 0;
        return body.RootElement.ValueKind == JsonValueKind.Object &&
            body.RootElement.TryGetProperty("type", out var type) && type.TryGetInt32(out int number) ? number : null;
    }

    // InteractionCallbackType.IFRAME_MODAL: the docs' Interaction Callback IFrame Modal Data
    // Structure plus the gateway's Interaction IFrame Modal Create event.
    private static async Task<IResult> IframeModalResponse(Request r)
    {
        var i = Registry!.Claim(r, r.Id("interactionId"), (string)r.Http.Request.RouteValues["interactionToken"]!);
        var body = await r.Body();
        GuildInput.Only(body, "type", "data");
        if (!body.TryGetProperty("type", out var typeValue) || GuildInput.Number(typeValue, "type", 1, 13) != 11) throw GuildError.Invalid("type");
        // Allowed by APPLICATION_COMMAND and MESSAGE_COMPONENT only.
        if (i.Type is not (2 or 3)) throw new GuildError(400, 50035, "Interaction callback type is not valid for this interaction");
        var data = body.TryGetProperty("data", out var payload) && payload.ValueKind == JsonValueKind.Object ? payload : throw GuildError.Invalid("data");
        GuildInput.Only(data, "iframe_path", "title", "modal_size", "custom_id");
        string iframePath = RequiredText(data, "iframe_path", 1, 2048);
        string title = RequiredText(data, "title", 1, 45);
        int modalSize = data.TryGetProperty("modal_size", out var size) ? GuildInput.Number(size, "modal_size", 1, 3) : throw GuildError.Invalid("modal_size");
        string customId = RequiredText(data, "custom_id", 1, 100);

        var c = await InteractionAccess(r, i.User, i.App, i.Channel, i.Guild);
        if (c.Bot != i.Bot) throw GuildError.Denied();
        if (i.Command != null) await InvocableCommand(r, c, i.Command.Value);
        GuildRow? source = null;
        if (i.Message != null) source = await InteractionMessage(r, c, i.Message.Value, true);
        if (i.Type == 3 && (source?["components"] is not JsonElement components || !FindComponent(components, i.Name, i.CommandType).HasValue))
            throw GuildError.Invalid("Component was removed or disabled");

        var app = await FindApp(r, i.App);
        // "Only available if the application has the IFRAME_MODAL flag."
        if ((app.Int("flags") & IframeModalFlag) == 0) throw GuildError.Denied();

        // The callback acknowledges the interaction like any other response.
        r.Guild.Emit([i.User], "INTERACTION_SUCCESS", new { id = Snow(i.Id), nonce = i.Nonce ?? "" });
        var application = new Dictionary<string, object?>
        {
            ["id"] = Snow(i.App), ["name"] = app["name"], ["icon"] = app["icon"],
            ["description"] = app["description"] ?? "", ["flags"] = app.Int("flags"),
            ["bot"] = await PublicUser(r, app["bot_user_id"]),
        };
        // Gateway Interaction IFrame Modal Create structure.
        r.Guild.Emit([i.User], "INTERACTION_IFRAME_MODAL_CREATE", new
        {
            id = Snow(i.Id), channel_id = Snow(i.Channel), custom_id = customId, application,
            title, iframe_path = iframePath, modal_size = modalSize, nonce = i.Nonce,
        });

        if (r.Http.Request.Query["with_response"].ToString() == "true")
            return Results.Json(new
            {
                interaction = new
                {
                    id = Snow(i.Id), type = i.Type, channel_id = Snow(i.Channel),
                    guild_id = i.Guild is long guild ? Snow(guild) : null,
                },
                resource = new { type = 11 },
            });
        return Results.NoContent();
    }
}
