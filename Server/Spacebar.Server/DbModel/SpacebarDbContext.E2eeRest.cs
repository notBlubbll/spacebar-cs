using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

// E2EE REST remainder coverage for SpacebarDbContext: per-message encrypted
// backup keys from Database/0014_e2ee_rest.sql (POST
// /users/@me/e2ee/backup/keys(+/query)). GET/PUT /channels/:id/e2ee and POST
// /e2ee/soundmoji reuse existing tables (dbo.channels.e2ee_enabled_at from
// 0004, dbo.soundboard_sounds from 0006) and need no new DbSets here.
public partial class SpacebarDbContext
{
    public DbSet<E2eeMessageBackupKey> E2eeMessageBackupKeys => Set<E2eeMessageBackupKey>();

    partial void OnModelCreatingE2eeRest(ModelBuilder modelBuilder)
    {
        // Genuine composite PK (user_id, message_id): neither column is an
        // identity/sequence, so both must be ValueGeneratedNever.
        modelBuilder.Entity<E2eeMessageBackupKey>().HasKey(k => new { k.UserId, k.MessageId });
        modelBuilder.Entity<E2eeMessageBackupKey>().Property(k => k.UserId).ValueGeneratedNever();
        modelBuilder.Entity<E2eeMessageBackupKey>().Property(k => k.MessageId).ValueGeneratedNever();
    }
}
