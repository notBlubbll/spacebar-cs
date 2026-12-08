using System.Globalization;
using System.Text.Json;
using Spacebar.Server;
using Spacebar.Server.Data.Entities;

int passed = 0;
var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
JsonElement Body(object data) => JsonSerializer.SerializeToElement(data);
GuildScheduledEvent Event() => new() { ScheduledStartTime = now.AddDays(1), EntityType = 3, Name = "Fixture", EntityMetadata = "{\"location\":\"Venue\"}", ScheduledEndTime = now.AddDays(1).AddHours(1) };
void Check(bool value, string label) { if (!value) throw new Exception(label); passed++; }
void Reject(Action action, string label) { try { action(); } catch (GuildError) { passed++; return; } throw new Exception("Expected rejection: " + label); }

foreach (int from in Enumerable.Range(1, 4))
foreach (int to in Enumerable.Range(1, 4))
{
    bool allowed = from == 1 && to is 1 or 2 or 4 || from == 2 && to is 2 or 3;
    if (allowed) Check(ScheduledEventsValidation.Status(from, Body(new { status = to })) == to, $"status {from}->{to}");
    else Reject(() => ScheduledEventsValidation.Status(from, Body(new { status = to })), $"status {from}->{to}");
}
Reject(() => ScheduledEventsValidation.Apply(new(), Body(new { name = "missing" }), true, now), "required fields");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { name = "  " }), false, now), "blank name");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { scheduled_end_time = now }), false, now), "end-before-start");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { scheduled_start_time = now.AddDays(-1) }), false, now), "past start");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { privacy_level = 1 }), false, now), "privacy");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { entity_type = 9 }), false, now), "entity type");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { recurrence_rule = new { frequency = 3, interval = 0 } }), false, now), "zero interval");
Reject(() => ScheduledEventsValidation.Apply(Event(), Body(new { entity_metadata = new { location = "  " } }), false, now), "blank location");
var external = Event();
ScheduledEventsValidation.Apply(external, Body(new { channel_id = "42" }), false, now);
Check(external.ChannelId == null, "external event strips channel");
var voice = Event();
ScheduledEventsValidation.Apply(voice, Body(new { entity_type = 2, channel_id = "42" }), false, now);
Check(voice.ChannelId == 42 && voice.EntityMetadata == null, "voice strips external metadata");
Check(ScheduledEventsValidation.Time(Body("2026-12-01T12:30:00+02:00"), "time") == new DateTime(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc), "UTC normalization");

var recurring = Event();
recurring.RecurrenceRule = "{\"frequency\":3,\"interval\":1}";
Check(ScheduledEventsValidation.Next(recurring, now) == now.AddDays(2), "daily recurrence");
recurring.Exceptions = JsonSerializer.Serialize(new[] { new GuildScheduledEventException { OriginalScheduledStartTime = now.AddDays(2), IsCanceled = true } }, ScheduledEventsValidation.JsonOptions);
Check(ScheduledEventsValidation.Next(recurring, now) == now.AddDays(3), "skip canceled occurrence");
recurring.RecurrenceRule = "{\"frequency\":2,\"interval\":2}";
Check(ScheduledEventsValidation.Next(recurring, now) == now.AddDays(15), "fortnightly recurrence");
recurring.RecurrenceRule = "{\"frequency\":1,\"interval\":1}";
recurring.ScheduledStartTime = new DateTime(2027, 1, 31, 12, 0, 0, DateTimeKind.Utc);
Check(ScheduledEventsValidation.Next(recurring, now) == new DateTime(2027, 3, 31, 12, 0, 0, DateTimeKind.Utc), "monthly skips missing day");
recurring.ScheduledStartTime = new DateTime(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc);
recurring.RecurrenceRule = "{\"frequency\":0,\"interval\":1}";
Check(ScheduledEventsValidation.Next(recurring, now) == new DateTime(2029, 3, 1, 12, 0, 0, DateTimeKind.Utc), "JS leap-year rollover");
recurring.RecurrenceRule = "{\"frequency\":1,\"by_n_weekday\":[{\"n\":2,\"day\":0}]}";
recurring.ScheduledStartTime = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
Check(ScheduledEventsValidation.Next(recurring, now) == new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc), "second Monday");
recurring.RecurrenceRule = "{\"frequency\":3,\"end\":\"2026-11-10T12:00:00Z\"}";
Check(ScheduledEventsValidation.Next(recurring, now) == null, "bounded rule end");
recurring.ScheduledStartTime = now.AddDays(-1500);
recurring.RecurrenceRule = "{\"frequency\":3}";
Check(ScheduledEventsValidation.Next(recurring, now) == null, "bounded catch-up never returns past occurrence");
Console.WriteLine($"PASS: {passed} pure scheduled-event validation/recurrence checks (isolated project; no host build/DB).");

// Narrow adapters for the host's scalar parser/error types. Production validator
// and entity sources above are linked unchanged; no ASP.NET/SQL/EF dependencies.
namespace Spacebar.Server
{
    internal sealed class GuildError(int status, int code, string message) : Exception(message);
    internal static class GuildInput
    {
        internal static string String(JsonElement value, string field, int min, int max) => value.ValueKind == JsonValueKind.String && value.GetString() is string text && text.Length >= min && text.Length <= max ? text : throw new GuildError(400, 50035, field);
        internal static int Number(JsonElement value, string field, int min, int max) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number >= min && number <= max ? number : throw new GuildError(400, 50035, field);
        internal static bool Bool(JsonElement value, string field) => value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new GuildError(400, 50035, field) };
        internal static long Id(JsonElement value, string field) => value.ValueKind is JsonValueKind.String or JsonValueKind.Number && long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : throw new GuildError(400, 50035, field);
    }
}
