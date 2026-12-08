using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 has NO "PrivateCalls" SQL table: ring state lives
// in-process only (src/database/voice/PrivateCalls.ts: `const rings = new Map<string, Map<string,
// NodeJS.Timeout>>()`), keyed off an active dbo.messages row of type CALL (Message.call JSON column,
// which this native port's Message entity does not model). Porting that exactly would require adding a
// `call` column to dbo.messages (Message.cs, outside this slice's owned files) plus full call-message
// lifecycle hooked into the voice-state join/leave path (GatewayVoice.cs, also outside this slice).
// Mirrors dbo.private_calls (Database/0015_calls_search.sql) instead: one row per DM/group-DM channel
// that has ever rung, persisting just the ring timeout map so it survives a process restart and works
// the same from both the REST ring/stop-ringing endpoints and the CALL_CONNECT gateway opcode. "Active
// call" for CALL_CONNECT's CALL_CREATE gate is approximated by "someone is currently connected to this
// channel's voice state" (dbo.voice_states), which is when upstream's call message would exist.
[Table("private_calls", Schema = "dbo")]
public class PrivateCall
{
    // Named Id (not ChannelId) so EF Core's default key convention finds it on its own: until the
    // parent wires OnModelCreatingCalls into SpacebarDbContext.OnModelCreating (see
    // SpacebarDbContext.Calls.cs), nothing explicitly configures this entity's key, and an
    // unconventionally-named key property would throw a model-validation error on the FIRST use of
    // SpacebarDbContext anywhere in the app -- not just for this entity's own callers.
    [Column("channel_id")]
    public long Id { get; set; }

    [Column("region")]
    public string Region { get; set; } = "spacebar";

    // JSON object: { "<user_id>": "<ring timeout, ISO 8601 UTC>" }. Entries past their timeout are
    // lazily dropped by Chat/Calls.cs on every read/mutate instead of a Node-style setTimeout sweep.
    [Column("ringing")]
    public string Ringing { get; set; } = "{}";

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
