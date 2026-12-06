// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/cdn/routes/_spacebar/cdn/v1/avatars/#user_id/rehash.ts.
// Renames every stored avatar of a user to the content identifier of its own bytes and repoints the
// message, user and webhook rows that referenced the old name. OPERATOR only; file storage only (as upstream).
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class CdnAvatarMaintenance
{
    /// <summary>Recomputes the avatar identifiers of one user (upstream: POST /_spacebar/cdn/v1/avatars/:user_id/rehash).</summary>
    public static void MapCdnAvatarMaintenance(this WebApplication app)
    {
        var store = new MediaStore(app.Configuration, app.Environment.ContentRootPath);
        app.Lifetime.ApplicationStopped.Register(store.Shutdown);
        // Same provider rule MediaStore applies: anything other than an explicit "s3" is the filesystem backend.
        bool fileSystem = app.Configuration["STORAGE_PROVIDER"] is not "s3";
        app.MapPost("/_spacebar/cdn/v1/avatars/{userId}/rehash", async (HttpContext ctx, string userId) => {
            if (!MediaStore.Id(userId)) return Results.Text("No such user", statusCode: 404);
            // Enumerating a folder only exists on a filesystem backend; upstream answers the same way for S3.
            if (!fileSystem) return Results.Text("S3 storage isn't currently supported by this endpoint", statusCode: 500);
            string[] names;
            try { names = Directory.GetFiles(store.PathFor($"avatars/{userId}")).Select(Path.GetFileName).OfType<string>().OrderBy(n => n, StringComparer.Ordinal).ToArray(); }
            catch (DirectoryNotFoundException) { return Results.Text("No such user", statusCode: 404); }
            catch (IOException) { return Results.Text("No such user", statusCode: 404); }
            if (names.Length == 0) return Results.Text("No such user", statusCode: 404);

            long user = long.Parse(userId, System.Globalization.CultureInfo.InvariantCulture);
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.StartAsync(ctx.RequestAborted);
            await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted);
            foreach (var name in names)
            {
                if (!MediaStore.Safe(name)) continue;
                await ctx.Response.WriteAsync($"Found dirEnt: {name}...", ctx.RequestAborted);
                var file = await store.OpenAsync($"avatars/{userId}/{name}", false, ctx.RequestAborted);
                if (file == null) { await ctx.Response.WriteAsync("\n", ctx.RequestAborted); continue; }
                byte[] bytes;
                try { bytes = await MediaStore.ReadBounded(file, int.MaxValue, ctx.RequestAborted); }
                finally { await file.DisposeAsync(); }
                var info = MediaContent.Detect(bytes);
                string hash = CdnImageVariants.Hash(bytes, info.Mime);
                await ctx.Response.WriteAsync($" Read file, correct hash: {hash}, type: {info.Mime}...", ctx.RequestAborted);
                if (name == hash) { await ctx.Response.WriteAsync("\n", ctx.RequestAborted); continue; }

                // Repoint references (messages, then the user, then a webhook owned by that id) before renaming.
                await using (var messages = MediaAttachments.Command(db, "UPDATE dbo.messages SET avatar=@new WHERE author_id=@user AND avatar=@old", null, ("new", hash), ("user", user), ("old", name)))
                    await messages.ExecuteNonQueryAsync(ctx.RequestAborted);
                await using (var account = MediaAttachments.Command(db, "UPDATE dbo.users SET avatar=@new WHERE id=@user AND avatar=@old", null, ("new", hash), ("user", user), ("old", name)))
                    await account.ExecuteNonQueryAsync(ctx.RequestAborted);
                await using (var webhook = MediaAttachments.Command(db, "UPDATE dbo.webhooks SET avatar=@new WHERE id=@user AND avatar=@old", null, ("new", hash), ("user", user), ("old", name)))
                    await webhook.ExecuteNonQueryAsync(ctx.RequestAborted);

                await ctx.Response.WriteAsync(" Moving file...", ctx.RequestAborted);
                // Move through the store (copy, then delete) so both backends keep their path checks.
                if (await store.CloneAsync($"avatars/{userId}/{name}", $"avatars/{userId}/{hash}", ctx.RequestAborted))
                    await store.DeleteAsync($"avatars/{userId}/{name}", ctx.RequestAborted);
                await ctx.Response.WriteAsync("\n", ctx.RequestAborted);
            }
            await ctx.Response.CompleteAsync();
            return Results.Empty;
        }).AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator)).AddEndpointFilter(MediaEndpoints.ErrorResult);
    }
}
