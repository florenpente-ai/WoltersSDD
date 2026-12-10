using System.Security.Cryptography;
using System.Text;
using FiscalDataPlatform.Application.Gold;
using Xunit;

namespace FiscalDataPlatform.UnitTests;

public sealed class GoldManifestTests
{
    private static readonly string First = new('a', 64);
    private static readonly string Second = new('b', 64);

    [Fact]
    public void Identity_pins_scope_versions_and_manifest_encoding()
    {
        var reversed = new[] { Second, First };
        var manifest = GoldManifest.Create("v1", "v1", reversed);
        reversed[0] = First;

        Assert.Equal(new[] { First, Second }, manifest.IngestionIds);
        Assert.Equal(Hash($"gold-snapshot\nv1\nv1\n{First}\n{Second}\n"), manifest.SnapshotId);
        Assert.Equal(manifest.SnapshotId, GoldManifest.Create("v1", "v1", [First, Second]).SnapshotId);
        Assert.NotEqual(manifest.SnapshotId, GoldManifest.Create("v1", "v1", [First]).SnapshotId);
    }

    [Fact]
    public void Invalid_unsupported_and_excessive_commands_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v1", "v1", []));
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v1", "v1", ["../test"]));
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v1", "v1", [null]));
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v1", "v1", [First, First]));
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v1", "v1", [First.ToUpperInvariant()]));
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v2", "v1", [First]));
        Assert.Throws<ArgumentException>(() => GoldManifest.Create("v1", "v2", [First]));
        Assert.Throws<GoldLimitExceededException>(() =>
            GoldManifest.Create("v1", "v1", Enumerable.Repeat(First, GoldManifest.MaxSources + 1).ToArray()));
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
