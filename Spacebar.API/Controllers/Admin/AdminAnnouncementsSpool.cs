// SPDX-License-Identifier: AGPL-3.0-or-later
// On-disk spool for announcement attachments (discord-oss e9d908f3
// src/api/util/utility/announcementDelivery.ts writeAnnouncementSpool/readAnnouncementSpool/
// removeAnnouncementSpool). Upstream seals the payload to the official account's E2EE identity;
// this port stores the already validated, metadata-stripped bytes under the instance media root
// and keeps a small manifest beside them, because its DM pipeline is not end-to-end encrypted.
//
// Layout: announcements/{announcementId}/{sha256}   one file per distinct content hash
//         announcements/{announcementId}/manifest.json
// The manifest is the source of truth for a spool's filenames, content types and sizes; it is
// written last, so a crash before it leaves the previous manifest (if any) authoritative.
using System.Security.Cryptography;
using System.Text.Json;

namespace Spacebar.Server;

internal sealed record AnnouncementSpoolFile(string Path, string Filename, string ContentType, int Size, int? Width, int? Height, string Hash);

internal static class AnnouncementSpool
{
    private const string Root = "announcements";

    internal sealed record Upload(string Field, string Filename, byte[] Bytes);

    private static string ManifestPath(long announcementId) => $"{Root}/{announcementId}/manifest.json";
    private static string FilePath(long announcementId, string hash) => $"{Root}/{announcementId}/{hash}";

    /// <summary>
    /// Validate, de-duplicate and write files, then the manifest. Returns [] (and writes nothing)
    /// when there are no files. Paths in `keep` are never removed if the write fails: they belong
    /// to the manifest that is still authoritative.
    /// </summary>
    internal static async Task<List<AnnouncementSpoolFile>> Write(MediaStore store, long announcementId, IReadOnlyList<Upload> uploads,
        IReadOnlyCollection<string>? keep, CancellationToken ct)
    {
        if (uploads.Count == 0) return [];
        var entries = new List<AnnouncementSpoolFile>();
        var written = new List<string>();
        try
        {
            foreach (var upload in uploads)
            {
                var filename = MediaStore.CleanName(upload.Filename);
                if (!MediaStore.Safe(filename)) throw AdminPublishing.Bad("Invalid attachment filename");
                var info = MediaContent.Detect(upload.Bytes);
                var clean = info.StripMetadata(upload.Bytes);
                var hash = Convert.ToHexStringLower(SHA256.HashData(clean));
                var path = FilePath(announcementId, hash);
                if (!entries.Any(entry => entry.Path == path))
                {
                    await store.Write(path, clean, ct);
                    written.Add(path);
                }
                entries.Add(new AnnouncementSpoolFile(path, filename, info.Mime, clean.Length, info.Width, info.Height, hash));
            }
            await SaveManifest(store, announcementId, entries, ct);
            return entries;
        }
        catch
        {
            foreach (var path in written.Distinct())
                if (keep is null || !keep.Contains(path))
                    await store.DeleteAsync(path, CancellationToken.None);
            throw;
        }
    }

    internal static async Task SaveManifest(MediaStore store, long announcementId, IReadOnlyList<AnnouncementSpoolFile> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            await store.DeleteAsync(ManifestPath(announcementId), ct);
            return;
        }
        await store.Write(ManifestPath(announcementId), JsonSerializer.SerializeToUtf8Bytes(entries), ct);
    }

    internal static async Task<List<AnnouncementSpoolFile>> Read(MediaStore store, long announcementId, CancellationToken ct)
    {
        await using var file = await store.OpenAsync(ManifestPath(announcementId), false, ct);
        if (file is null) return [];
        var bytes = await MediaStore.ReadBounded(file, 2 * 1024 * 1024, ct);
        return JsonSerializer.Deserialize<List<AnnouncementSpoolFile>>(bytes) ?? [];
    }

    /// <summary>The spool bytes of one entry, bounded by the announcement limit.</summary>
    internal static async Task<byte[]> ReadFile(MediaStore store, AnnouncementSpoolFile entry, int max, CancellationToken ct)
    {
        await using var file = await store.OpenAsync(entry.Path, false, ct) ?? throw new InvalidOperationException("Announcement attachment is missing");
        return await MediaStore.ReadBounded(file, max, ct);
    }

    /// <summary>Remove every spooled file and the manifest. Missing objects are ignored.</summary>
    internal static async Task Delete(MediaStore store, long announcementId, CancellationToken ct)
    {
        var entries = await Read(store, announcementId, ct);
        foreach (var path in entries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal))
            await store.DeleteAsync(path, ct);
        await store.DeleteAsync(ManifestPath(announcementId), ct);
    }

    /// <summary>Delete only the objects that the new manifest no longer references.</summary>
    internal static async Task DeleteUnreferenced(MediaStore store, IReadOnlyList<AnnouncementSpoolFile> oldEntries,
        IReadOnlyList<AnnouncementSpoolFile> newEntries, CancellationToken ct)
    {
        var keep = newEntries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var path in oldEntries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal))
            if (!keep.Contains(path))
                await store.DeleteAsync(path, ct);
    }
}
