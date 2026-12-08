using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private sealed class ChatPolicy(IConfiguration configuration, Dictionary<string,string> values)
    {
        public static async Task<ChatPolicy> Load(Request r)
        {
            // The LIKE prefixes and the IN list are a fixed whitelist, so this is one plain read of
            // dbo.config on the request's own connection. NULL values are dropped, matching the SQL.
            List<(string Key, string? Value)> entries;
            await using (var ef = EfChatReads.Bound(r.Db))
                entries = await ef.ConfigEntries.AsNoTracking()
                    .Where(c => c.Value != null && (
                        EF.Functions.Like(c.Key, "limits[_]message[_]%")
                        || EF.Functions.Like(c.Key, "limits[_]absoluteRate[_]sendMessage[_]%")
                        || c.Key == "limits_channel_maxPins" || c.Key == "limits_channel_maxWebhooks"
                        || c.Key == "limits_channel_maxGroupDmRecipients" || c.Key == "limits_channel_maxStaffGroupDmRecipients"
                        || EF.Functions.Like(c.Key, "security[_]cdn%")
                        || c.Key == "cdn_endpointPublic" || c.Key == "cdn_maxAttachmentSize"
                        || c.Key == "components_actionRowLimit" || c.Key == "components_mediaGalleryLimit"))
                    .Select(c => new ValueTuple<string, string?>(c.Key, c.Value)).ToListAsync(r.Ct);
            var settings = entries.Select(x => (key: x.Key, value: JsonSerializer.Deserialize<JsonElement>(x.Value!).ToString()));
            return new(r.Services.GetRequiredService<IConfiguration>(), settings.ToDictionary(x => x.key,x => x.value));
        }
        private string? Get(string key) => configuration["Spacebar:" + key.Replace('_',':')] ?? values.GetValueOrDefault(key);
        public int Number(string key, int fallback) => Get(key) is string s ? int.Parse(s,CultureInfo.InvariantCulture) : fallback;
        public bool Flag(string key, bool fallback) => Get(key) is string s ? bool.Parse(s) : fallback;
        public string Endpoint(Request r) => (configuration["Spacebar:CdnUrl"] ?? Get("cdn_endpointPublic") ?? r.Services.GetRequiredService<InstanceSettings>().Cdn).TrimEnd('/');

        // Counterpart of CdnPolicy.CanReadAttachment. The REST caller's IP/UA must never sign another user's gateway event.
        public string Sign(string url, HttpContext http)
        {
            if (!Flag("security_cdnSignUrls",false)) return url;
            var key = Get("security_cdnSignatureKey");
            if (string.IsNullOrEmpty(key)) throw new ChatError(503,0,"CDN signing key is not configured");
            var duration = Get("security_cdnSignatureDuration") ?? "24h";
            var parsed = Regex.Match(duration,@"^\s*(\d+(?:\.\d+)?)\s*(ms|milliseconds?|s|seconds?|m|minutes?|h|hours?|d|days?|w|weeks?)?\s*$",RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            if (!parsed.Success) throw new ChatError(503,0,"Invalid CDN signature duration");
            var unit = parsed.Groups[2].Value.ToLowerInvariant();
            var factor = unit switch { "" or "ms" or "millisecond" or "milliseconds" => 1, _ when unit.StartsWith('s') => 1000,
                _ when unit.StartsWith('m') => 60000, _ when unit.StartsWith('h') => 3600000, _ when unit.StartsWith('d') => 86400000, _ => 604800000 };
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var issued = now.ToString("x",CultureInfo.InvariantCulture);
            var expires = checked(now + (long)(double.Parse(parsed.Groups[1].Value,CultureInfo.InvariantCulture)*factor)).ToString("x",CultureInfo.InvariantCulture);
            var data = new Uri(url).AbsolutePath + issued + expires;
            if (Flag("security_cdnSignatureIncludeIp",true)) data += http.Connection.RemoteIpAddress;
            if (Flag("security_cdnSignatureIncludeUserAgent",true)) data += http.Request.Headers.UserAgent;
            var hash = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),Encoding.UTF8.GetBytes(data)));
            return $"{url}?ex={expires}&is={issued}&hm={hash}";
        }
    }
}
