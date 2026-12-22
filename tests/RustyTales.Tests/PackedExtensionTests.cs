namespace RustyTales.Tests;

/// <summary>An extension packed without its TypeScript still says what it offers (rusty-goldbox #11939).</summary>
public sealed class PackedExtensionTests
{
    [Fact]
    public void Packed_extensions_describe_themselves_without_their_typescript()
    {
        using TempModules scratch = new();
        string fixture = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "packed-powder");
        string modules = Path.Combine(fixture, "modules");
        string fuse = Path.Combine(modules, "powder-fuse-0.1.0.rpak");

        (int behaviorsCode, string behaviors) = CampaignTests.Run(scratch, "module", "inspect", fuse, "behaviors", "--modules", modules);
        Assert.Equal(0, behaviorsCode);
        Assert.Contains("powder-fuse:timed_explosive (owners: board_object)", behaviors, StringComparison.Ordinal);
        Assert.Contains("readonly fuse_ms: number", behaviors, StringComparison.Ordinal);

        (int exportsCode, string exports) = CampaignTests.Run(scratch, "module", "inspect", fuse, "exports", "--modules", modules);
        Assert.Equal(0, exportsCode);
        Assert.Contains("query  powder-fuse:detonations", exports, StringComparison.Ordinal);
        Assert.Contains("event  powder-fuse:detonated", exports, StringComparison.Ordinal);

        // An exported action of a TypeScript-free pack reads as its author saw it.
        (int alarmCode, string alarm) = CampaignTests.Run(scratch, "module", "inspect", Path.Combine(modules, "powder-alarm-0.1.0.rpak"), "exports", "--modules", modules);
        Assert.Equal(0, alarmCode);
        Assert.Equal(File.ReadAllText(Path.Combine(fixture, "powder-alarm-exports.txt")).ReplaceLineEndings("\n"), alarm.ReplaceLineEndings("\n"));

        // A campaign author sees what it may attach from the scoped schema too.
        (int schemaCode, string schema) = CampaignTests.Run(scratch, "schema", "--module", Path.Combine(modules, "mines-0.1.0.rpak"), "--modules", modules);
        Assert.Equal(0, schemaCode);
        Assert.Contains("behaviors    powder-fuse:timed_explosive {", schema, StringComparison.Ordinal);
        Assert.Contains("exports      query powder-fuse:detonations, event powder-fuse:detonated", schema, StringComparison.Ordinal);
    }
}
