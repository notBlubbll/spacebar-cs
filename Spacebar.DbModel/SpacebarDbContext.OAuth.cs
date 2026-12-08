using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server.Data;

public partial class SpacebarDbContext
{
    public DbSet<OAuth2Authorization> OAuth2Authorizations => Set<OAuth2Authorization>();
    public DbSet<OAuth2Token> OAuth2Tokens => Set<OAuth2Token>();
    public DbSet<OAuth2AuthorizationCode> OAuth2AuthorizationCodes => Set<OAuth2AuthorizationCode>();
    public DbSet<OAuth2RefreshToken> OAuth2RefreshTokens => Set<OAuth2RefreshToken>();

    partial void OnModelCreatingOAuth(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OAuth2Authorization>().HasKey(x => x.Id);
        modelBuilder.Entity<OAuth2Authorization>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<OAuth2Authorization>().HasIndex(x => new { x.UserId, x.ApplicationId }).IsUnique();
        modelBuilder.Entity<OAuth2Token>().HasKey(x => x.Id);
        modelBuilder.Entity<OAuth2Token>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<OAuth2Token>().Property(x => x.AccessTokenHash).HasColumnType("varchar(43)");
        modelBuilder.Entity<OAuth2Token>().Property(x => x.RefreshTokenHash).HasColumnType("varchar(43)");
        modelBuilder.Entity<OAuth2Token>().Property(x => x.CodeHash).HasColumnType("varchar(43)");
        modelBuilder.Entity<OAuth2Token>().HasIndex(x => x.AccessTokenHash).IsUnique();
        modelBuilder.Entity<OAuth2Token>().HasIndex(x => x.RefreshTokenHash).IsUnique().HasFilter("[refresh_token_hash] IS NOT NULL");
        modelBuilder.Entity<OAuth2Token>().HasIndex(x => x.CodeHash).IsUnique().HasFilter("[code_hash] IS NOT NULL");
        modelBuilder.Entity<OAuth2AuthorizationCode>().HasKey(x => x.CodeHash);
        modelBuilder.Entity<OAuth2AuthorizationCode>().Property(x => x.CodeHash).HasColumnType("varchar(43)");
        modelBuilder.Entity<OAuth2AuthorizationCode>().Property(x => x.CodeChallenge).HasColumnType("varchar(128)");
        modelBuilder.Entity<OAuth2RefreshToken>().HasKey(x => x.TokenHash);
        modelBuilder.Entity<OAuth2RefreshToken>().Property(x => x.TokenHash).HasColumnType("varchar(43)");
    }
}
