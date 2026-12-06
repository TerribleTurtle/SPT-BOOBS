#Requires -Version 7.0
<#
.SYNOPSIS
    Validates, builds, and packages BOOBS into a Forge-compliant local .zip archive.
.DESCRIPTION
    Local packaging only (never pushes or publishes to GitHub or Forge):
    1. Validates config.jsonc and data/ammo_catalog.jsonc against Draft 2020-12 JSON Schemas.
    2. Verifies SemVer, Forge Mod::GUID_REGEX, sp-mod.com URL, and README banner version parity.
    3. Runs Release tests (unless -SkipTests is passed) and performs a clean Release build.
    4. Verifies compiled BOOBS.dll PE version metadata and the exact 6-file SPT_Runtime staging allowlist.
    5. Produces and re-verifies a deterministic POSIX-path BOOBS-<Version>.zip archive.
#>
param(
    [switch]$SkipTests,
    [string]$OutputDir
)
$ErrorActionPreference = "Stop"

$repoRoot = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($repoRoot)) {
    $repoRoot = (Get-Location).ProviderPath
}

$csprojPath = [System.IO.Path]::Combine($repoRoot, "BOOBS", "BOOBS.csproj")
$testCsprojPath = [System.IO.Path]::Combine($repoRoot, "BOOBS.Tests", "BOOBS.Tests.csproj")
$constantsPath = [System.IO.Path]::Combine($repoRoot, "BOOBS", "Core", "BoobsConstants.cs")
$pluginPath = [System.IO.Path]::Combine($repoRoot, "BOOBS", "BoobsPlugin.cs")
$readmePath = [System.IO.Path]::Combine($repoRoot, "README.md")
$changelogPath = [System.IO.Path]::Combine($repoRoot, "CHANGELOG.md")
$distRootPath = [System.IO.Path]::Combine($repoRoot, "dist")
$distModPath = [System.IO.Path]::Combine($distRootPath, "SPT_Runtime", "user", "mods", "BOOBS")
$configJsoncPath = [System.IO.Path]::Combine($repoRoot, "config.jsonc")
$catalogJsoncPath = [System.IO.Path]::Combine($repoRoot, "data", "ammo_catalog.jsonc")
$configSchemaPath = [System.IO.Path]::Combine($repoRoot, "schemas", "config.schema.json")
$catalogSchemaPath = [System.IO.Path]::Combine($repoRoot, "schemas", "ammo_catalog.schema.json")

$semverPattern = '^(\d+\.\d+\.\d+)(?:-[0-9A-Za-z.-]+)?$'
$forgeGuidPattern = '^[a-z0-9-]+(\.[a-z0-9-]+)*$'

function ConvertFrom-JsoncToPureJson {
    param([Parameter(Mandatory = $true)][string]$FilePath)

    $opts = [System.Text.Json.JsonDocumentOptions]::new()
    $opts.CommentHandling = [System.Text.Json.JsonCommentHandling]::Skip
    $opts.AllowTrailingCommas = $true

    $raw = [System.IO.File]::ReadAllText($FilePath, [System.Text.Encoding]::UTF8)
    $doc = [System.Text.Json.JsonDocument]::Parse($raw, $opts)
    try {
        $ms = [System.IO.MemoryStream]::new()
        $writer = [System.Text.Json.Utf8JsonWriter]::new($ms)
        try {
            $doc.WriteTo($writer)
            $writer.Flush()
            return [System.Text.Encoding]::UTF8.GetString($ms.ToArray())
        } finally {
            $writer.Dispose()
            $ms.Dispose()
        }
    } finally {
        $doc.Dispose()
    }
}

