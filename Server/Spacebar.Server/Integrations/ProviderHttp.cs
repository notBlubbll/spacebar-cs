// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

namespace Spacebar.Server;

internal sealed class ProviderResponseException(System.Net.HttpStatusCode? statusCode = null) : Exception
{
    internal System.Net.HttpStatusCode? StatusCode { get; } = statusCode;
}

internal static class ProviderHttp
{
    internal const string ClientName = "SpacebarExternalIntegrations";

    // Do not surface provider bodies, tokens, credential-bearing request URIs, or HTTP error messages.
    internal static async Task<JsonElement> ReadAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new ProviderResponseException(response.StatusCode);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return json.RootElement.Clone();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ProviderResponseException();
        }
    }

    internal static JsonElement Field(this JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value) ? value : throw new ProviderResponseException();

    internal static JsonElement FirstItem(this JsonElement items) =>
        items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0 ? items[0] : throw new ProviderResponseException();

    internal static string Text(this JsonElement obj, string property, int maxLength = 32768)
    {
        var value = obj.Field(property);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text || text.Length > maxLength)
            throw new ProviderResponseException();
        return text;
    }

    internal static string Identifier(this JsonElement obj, string property)
    {
        var value = obj.Field(property);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var id)) return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return obj.Text(property, 255);
    }
}
