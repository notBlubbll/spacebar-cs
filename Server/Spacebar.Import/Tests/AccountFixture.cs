using Microsoft.Data.SqlClient;
using Spacebar.Import;

internal static class AccountFixture
{
    private const string PasswordHash = "$2b$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy";

    internal static void Seed(Scratch scratch, bool current)
    {
        string fingerprints = current ? "ARRAY['Aa','bb']" : "'Aa,bb'";
        string badges = current ? "ARRAY[910000000000000011::bigint]" : "'910000000000000011'";
        scratch.Query($$"""
            INSERT INTO public.users (id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,
                mfa_enabled,created_at,verified,disabled,deleted,email,flags,public_flags,purchased_flags,premium_usage_flags,
                rights,data,fingerprints,badge_ids)
            VALUES ('9223372036854775700','Café𐐷','0001',true,false,false,0,false,'has trailing spaces  ',false,true,
                false,'2026-01-02 03:04:05.123456',true,false,false,'MixedCase@example.invalid',0,0,0,0,
                9007199254740997,'{"hash":"{{PasswordHash}}","untouched":"XYz"}',{{fingerprints}},{{badges}});
            """).Count();
    }

    internal static void Verify(SqlConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT JSON_VALUE(data,'$.hash'), username, email, bio, rights, JSON_VALUE(fingerprints,'$[0]'), JSON_VALUE(badge_ids,'$[0]')
            FROM dbo.users WHERE id=9223372036854775700;
            """;
        using var row = cmd.ExecuteReader();
        if (!row.Read() || row.GetString(0) != PasswordHash || row.GetString(1) != "Café𐐷" ||
            row.GetString(2) != "MixedCase@example.invalid" || row.GetString(3) != "has trailing spaces  " ||
            row.GetInt64(4) != 9007199254740997L || row.GetString(5) != "Aa" || row.GetString(6) != "910000000000000011")
            throw new InvalidDataException("Restored account hash, casing, trailing spaces, rights, or array values changed.");
    }
}