Write-Host "1/6 Validating config.jsonc and data/ammo_catalog.jsonc against Draft 2020-12 JSON Schemas..."
foreach ($pair in @(
    @{ Jsonc = $configJsoncPath; Schema = $configSchemaPath; Label = "config.jsonc" },
    @{ Jsonc = $catalogJsoncPath; Schema = $catalogSchemaPath; Label = "data/ammo_catalog.jsonc" }
)) {
    if (-not (Test-Path -LiteralPath $pair.Jsonc)) {
        throw "Required data file not found: $($pair.Jsonc)"
    }
    if (-not (Test-Path -LiteralPath $pair.Schema)) {
        throw "Required schema file not found: $($pair.Schema)"
    }
    $schemaRaw = [System.IO.File]::ReadAllText($pair.Schema, [System.Text.Encoding]::UTF8)
    if ($schemaRaw -match '\(\?[imsx-]+\)') {
        throw "Non-ECMA-262 inline regex flag found in '$($pair.Schema)'; use standard ECMA-262 character classes."
    }
    $schemaDoc = [System.Text.Json.JsonDocument]::Parse($schemaRaw)
    try {
        $idProp = [System.Text.Json.JsonElement]::new()
        $schemaId = if ($schemaDoc.RootElement.TryGetProperty('$id', [ref]$idProp) -and $idProp.ValueKind -eq [System.Text.Json.JsonValueKind]::String) {
            $idProp.GetString()
        } else {
            ""
        }
        $expectedSchemaLeaf = [System.IO.Path]::GetFileName($pair.Schema)
        $expectedIdPattern = "^https://raw\.githubusercontent\.com/[^/]+/[^/]+/main/schemas/$([regex]::Escape($expectedSchemaLeaf))$"
        if ($schemaId -notmatch $expectedIdPattern) {
            throw "Schema '$($pair.Schema)' `$id '$schemaId' must target the 'main' branch ('.../main/schemas/$expectedSchemaLeaf') with zero temporary feature-branch URLs."
        }
    } finally {
        $schemaDoc.Dispose()
    }
    $pureJson = ConvertFrom-JsoncToPureJson -FilePath $pair.Jsonc
    if (-not (Test-Json -Json $pureJson -SchemaFile $pair.Schema)) {
        throw "JSON Schema validation failed for '$($pair.Label)' against '$($pair.Schema)'."
    }
}

Write-Host "2/6 Verifying version, Forge ModGuid, URL, and README parity..."
[xml]$project = Get-Content -LiteralPath $csprojPath -Raw -Encoding UTF8
$versionNode = $project.SelectSingleNode("/Project/PropertyGroup/Version")
$version = if ($null -ne $versionNode) { $versionNode.InnerText.Trim() } else { "" }
if ($version -notmatch $semverPattern) {
    throw "BOOBS.csproj <Version> '$version' is not valid SemVer (expected X.Y.Z or X.Y.Z-prerelease)."
}
$coreVersion = $matches[1]

$constantsSource = [System.IO.File]::ReadAllText($constantsPath, [System.Text.Encoding]::UTF8)
if ($constantsSource -notmatch 'public const string ModVersion\s*=\s*"([^"]+)"') {
    throw "Could not parse BoobsConstants.ModVersion in '$constantsPath'."
}
$constVersion = $matches[1].Trim()
if ($constVersion -ne $version) {
    throw "Version mismatch: BOOBS.csproj <Version> is '$version', whereas BoobsConstants.ModVersion is '$constVersion'."
}

if ($constantsSource -notmatch 'public const string ModGuid\s*=\s*"([^"]+)"') {
    throw "Could not parse BoobsConstants.ModGuid in '$constantsPath'."
}
$modGuid = $matches[1].Trim()
if ($modGuid -cnotmatch $forgeGuidPattern) {
    throw "BoobsConstants.ModGuid '$modGuid' fails Forge Mod::GUID_REGEX ('$forgeGuidPattern')."
}

if ($constantsSource -notmatch 'public const string ModUrl\s*=\s*"([^"]+)"') {
    throw "Could not parse BoobsConstants.ModUrl in '$constantsPath'."
}
$modUrl = $matches[1].Trim()
if (-not $modUrl.StartsWith("https://sp-mod.com/", [System.StringComparison]::Ordinal)) {
    throw "BoobsConstants.ModUrl '$modUrl' must target https://sp-mod.com/."
}

$pluginSource = [System.IO.File]::ReadAllText($pluginPath, [System.Text.Encoding]::UTF8)
if ($pluginSource -notmatch 'SemanticVersioning\.Version\s+Version\s*\{[^}]*\}\s*=\s*new\(\s*BoobsConstants\.ModVersion\s*\)') {
    throw "ModMetadata.Version in '$pluginPath' must initialize directly from BoobsConstants.ModVersion for Forge static IL scanning."
}

