using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BOOBS.Core;
using BOOBS.Tests.Fixtures;

namespace BOOBS.Tests;

public sealed partial class BoobsScaffoldingTests
{
    [Fact]
    public void ModMetadata_MatchesSpt50Baseline()
    {
        ModMetadata metadata = new();

        Assert.Equal(BoobsConstants.ModGuid, metadata.ModGuid);
        Assert.Equal("com.jehree.boobs", metadata.ModGuid);
        Assert.Matches(ForgeModGuidRegex(), metadata.ModGuid);
        Assert.Equal(BoobsConstants.ModName, metadata.Name);
        Assert.Equal("Jehree", metadata.Author);
        Assert.Equal("MIT", metadata.License);
        Assert.Equal("~5.0.0", metadata.SptVersion.ToString());
        Assert.NotNull(metadata.Url);
        Assert.StartsWith("https://sp-mod.com/", metadata.Url, StringComparison.Ordinal);
        Assert.Contains("TerribleTurtle", metadata.Contributors ?? []);

        Assert.Equal(BoobsConstants.ModVersion, metadata.Version.ToString());

        string coreVersion = BoobsConstants.ModVersion.Split('-', 2)[0];
        Assembly modAssembly = typeof(ModMetadata).Assembly;
        Version? asmVersion = modAssembly.GetName().Version;
        Assert.NotNull(asmVersion);
        Assert.Equal(coreVersion, $"{asmVersion.Major}.{asmVersion.Minor}.{asmVersion.Build}");

        FileVersionInfo fileVersion = FileVersionInfo.GetVersionInfo(modAssembly.Location);
        Assert.Equal(
            coreVersion,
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
        string repoRoot = TestRepoHelper.RepoRoot;
        string catalogPath = Path.Combine(repoRoot, "data", "ammo_catalog.jsonc");
        Assert.True(File.Exists(catalogPath), $"Expected migrated catalog file at {catalogPath}");

        CuratedCatalog catalog = CuratedCatalogLoader.Load(repoRoot);
        Assert.NotNull(catalog);
        Assert.NotEmpty(catalog.AmmoBoxes);
        Assert.Equal(186, catalog.AmmoBoxes.Length);

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (CuratedAmmoBox box in catalog.AmmoBoxes)
        {
            string mongoId = box.BoxMongoId.ToString();
            Assert.Matches(MongoIdRegex(), mongoId);
            Assert.True(seen.Add(mongoId), $"Duplicate MongoID {mongoId} for key {box.Key}");
        }
    }

    [Fact]
    public void TrackedTextFiles_AndGitAttributes_EnforcePureLfLineEndings()
    {
        string repoRoot = TestRepoHelper.RepoRoot;
        string gitAttributesPath = Path.Combine(repoRoot, ".gitattributes");
        Assert.True(File.Exists(gitAttributesPath), $"Expected repo-root .gitattributes at {gitAttributesPath}");

        string gitAttributesText = File.ReadAllText(gitAttributesPath, Encoding.UTF8);
        Assert.DoesNotContain("\r", gitAttributesText, StringComparison.Ordinal);
        Assert.Contains("eol=lf", gitAttributesText, StringComparison.Ordinal);

        IReadOnlyList<string> candidateRelativePaths = TestRepoHelper.QueryRepoTextCandidates(repoRoot);
        Assert.Contains(".gitattributes", candidateRelativePaths);
        Assert.Contains(".github/ISSUE_TEMPLATE/bug_report.yml", candidateRelativePaths);
        Assert.Contains(".github/pull_request_template.md", candidateRelativePaths);
        Assert.Contains(".github/dependabot.yml", candidateRelativePaths);
        Assert.Contains(".github/release.yml", candidateRelativePaths);
        Assert.Contains("data/ammo_catalog.jsonc", candidateRelativePaths);
        Assert.Contains("docs/how-it-works.md", candidateRelativePaths);
        Assert.Contains("config.jsonc", candidateRelativePaths);
        Assert.Contains("README.md", candidateRelativePaths);
        Assert.Contains("CHANGELOG.md", candidateRelativePaths);
        Assert.Contains("CONTRIBUTING.md", candidateRelativePaths);
        Assert.Contains("release.ps1", candidateRelativePaths);

        List<string> crlfOffenders = [];
        foreach (string relPath in candidateRelativePaths)
        {
            string fullPath = Path.Combine(repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath) || IsBinaryExtension(fullPath))
            {
                continue;
            }

            byte[] bytes = File.ReadAllBytes(fullPath);
            if (Array.IndexOf(bytes, (byte)'\r') >= 0)
            {
                crlfOffenders.Add(relPath);
            }
        }

        Assert.True(
            crlfOffenders.Count == 0,
            $"Expected pure LF line endings across all tracked text files, but found CR (0x0D) in: [{string.Join(", ", crlfOffenders)}]");

        string embeddedConfig = ConfigLoader.ReadEmbeddedDefaultConfig();
        Assert.DoesNotContain("\r", embeddedConfig, StringComparison.Ordinal);

        string embeddedCatalog = ConfigLoader.ReadEmbeddedText(BoobsConstants.EmbeddedDefaultCatalogResourceName);
        Assert.DoesNotContain("\r", embeddedCatalog, StringComparison.Ordinal);
    }

