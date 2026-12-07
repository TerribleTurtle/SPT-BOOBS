using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;

namespace BOOBS.Tests.Fixtures;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class GitCommitFactAttribute : FactAttribute
{
    public GitCommitFactAttribute(string commitSha = TestRepoHelper.LegacyBaselineCommit)
    {
        if (!TestRepoHelper.HasGitCommit(commitSha))
        {
            Skip = $"Git commit '{commitSha}' is not available in this checkout (shallow clone or source archive without full git history).";
        }
    }
}

public static class TestRepoHelper
{
    public const string LegacyBaselineCommit = "0c60c75";

    private static readonly ConcurrentDictionary<string, bool> CommitAvailabilityCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> FallbackIncludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".github",
        "BOOBS",
        "BOOBS.Tests",
        "data",
        "docs",
        "schemas"
    };

    private static readonly HashSet<string> FallbackSkippedBuildDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        "TestResults"
    };

    private static readonly HashSet<string> FallbackIncludedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitattributes",
        ".gitignore",
        "CHANGELOG.md",
        "CONTRIBUTING.md",
        "Directory.Build.props",
        "LICENSE.txt",
        "README.md",
        "config.jsonc",
        "mod.watch.jsonc",
        "release.ps1"
    };

    public static string RepoRoot { get; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    public static bool HasGitCommit(string commitSha) =>
        CommitAvailabilityCache.GetOrAdd(commitSha, static sha =>
        {
            try
            {
                ProcessStartInfo psi = CreateGitStartInfo(RepoRoot);
                psi.ArgumentList.Add("cat-file");
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add($"{sha}^{{commit}}");

                using Process? proc = Process.Start(psi);
                if (proc == null)
                {
                    return false;
                }

                _ = proc.StandardOutput.ReadToEnd();
                _ = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                return proc.ExitCode == 0;
            }
            catch (Win32Exception)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        });

    public static string GitShow(string commitSha, string repoRelativePath)
    {
        ProcessStartInfo psi = CreateGitStartInfo(RepoRoot);
        psi.ArgumentList.Add("show");
        psi.ArgumentList.Add($"{commitSha}:{repoRelativePath}");

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git show {commitSha}:{repoRelativePath} failed ({proc.ExitCode}): {stderr}");
        }

        return stdout;
    }

    public static IReadOnlyList<string> QueryRepoTextCandidates(string repoRoot)
    {
        string gitMarker = Path.Combine(repoRoot, ".git");
        bool hasGitCheckout = Directory.Exists(gitMarker) || File.Exists(gitMarker);
        if (hasGitCheckout)
        {
            return QueryGitTextCandidatesOrThrow(repoRoot);
        }

        // Source-archive / non-git fallback: enumerate repo text files excluding build/tool/local-only outputs.
        SortedSet<string> fallbackPaths = new(StringComparer.Ordinal);
        EnumerateFallbackFiles(repoRoot, repoRoot, fallbackPaths);
        return [.. fallbackPaths];
    }

    private static IReadOnlyList<string> QueryGitTextCandidatesOrThrow(string repoRoot)
    {
        ProcessStartInfo psi = CreateGitStartInfo(repoRoot);
        psi.ArgumentList.Add("ls-files");
        psi.ArgumentList.Add("--cached");
        psi.ArgumentList.Add("--others");
        psi.ArgumentList.Add("--exclude-standard");
        psi.ArgumentList.Add("-z");

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git ls-files.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git ls-files failed ({proc.ExitCode}): {stderr}");
        }

        SortedSet<string> sorted = new(StringComparer.Ordinal);
        foreach (string entry in stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            sorted.Add(entry.Replace('\\', '/'));
        }

        return [.. sorted];
    }

    private static void EnumerateFallbackFiles(string repoRoot, string currentDir, SortedSet<string> output)
    {
        bool isRoot = string.Equals(currentDir, repoRoot, StringComparison.OrdinalIgnoreCase);
        foreach (string filePath in Directory.EnumerateFiles(currentDir))
        {
            string fileName = Path.GetFileName(filePath);
            if (isRoot && !FallbackIncludedRootFiles.Contains(fileName))
            {
                continue;
            }

            string rel = Path.GetRelativePath(repoRoot, filePath).Replace('\\', '/');
            output.Add(rel);
        }

        foreach (string subDir in Directory.EnumerateDirectories(currentDir))
        {
            string dirName = Path.GetFileName(subDir);
            if (isRoot ? !FallbackIncludedDirs.Contains(dirName) : FallbackSkippedBuildDirs.Contains(dirName))
            {
                continue;
            }

            EnumerateFallbackFiles(repoRoot, subDir, output);
        }
    }

    private static ProcessStartInfo CreateGitStartInfo(string repoRoot)
    {
        ProcessStartInfo psi = new("git")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(repoRoot);
        return psi;
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"boobs_test_{Guid.NewGuid():N}");

    public TempDir()
    {
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}

public sealed record LegacyAmmoBoxRecord(string BoxId, string BoxType, string BulletId, int BulletCount);
public sealed record LegacyBoxTypesRoot(List<LegacyBoxTypeRecord> Types);
public sealed record LegacyBoxTypeRecord(string Type, string BundlePath, int SizeH, int SizeV);

public sealed record LegacyTiersRoot(
    [property: JsonPropertyName("Categories")] List<LegacyTierCategory> Categories);

public sealed record LegacyTierCategory(
    [property: JsonPropertyName("Name")] string Name,
    [property: JsonPropertyName("Type")] string Type,
    [property: JsonPropertyName("Tiers")] Dictionary<string, List<string>> Tiers);

public sealed record LegacyConfigRoot(
    [property: JsonPropertyName("SpawnpointItemBlacklist")] List<string> SpawnpointItemBlacklist,
    [property: JsonPropertyName("GlobalSpawnChanceMultiplier")] double GlobalSpawnChanceMultiplier,
    [property: JsonPropertyName("CaliberWeightMultipliers")] Dictionary<string, double> CaliberWeightMultipliers,
    [property: JsonPropertyName("CategoryWeightMultipliers")] List<LegacyCategoryWeight> CategoryWeightMultipliers);

public sealed record LegacyCategoryWeight(
    [property: JsonPropertyName("Type")] string Type,
    [property: JsonPropertyName("Multipliers")] Dictionary<string, double> Multipliers);