if (-not (Test-Path -LiteralPath $readmePath)) {
    throw "Required README.md not found at '$readmePath'."
}
$readmeText = [System.IO.File]::ReadAllText($readmePath, [System.Text.Encoding]::UTF8)
$bannerMatches = [regex]::Matches($readmeText, '\[BOOBS\] Ready v(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)')
if ($bannerMatches.Count -eq 0) {
    throw "README.md does not reference '[BOOBS] Ready v$version'."
}
foreach ($m in $bannerMatches) {
    if ($m.Groups[1].Value -ne $version) {
        throw "README.md references stale startup banner '$($m.Value)' (expected '[BOOBS] Ready v$version')."
    }
}

if (-not (Test-Path -LiteralPath $changelogPath)) {
    throw "Required CHANGELOG.md not found at '$changelogPath'."
}
$changelogText = [System.IO.File]::ReadAllText($changelogPath, [System.Text.Encoding]::UTF8)
if ($changelogText -notmatch "(?m)^## \[$([regex]::Escape($version))\](?:\s|$)") {
    throw "CHANGELOG.md does not contain a matching '## [$version]' release heading."
}

if (-not $SkipTests) {
    Write-Host "3/6 Running Release test suite..."
    & dotnet @("test", $testCsprojPath, "-c", "Release")
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet test failed with exit code $LASTEXITCODE"
    }
} else {
    Write-Host "3/6 Skipping tests (-SkipTests set)."
}

Write-Host "4/6 Building clean Release staging tree for BOOBS v$version..."
if (Test-Path -LiteralPath $distRootPath) {
    Remove-Item -LiteralPath $distRootPath -Recurse -Force
}
& dotnet @("build", $csprojPath, "-c", "Release", "--no-incremental")
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path -LiteralPath $distModPath)) {
    throw "Expected build output directory '$distModPath' was not created."
}

$expectedEntries = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
@(
    "SPT_Runtime/user/mods/BOOBS/BOOBS.dll",
    "SPT_Runtime/user/mods/BOOBS/LICENSE.txt",
    "SPT_Runtime/user/mods/BOOBS/config.jsonc",
    "SPT_Runtime/user/mods/BOOBS/data/ammo_catalog.jsonc",
    "SPT_Runtime/user/mods/BOOBS/schemas/config.schema.json",
    "SPT_Runtime/user/mods/BOOBS/schemas/ammo_catalog.schema.json"
) | ForEach-Object { [void]$expectedEntries.Add($_) }

Write-Host "5/6 Verifying 6-file Forge ServerModLocationCheck allowlist and compiled DLL PE metadata..."
$distRootFull = [System.IO.Path]::GetFullPath($distRootPath)
$stagePrefix = $distRootFull.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
$stagedFiles = @(Get-ChildItem -LiteralPath $distRootFull -File -Recurse | Sort-Object FullName)

$forbiddenFiles = @($stagedFiles | Where-Object {
    $_.Name -like "*.pdb" -or
    $_.Name -like "*.deps.json" -or
    $_.Name -like "*.cs"
})
if ($forbiddenFiles.Count -gt 0) {
    $badList = ($forbiddenFiles | ForEach-Object { $_.FullName }) -join ", "
    throw "Forbidden debug/dependency/source files staged in dist: $badList"
}