    [Fact]
    public void CuratedCatalogLoader_PreservesExactTokenAndModelParityAcrossLfCrlfAndEmbedded()
    {
        string repoRoot = TestRepoHelper.RepoRoot;
        string catalogPath = Path.Combine(repoRoot, "data", "ammo_catalog.jsonc");
        string lfCatalogText = File.ReadAllText(catalogPath, Encoding.UTF8);
        Assert.DoesNotContain("\r", lfCatalogText, StringComparison.Ordinal);
        Assert.True(lfCatalogText.EndsWith('\n'), "Expected data/ammo_catalog.jsonc to end with a trailing LF.");

        int lfCount = lfCatalogText.Count(static ch => ch == '\n');
        Assert.True(
            lfCount >= 200,
            $"Expected multi-line formatted data/ammo_catalog.jsonc (at least 200 LF line breaks), got {lfCount}.");

        string crlfCatalogText = lfCatalogText.Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.Contains("\r\n", crlfCatalogText, StringComparison.Ordinal);
        Assert.Equal(lfCatalogText.Length + lfCount, crlfCatalogText.Length);
        string embeddedCatalogText = ConfigLoader.ReadEmbeddedText(BoobsConstants.EmbeddedDefaultCatalogResourceName);
        Assert.Equal(lfCatalogText, embeddedCatalogText);

        IReadOnlyList<string> lfTokens = ReadCanonicalJsonTokenStream(lfCatalogText);
        IReadOnlyList<string> crlfTokens = ReadCanonicalJsonTokenStream(crlfCatalogText);
        IReadOnlyList<string> embeddedTokens = ReadCanonicalJsonTokenStream(embeddedCatalogText);
        Assert.NotEmpty(lfTokens);
        Assert.Equal(lfTokens, crlfTokens);
        Assert.Equal(lfTokens, embeddedTokens);

        List<string> diskWarnings = [];
        List<string> embeddedWarnings = [];
        List<string> lfWarnings = [];
        List<string> crlfWarnings = [];

        CuratedCatalog diskCatalog = CuratedCatalogLoader.Load(repoRoot, diskWarnings.Add);
        CuratedCatalog embeddedCatalog = CuratedCatalogLoader.LoadEmbeddedDefault(embeddedWarnings.Add);
        CuratedCatalog lfParsed = CuratedCatalogLoader.ParseAndValidate(lfCatalogText, "lf-catalog", lfWarnings.Add);
        CuratedCatalog crlfParsed = CuratedCatalogLoader.ParseAndValidate(crlfCatalogText, "crlf-catalog", crlfWarnings.Add);

        Assert.Empty(diskWarnings);
        Assert.Empty(embeddedWarnings);
        Assert.Empty(lfWarnings);
        Assert.Empty(crlfWarnings);

        AssertCatalogParity(diskCatalog, embeddedCatalog);
        AssertCatalogParity(diskCatalog, lfParsed);
        AssertCatalogParity(diskCatalog, crlfParsed);
    }

