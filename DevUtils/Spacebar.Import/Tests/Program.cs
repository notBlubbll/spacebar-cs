using Spacebar.Import;
using Microsoft.Data.SqlClient;

try
{
    if (args.Length is not (2 or 3) || args[1] is not ("march" or "april" or "current")) throw new ArgumentException("Usage: Smoke FIXTURE.sql march/april/current [NEW_REFERENCE.catalog]");
    string mode = args[1];
    using var fixture = new Scratch(); fixture.StartPostgres(); fixture.Query(File.ReadAllText(args[0])).Count();
    if (args.Length == 3)
    {
        using var output = new StreamWriter(new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.None));
        output.NewLine = "\n"; foreach (string line in fixture.Query(Catalog.Query)) output.WriteLine(line);
        return;
    }
    // Real pinned tables, with values chosen to detect accidental folding, trimming, parsing, or float/JS integer conversion.
    AccountFixture.Seed(fixture, mode == "current");
    fixture.Query("""
    INSERT INTO public.config (key,value) VALUES ('Hash','"$2b$10$AbCdEf"'),('hash','"𐐷 Café\tA\\b  "');
    INSERT INTO public.badges (id,description,icon) VALUES ('910000000000000011','test','Icon');
    SELECT setval('migrations_id_seq', 701, true);
    """).Count();
    if (mode == "current") fixture.Query("""
    INSERT INTO public.report_menus (id,type,variant,"isCurrent",content)
        VALUES (9223372036854775799,7,'a',false,'{"id":9223372036854775799,"nul":null,"items":[]}');
    INSERT INTO public.security_settings (id,encryption_permission_mask,current_algorithm,allowed_algorithms)
        VALUES (17,1,'NONE',ARRAY['Ab,c','"',NULL,'','𐐷']);
    INSERT INTO public.attachments (id,filename,size,clip_created_at,duration_secs)
        VALUES (19,'𐐷.txt',5,'2026-04-01 01:02:03.456789+09:00',0.12345678901234567);
    INSERT INTO public.sticker_packs (id,name,cover_sticker_id) VALUES (21,'pack','separate TEXT / Cover');
    INSERT INTO public.stickers (id,name,pack_id,type,format_type) VALUES (22,'sticker',21,1,1);
    UPDATE public.sticker_packs SET "coverStickerId"=22 WHERE id=21;
    """).Count();
    string dump = Path.Combine(fixture.Root, "fixture.dump"), bak = Path.Combine(fixture.Root, "out.bak"); fixture.Dump(dump);
    void MustRefuse(Action action, string message)
    {
        try { action(); } catch (Exception e) when (e.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Expected rejection: " + e.Message); return; }
        throw new Exception("Missing expected refusal: " + message);
    }
    if (mode != "current") MustRefuse(() => Spacebar.Import.Program.Import(dump, bak, false), "--upgrade-legacy");
    Spacebar.Import.Program.Import(dump, bak, mode != "current");
    MustRefuse(() => Spacebar.Import.Program.Import(dump, bak, false), "Will not overwrite");
    if (!File.Exists(bak)) throw new Exception("Missing backup");
    using (var db = fixture.NewSqlDatabase())
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "RESTORE DATABASE [RoundTrip] FROM DISK=@bak WITH MOVE N'Spacebar' TO @mdf, MOVE N'Spacebar_log' TO @ldf, CHECKSUM";
        cmd.Parameters.AddWithValue("@bak", bak); cmd.Parameters.AddWithValue("@mdf", Path.Combine(fixture.Root, "roundtrip.mdf")); cmd.Parameters.AddWithValue("@ldf", Path.Combine(fixture.Root, "roundtrip.ldf"));
        cmd.ExecuteNonQuery(); db.ChangeDatabase("RoundTrip");
        AccountFixture.Verify(db);
        cmd.CommandText = "SELECT NEXT VALUE FOR dbo.migrations_id_seq";
        int next = (int)cmd.ExecuteScalar()!;
        int expected = 702 + (mode == "march" ? 39 : mode == "april" ? 34 : 0);
        if (next != expected) throw new Exception($"Source sequence state not restored: {next} != {expected}");
        cmd.CommandText = "SELECT value FROM dbo.config WHERE [key]=N'Hash'";
        if ((string?)cmd.ExecuteScalar() != "\"$2b$10$AbCdEf\"") throw new Exception("Opaque text changed");
        if (mode == "current")
        {
            cmd.CommandText = """
            SELECT COUNT(*) FROM dbo.attachments a CROSS JOIN dbo.sticker_packs p JOIN dbo.stickers s ON s.pack_id=p.id AND p.cover_sticker_fk_id=s.id
            WHERE a.clip_created_at=CAST('2026-03-31T16:02:03.456789' AS datetime2(6)) AND p.cover_sticker_id=N'separate TEXT / Cover'
            """;
            if ((int)cmd.ExecuteScalar()! != 1) throw new Exception("Restored cycle or UTC microseconds changed");
        }
    }
    string invalidDump = Path.Combine(fixture.Root, "invalid.dump"), rejected = Path.Combine(fixture.Root, "rejected.bak");
    if (mode == "current") fixture.Query("UPDATE security_settings SET allowed_algorithms='[0:1]={a,b}'::varchar[];").Count();
    else fixture.Query("INSERT INTO attachments (id, filename, size, url, proxy_url) VALUES ('1','file',12,'https://example.invalid/a','https://example.invalid/b');").Count();
    fixture.Dump(invalidDump);
    MustRefuse(() => Spacebar.Import.Program.Import(invalidDump, rejected, mode != "current"), mode == "current" ? "security_settings.allowed_algorithms" : "attachments.url: would be dropped");
    if (File.Exists(rejected)) throw new Exception("Failed import published a partial backup");
    Console.WriteLine("PASS: " + mode);
}
catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
