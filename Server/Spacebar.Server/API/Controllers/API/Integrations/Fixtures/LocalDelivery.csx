// The fixture compiles the production SpacebarEvents local queue but does not attach a replication transport.
// These two unused boundary types keep a test of owner-only local delivery independent of the remote gateway.
using System.Text.Json;

namespace Spacebar.Server;

internal sealed record NativePublication(string Scope, long User, string? Session, string Name, JsonElement Data);
internal sealed class RemoteAccess;