    [Fact]
    public void QueryRepoTextCandidates_NonGitFallback_IncludesDocsContributingAndGithubFiles()
    {
        using TempDir archiveRepo = new();
        Directory.CreateDirectory(Path.Combine(archiveRepo.Path, ".github", "ISSUE_TEMPLATE"));
        Directory.CreateDirectory(Path.Combine(archiveRepo.Path, "docs"));
        Directory.CreateDirectory(Path.Combine(archiveRepo.Path, "BOOBS", "bin", "Debug"));
        Directory.CreateDirectory(Path.Combine(archiveRepo.Path, "tools"));

        File.WriteAllText(Path.Combine(archiveRepo.Path, "README.md"), "# README\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(archiveRepo.Path, "CONTRIBUTING.md"), "# CONTRIBUTING\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(archiveRepo.Path, "docs", "how-it-works.md"), "# How It Works\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(archiveRepo.Path, ".github", "ISSUE_TEMPLATE", "bug_report.yml"), "name: Bug Report\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(archiveRepo.Path, "config.user.jsonc"), "{}\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(archiveRepo.Path, "BOOBS", "bin", "Debug", "ignored.txt"), "build\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(archiveRepo.Path, "tools", "local.txt"), "local\n", new UTF8Encoding(false));

        IReadOnlyList<string> candidates = TestRepoHelper.QueryRepoTextCandidates(archiveRepo.Path);
        Assert.Contains("README.md", candidates);
        Assert.Contains("CONTRIBUTING.md", candidates);
        Assert.Contains("docs/how-it-works.md", candidates);
        Assert.Contains(".github/ISSUE_TEMPLATE/bug_report.yml", candidates);
        Assert.DoesNotContain("config.user.jsonc", candidates);
        Assert.DoesNotContain("BOOBS/bin/Debug/ignored.txt", candidates);
        Assert.DoesNotContain("tools/local.txt", candidates);
    }

    private static bool IsBinaryExtension(string fullPath)
    {
        string ext = Path.GetExtension(fullPath);
        return ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bundle", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> ReadCanonicalJsonTokenStream(string jsoncText)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(jsoncText);
        JsonReaderOptions options = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        Utf8JsonReader reader = new(utf8, options);
        List<string> tokens = [];
        while (reader.Read())
        {
            string tokenDesc = reader.TokenType switch
            {
                JsonTokenType.PropertyName => $"Prop:{reader.GetString()}",
                JsonTokenType.String => $"Str:{reader.GetString()}",
                JsonTokenType.Number => $"Num:{reader.GetDouble().ToString("R", CultureInfo.InvariantCulture)}",
                JsonTokenType.True => "Bool:true",
                JsonTokenType.False => "Bool:false",
                JsonTokenType.Null => "Null",
                _ => reader.TokenType.ToString()
            };
            tokens.Add(tokenDesc);
        }

        return tokens;
    }

    private static void AssertCatalogParity(CuratedCatalog expected, CuratedCatalog actual)
    {
        Assert.Equal(expected.CatalogVersion, actual.CatalogVersion);
        Assert.Equal(186, actual.AmmoBoxes.Length);
        Assert.Equal(32, actual.LooseItems.Length);
        Assert.Equal(expected.AmmoBoxes.AsSpan().ToArray(), actual.AmmoBoxes.AsSpan().ToArray());
        Assert.Equal(expected.LooseItems.AsSpan().ToArray(), actual.LooseItems.AsSpan().ToArray());
        Assert.Equal(
            expected.BoxTypes.OrderBy(static kv => kv.Key, StringComparer.Ordinal).ToArray(),
            actual.BoxTypes.OrderBy(static kv => kv.Key, StringComparer.Ordinal).ToArray());
        Assert.Equal(
            expected.CaliberAliases.OrderBy(static kv => kv.Key, StringComparer.Ordinal).ToArray(),
            actual.CaliberAliases.OrderBy(static kv => kv.Key, StringComparer.Ordinal).ToArray());
    }

    [GeneratedRegex("^[0-9a-fA-F]{24}$")]
    private static partial Regex MongoIdRegex();

    [GeneratedRegex("^[a-z0-9-]+(\\.[a-z0-9-]+)*$")]
    private static partial Regex ForgeModGuidRegex();
}
