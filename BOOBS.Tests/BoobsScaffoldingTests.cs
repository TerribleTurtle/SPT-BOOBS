using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using BOOBS.Core;

namespace BOOBS.Tests;

public sealed partial class BoobsScaffoldingTests
{
    [Fact]
    public void ModMetadata_MatchesSpt41Baseline()
    {
        ModMetadata metadata = new();

        Assert.Equal(BoobsConstants.ModGuid, metadata.ModGuid);
        Assert.Equal("com.jehree.boobs", metadata.ModGuid);
        Assert.Matches(ForgeModGuidRegex(), metadata.ModGuid);
        Assert.Equal(BoobsConstants.ModName, metadata.Name);
        Assert.Equal("Jehree", metadata.Author);
        Assert.Equal("MIT", metadata.License);
        Assert.Equal("~4.1.0", metadata.SptVersion.ToString());
        Assert.NotNull(metadata.Url);
        Assert.StartsWith("https://sp-mod.com/", metadata.Url, StringComparison.Ordinal);
        Assert.Contains("TerribleTurtle", metadata.Contributors ?? []);

        Assembly modAssembly = typeof(ModMetadata).Assembly;
        Version? asmVersion = modAssembly.GetName().Version;
        Assert.NotNull(asmVersion);
        Assert.Equal(BoobsConstants.ModVersion, $"{asmVersion.Major}.{asmVersion.Minor}.{asmVersion.Build}");

        FileVersionInfo fileVersion = FileVersionInfo.GetVersionInfo(modAssembly.Location);
        Assert.Equal(
            BoobsConstants.ModVersion,
            $"{fileVersion.FileMajorPart}.{fileVersion.FileMinorPart}.{fileVersion.FileBuildPart}");
        string productVersion = fileVersion.ProductVersion?.Trim() ?? string.Empty;
        Assert.True(
            productVersion == BoobsConstants.ModVersion ||
            productVersion.StartsWith($"{BoobsConstants.ModVersion}+", StringComparison.Ordinal),
            $"Expected ProductVersion '{BoobsConstants.ModVersion}' (or '+sha'), got '{productVersion}'.");
    }

    [Fact]
    public void LegacyMongoMappings_PreserveUnique24HexIds()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        string catalogPath = Path.Combine(repoRoot, "data", "ammo_catalog.jsonc");
        Assert.True(File.Exists(catalogPath), $"Expected migrated catalog file at {catalogPath}");

        CuratedCatalog catalog = CuratedCatalogLoader.Load(repoRoot);
        Assert.NotNull(catalog);
        Assert.NotEmpty(catalog.AmmoBoxes);
        Assert.Equal(173, catalog.AmmoBoxes.Length);

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (CuratedAmmoBox box in catalog.AmmoBoxes)
        {
            string mongoId = box.BoxMongoId.ToString();
            Assert.Matches(MongoIdRegex(), mongoId);
            Assert.True(seen.Add(mongoId), $"Duplicate MongoID {mongoId} for key {box.Key}");
        }
    }

    [GeneratedRegex("^[0-9a-fA-F]{24}$")]
    private static partial Regex MongoIdRegex();

    [GeneratedRegex("^[a-z0-9-]+(\\.[a-z0-9-]+)*$")]
    private static partial Regex ForgeModGuidRegex();
}