$seenEntries = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$entryPairs = @()
foreach ($file in $stagedFiles) {
    if (-not $file.FullName.StartsWith($stagePrefix, [System.StringComparison]::Ordinal)) {
        throw "Staged file '$($file.FullName)' is outside '$stagePrefix'."
    }
    $relPosix = $file.FullName.Substring($stagePrefix.Length).Replace('\', '/')
    if (-not $expectedEntries.Contains($relPosix)) {
        throw "Unexpected file staged in dist: '$relPosix'"
    }
    [void]$seenEntries.Add($relPosix)
    $entryPairs += [PSCustomObject]@{
        FullName  = $file.FullName
        EntryName = $relPosix
    }
}
if ($seenEntries.Count -ne $expectedEntries.Count) {
    $missing = @($expectedEntries | Where-Object { -not $seenEntries.Contains($_) }) -join ", "
    throw "Incomplete staging tree in dist; missing required files: $missing"
}

$builtDllPath = [System.IO.Path]::Combine($distModPath, "BOOBS.dll")
$builtAsmVersion = [System.Reflection.AssemblyName]::GetAssemblyName($builtDllPath).Version
if ($null -eq $builtAsmVersion -or "$($builtAsmVersion.Major).$($builtAsmVersion.Minor).$($builtAsmVersion.Build)" -ne $coreVersion) {
    throw "Built DLL AssemblyVersion '$builtAsmVersion' does not match project version '$version'."
}
$builtFileVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($builtDllPath)
$builtFileCore = "$($builtFileVer.FileMajorPart).$($builtFileVer.FileMinorPart).$($builtFileVer.FileBuildPart)"
if ($builtFileCore -ne $coreVersion) {
    throw "Built DLL FileVersion '$($builtFileVer.FileVersion)' does not match project version '$version'."
}
$builtProductVer = if ($null -ne $builtFileVer.ProductVersion) { $builtFileVer.ProductVersion.Trim() } else { "" }
if ($builtProductVer -ne $version -and -not $builtProductVer.StartsWith("$version+", [System.StringComparison]::Ordinal)) {
    throw "Built DLL ProductVersion '$builtProductVer' does not match project version '$version'."
}

$resolvedOutputDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $repoRoot
} else {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
}
if (-not (Test-Path -LiteralPath $resolvedOutputDir)) {
    [void](New-Item -ItemType Directory -Path $resolvedOutputDir -Force)
}

$zipName = "BOOBS-$version.zip"
$resolvedZipPath = [System.IO.Path]::Combine($resolvedOutputDir, $zipName)
if (Test-Path -LiteralPath $resolvedZipPath) {
    Remove-Item -LiteralPath $resolvedZipPath -Force
}

Write-Host "6/6 Creating and verifying deterministic POSIX zip archive at $resolvedZipPath..."
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$deterministicZipEpoch = [System.DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [System.TimeSpan]::Zero)
$zipStream = [System.IO.File]::Open($resolvedZipPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
try {
    $archive = [System.IO.Compression.ZipArchive]::new($zipStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        foreach ($pair in $entryPairs) {
            $entry = $archive.CreateEntry($pair.EntryName, [System.IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $deterministicZipEpoch
            $srcStream = [System.IO.File]::OpenRead($pair.FullName)
            try {
                $dstStream = $entry.Open()
                try {
                    $srcStream.CopyTo($dstStream)
                } finally {
                    $dstStream.Dispose()
                }
            } finally {
                $srcStream.Dispose()
            }
        }
    } finally {
        $archive.Dispose()
    }
} finally {
    $zipStream.Dispose()
}

$verifyArchive = [System.IO.Compression.ZipFile]::OpenRead($resolvedZipPath)
try {
    if ($verifyArchive.Entries.Count -ne $expectedEntries.Count) {
        throw "Zip verification failed: expected $($expectedEntries.Count) entries, got $($verifyArchive.Entries.Count)."
    }
    $verifiedEntries = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($entry in $verifyArchive.Entries) {
        if ($entry.FullName.Contains('\')) {
            throw "Zip verification failed: backslash found in archive entry '$($entry.FullName)'."
        }
        if (-not $entry.FullName.StartsWith("SPT_Runtime/user/mods/BOOBS/", [System.StringComparison]::Ordinal)) {
            throw "Zip verification failed: entry '$($entry.FullName)' is outside 'SPT_Runtime/user/mods/BOOBS/'."
        }
        if (-not $expectedEntries.Contains($entry.FullName)) {
            throw "Zip verification failed: unexpected archive entry '$($entry.FullName)'."
        }
        [void]$verifiedEntries.Add($entry.FullName)
    }
    if ($verifiedEntries.Count -ne $expectedEntries.Count) {
        $missingZip = @($expectedEntries | Where-Object { -not $verifiedEntries.Contains($_) }) -join ", "
        throw "Zip verification failed: missing expected archive entries: $missingZip"
    }
} finally {
    $verifyArchive.Dispose()
}

Write-Host "Packaged and verified $resolvedZipPath ($($expectedEntries.Count) POSIX entries)."
