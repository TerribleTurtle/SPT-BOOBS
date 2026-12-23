#Requires -Version 7.0
<#
.SYNOPSIS
    Bumps versions, validates, builds, packages, and optionally publishes BOOBS releases.
.DESCRIPTION
    Supports version bumping (-BumpVersion), local Forge-compliant packaging (-PackageOnly),
    and verified GitHub Release publishing (default, or with -ZipPath / -TagName / -Overwrite):
    1. Validates config.jsonc, config.user.schema.json (including DeepEquals parity with config.schema.json), and data/ammo_catalog.jsonc against Draft 2020-12 JSON Schemas.
    2. Verifies SemVer, Forge Mod::GUID_REGEX, sp-mod.com URL, ModMetadata.Version IL initializer, TagName, bug_report.yml mod-version placeholder, and README/CHANGELOG version + zip parity.
    3. When publishing, verifies a clean git working tree and that HEAD matches origin/main or a pushed tag on origin/main.
    4. Runs Release tests (unless -SkipTests or -ZipPath is passed, warning if SPT_DATA_PATH is unset) and performs a clean Release build.
    5. Verifies compiled BOOBS.dll PE version metadata and the exact 7-file SPT_Runtime staging allowlist.
    6. Produces and re-verifies an ordinally sorted deterministic POSIX-path BOOBS-<Version>.zip archive.
    7. When not -PackageOnly, publishes or updates the GitHub Release via gh CLI.
#>
param(
    [switch]$Overwrite,
    [switch]$PackageOnly,
    [string]$TagName,
    [string]$BumpVersion,
    [string]$ZipPath,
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
$bugReportTemplatePath = [System.IO.Path]::Combine($repoRoot, ".github", "ISSUE_TEMPLATE", "bug_report.yml")
$distRootPath = [System.IO.Path]::Combine($repoRoot, "dist")
$distModPath = [System.IO.Path]::Combine($distRootPath, "SPT_Runtime", "user", "mods", "BOOBS")
$configJsoncPath = [System.IO.Path]::Combine($repoRoot, "config.jsonc")
$catalogJsoncPath = [System.IO.Path]::Combine($repoRoot, "data", "ammo_catalog.jsonc")
$configSchemaPath = [System.IO.Path]::Combine($repoRoot, "schemas", "config.schema.json")
$userConfigSchemaPath = [System.IO.Path]::Combine($repoRoot, "schemas", "config.user.schema.json")
$catalogSchemaPath = [System.IO.Path]::Combine($repoRoot, "schemas", "ammo_catalog.schema.json")

$semverPattern = '^(\d+\.\d+\.\d+)(?:-[0-9A-Za-z.-]+)?$'
$forgeGuidPattern = '^[a-z0-9-]+(\.[a-z0-9-]+)*$'
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

function Update-VersionedFile {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][string]$Replacement,
        [Parameter(Mandatory = $true)][string]$Description,
        [int]$MinMatches = 1
    )

    if (-not (Test-Path -LiteralPath $FilePath)) {
        throw "Required versioned file not found: '$FilePath'"
    }

    $content = [System.IO.File]::ReadAllText($FilePath, [System.Text.Encoding]::UTF8)
    $matchCount = [regex]::Matches($content, $Pattern).Count
    if ($matchCount -lt $MinMatches) {
        throw "Failed to update $Description in '$FilePath': expected at least $MinMatches match(es), found $matchCount."
    }

    $updated = [regex]::Replace($content, $Pattern, $Replacement)
    [System.IO.File]::WriteAllText($FilePath, $updated, $utf8NoBom)
}

if (-not [string]::IsNullOrWhiteSpace($BumpVersion)) {
    if ($Overwrite -or $PackageOnly -or $SkipTests -or -not [string]::IsNullOrWhiteSpace($TagName) -or -not [string]::IsNullOrWhiteSpace($ZipPath) -or -not [string]::IsNullOrWhiteSpace($OutputDir)) {
        throw "-BumpVersion cannot be combined with -Overwrite, -PackageOnly, -TagName, -ZipPath, -SkipTests, or -OutputDir."
    }

    $newVersion = $BumpVersion.Trim()
    if ($newVersion.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Pass bare SemVer to -BumpVersion without a leading 'v' (e.g. '4.0.1', not '$newVersion')."
    }
    if ($newVersion -notmatch $semverPattern) {
        throw "Invalid SemVer '$newVersion' for -BumpVersion (expected X.Y.Z or X.Y.Z-prerelease, e.g. '4.0.1')."
    }

    if (-not (Test-Path -LiteralPath $changelogPath)) {
        throw "Required CHANGELOG.md not found at '$changelogPath'."
    }
    $existingChangelog = [System.IO.File]::ReadAllText($changelogPath, [System.Text.Encoding]::UTF8)
    $escapedNewVer = [regex]::Escape($newVersion)
    if ($existingChangelog -match "(?m)^## \[$escapedNewVer\](?:\s|$)") {
        throw "CHANGELOG.md already contains a section for '## [$newVersion]'. Refusing to duplicate release notes."
    }

    Write-Host "Bumping BOOBS version to $newVersion across all version-bearing files..."

    # 1. BOOBS.csproj (<Version> -> AssemblyVersion, FileVersion, InformationalVersion, zip name, CI tag match)
    Update-VersionedFile `
        -FilePath $csprojPath `
        -Pattern '(<Version>)[^<]+(</Version>)' `
        -Replacement "`${1}$newVersion`${2}" `
        -Description "<Version>"

    # 2. BoobsConstants.cs (ModVersion -> ModMetadata.Version IL for SPT Server, Forge static IL scan & console log)
    Update-VersionedFile `
        -FilePath $constantsPath `
        -Pattern '(public const string ModVersion\s*=\s*")[^"]+(";)' `
        -Replacement "`${1}$newVersion`${2}" `
        -Description "BoobsConstants.ModVersion"

    # 3. README.md (download archive name and startup console log examples)
    Update-VersionedFile `
        -FilePath $readmePath `
        -Pattern 'BOOBS-\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?\.zip' `
        -Replacement "BOOBS-$newVersion.zip" `
        -Description "README download archive filename"
    Update-VersionedFile `
        -FilePath $readmePath `
        -Pattern '\[BOOBS\] Ready v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?' `
        -Replacement "[BOOBS] Ready v$newVersion" `
        -Description "README console banner version" `
        -MinMatches 1

    # 4. Bug report issue template (mod-version placeholder only)
    Update-VersionedFile `
        -FilePath $bugReportTemplatePath `
        -Pattern '(?ms)(^\s*id:\s*mod-version\s*\r?\n(?:(?!^\s*-\s*type:).)*?^\s*placeholder:\s*")[^"]+(")' `
        -Replacement "`${1}$newVersion`${2}" `
        -Description "bug_report.yml mod-version placeholder"

    # 5. CHANGELOG.md (prepend a new, isolated section above previous releases)
    $eol = if ($existingChangelog.Contains("`r`n")) { "`r`n" } else { "`n" }
    $sectionHeaderRegex = [regex]::new('(?m)^## \[')
    $firstHeadingMatch = $sectionHeaderRegex.Match($existingChangelog)
    if (-not $firstHeadingMatch.Success) {
        throw "Could not find an existing '## [...]' release heading in '$changelogPath'."
    }
    $newSection = @(
        "## [$newVersion]"
        ""
        "> **SPT ``5.0.x`` (``.NET 10``) · Server-Only *(FIKA Host Only)* · Mid-Wipe Safe**"
        "> Extract ``BOOBS-$newVersion.zip`` into your SPT root folder so the mod sits at ``SPT_Runtime/user/mods/BOOBS/``."
        "> **On SPT ``4.1.x``?** Download [``v4.0.0``](https://github.com/TerribleTurtle/SPT-BOOBS/releases/tag/v4.0.0). **On SPT ``4.0``?** Stay on Jehree's [``v3.2.1``](https://sp-mod.com/mod/981/balanced-overhaul-of-bullet-spawns-boobs)."
        ""
        "### Changes"
        "<!-- TODO: Replace this line with accurate release notes for $newVersion before releasing -->"
        ""
        ""
    ) -join $eol
    $updatedChangelog = $existingChangelog.Substring(0, $firstHeadingMatch.Index) + $newSection + $existingChangelog.Substring($firstHeadingMatch.Index)
    [System.IO.File]::WriteAllText($changelogPath, $updatedChangelog, $utf8NoBom)

    Write-Host "Updated version to $newVersion in:"
    Write-Host "  - BOOBS/BOOBS.csproj (<Version>)"
    Write-Host "  - BOOBS/Core/BoobsConstants.cs (ModVersion / ModMetadata.Version)"
    Write-Host "  - README.md (download zip & Ready v$newVersion banner)"
    Write-Host "  - .github/ISSUE_TEMPLATE/bug_report.yml (mod-version placeholder)"
    Write-Host "  - CHANGELOG.md (prepended separate ## [$newVersion] section)"
    Write-Host ""
    Write-Host "Next steps:"
    Write-Host "  1. Fill in accurate release notes under '## [$newVersion]' in CHANGELOG.md (remove the TODO marker)."
    Write-Host "  2. Run '.\release.ps1 -PackageOnly' to validate schemas, version sync, tests, DLL metadata, and zip."
    Write-Host "  3. Commit on a release branch, squash-merge via PR to main, run 'git checkout main && git pull --ff-only', then publish via CI workflow_dispatch (on main), '.\release.ps1', or 'git tag $newVersion && git push origin $newVersion'."
    exit 0
}

if (-not [string]::IsNullOrWhiteSpace($ZipPath) -and ($PackageOnly -or $SkipTests -or -not [string]::IsNullOrWhiteSpace($OutputDir))) {
    throw "-ZipPath cannot be combined with -PackageOnly, -SkipTests, or -OutputDir."
}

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

Write-Host "Validating config.jsonc, config.user.schema.json, and data/ammo_catalog.jsonc against Draft 2020-12 JSON Schemas..."
foreach ($schemaFile in @($configSchemaPath, $userConfigSchemaPath, $catalogSchemaPath)) {
    if (-not (Test-Path -LiteralPath $schemaFile)) {
        throw "Required schema file not found: $schemaFile"
    }
    $schemaRaw = [System.IO.File]::ReadAllText($schemaFile, [System.Text.Encoding]::UTF8)
    if ($schemaRaw -match '\(\?[imsx-]+\)') {
        throw "Non-ECMA-262 inline regex flag found in '$schemaFile'; use standard ECMA-262 character classes."
    }
    $schemaDoc = [System.Text.Json.JsonDocument]::Parse($schemaRaw)
    try {
        if ($schemaDoc.RootElement.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) {
            throw "Schema '$schemaFile' must have a JSON object root (found $($schemaDoc.RootElement.ValueKind))."
        }
        $idProp = [System.Text.Json.JsonElement]::new()
        $schemaId = if ($schemaDoc.RootElement.TryGetProperty('$id', [ref]$idProp) -and $idProp.ValueKind -eq [System.Text.Json.JsonValueKind]::String) {
            $idProp.GetString()
        } else {
            ""
        }
        $expectedSchemaLeaf = [System.IO.Path]::GetFileName($schemaFile)
        $expectedIdPattern = "^https://raw\.githubusercontent\.com/[^/]+/[^/]+/main/schemas/$([regex]::Escape($expectedSchemaLeaf))$"
        if ($schemaId -notmatch $expectedIdPattern) {
            throw "Schema '$schemaFile' `$id '$schemaId' must target the 'main' branch ('.../main/schemas/$expectedSchemaLeaf') with zero temporary feature-branch URLs."
        }
        if ($schemaFile -eq $userConfigSchemaPath) {
            foreach ($refMatch in [regex]::Matches($schemaRaw, '"[$]ref"\s*:\s*"([^"]+)"')) {
                if (-not $refMatch.Groups[1].Value.StartsWith('#/$defs/', [System.StringComparison]::Ordinal)) {
                    throw "Schema '$schemaFile' must remain self-contained for offline Test-Json (disallowed cross-file `$ref '$($refMatch.Groups[1].Value)')."
                }
            }
        }
    } finally {
        $schemaDoc.Dispose()
    }
}

$cfgSchemaNode = [System.Text.Json.Nodes.JsonNode]::Parse([System.IO.File]::ReadAllText($configSchemaPath, [System.Text.Encoding]::UTF8))
$usrSchemaNode = [System.Text.Json.Nodes.JsonNode]::Parse([System.IO.File]::ReadAllText($userConfigSchemaPath, [System.Text.Encoding]::UTF8))
if (-not ($cfgSchemaNode -is [System.Text.Json.Nodes.JsonObject]) -or -not ($usrSchemaNode -is [System.Text.Json.Nodes.JsonObject])) {
    throw "Schema parity check failed: both '$configSchemaPath' and '$userConfigSchemaPath' must have JSON object roots."
}
$cfgPropsNode = $cfgSchemaNode['properties']
$usrPropsNode = $usrSchemaNode['properties']
if (-not ($cfgPropsNode -is [System.Text.Json.Nodes.JsonObject]) -or -not ($usrPropsNode -is [System.Text.Json.Nodes.JsonObject])) {
    throw "Schema parity check failed: both '$configSchemaPath' and '$userConfigSchemaPath' must define object 'properties'."
}
if (-not [System.Text.Json.Nodes.JsonNode]::DeepEquals($cfgPropsNode, $usrPropsNode)) {
    throw "Schema parity check failed: '$userConfigSchemaPath' properties drifted from '$configSchemaPath'."
}
$cfgDefsNode = $cfgSchemaNode['$defs']
$usrDefsNode = $usrSchemaNode['$defs']
if (-not ($cfgDefsNode -is [System.Text.Json.Nodes.JsonObject]) -or -not ($usrDefsNode -is [System.Text.Json.Nodes.JsonObject])) {
    throw "Schema parity check failed: both '$configSchemaPath' and '$userConfigSchemaPath' must define object '`$defs'."
}
if (-not [System.Text.Json.Nodes.JsonNode]::DeepEquals($cfgDefsNode, $usrDefsNode)) {
    throw "Schema parity check failed: '$userConfigSchemaPath' `$defs drifted from '$configSchemaPath'."
}

foreach ($pair in @(
    @{ Jsonc = $configJsoncPath; Schema = $configSchemaPath; Label = "config.jsonc" },
    @{ Jsonc = $configJsoncPath; Schema = $userConfigSchemaPath; Label = "config.jsonc (via config.user.schema.json)" },
    @{ Jsonc = $catalogJsoncPath; Schema = $catalogSchemaPath; Label = "data/ammo_catalog.jsonc" }
)) {
    if (-not (Test-Path -LiteralPath $pair.Jsonc)) {
        throw "Required data file not found: $($pair.Jsonc)"
    }
    $pureJson = ConvertFrom-JsoncToPureJson -FilePath $pair.Jsonc
    if (-not (Test-Json -Json $pureJson -SchemaFile $pair.Schema)) {
        throw "JSON Schema validation failed for '$($pair.Label)' against '$($pair.Schema)'."
    }
}
if (-not (Test-Json -Json '{"$schema":"./schemas/config.user.schema.json"}' -SchemaFile $userConfigSchemaPath)) {
    throw "JSON Schema validation failed for minimal partial config.user.jsonc overlay against '$userConfigSchemaPath'."
}

Write-Host "Verifying version, Forge ModGuid, URL, README, bug report template, and CHANGELOG parity..."
[xml]$project = Get-Content -LiteralPath $csprojPath -Raw -Encoding UTF8
$versionNode = $project.SelectSingleNode("/Project/PropertyGroup/Version")
$version = if ($null -ne $versionNode) { $versionNode.InnerText.Trim() } else { "" }
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Could not find <Version> in $csprojPath"
}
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
    throw "Version mismatch: BOOBS.csproj <Version> is '$version', whereas BoobsConstants.ModVersion is '$constVersion'. Run '.\release.ps1 -BumpVersion $version' to synchronize all version-bearing files."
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

$sptMinorLabel = ""
if ($constantsSource -match 'public const string SptVersionRange\s*=\s*"[^"]*?(\d+\.\d+)\.\d+[^"]*"') {
    $sptMinorLabel = "$($matches[1]).x"
}
$releaseTitle = if (-not [string]::IsNullOrWhiteSpace($sptMinorLabel)) {
    "v$version (SPT $sptMinorLabel)"
} else {
    "v$version"
}

$pluginSource = [System.IO.File]::ReadAllText($pluginPath, [System.Text.Encoding]::UTF8)
if ($pluginSource -notmatch 'SemanticVersioning\.Version\s+Version\s*\{[^}]*\}\s*=\s*new\(\s*BoobsConstants\.ModVersion\s*\)') {
    throw "ModMetadata.Version in '$pluginPath' must initialize directly from BoobsConstants.ModVersion for Forge static IL scanning."
}

$releaseTag = if ([string]::IsNullOrWhiteSpace($TagName)) { $version } else { $TagName.Trim() }
$normalizedTag = if ($releaseTag.StartsWith("v")) { $releaseTag.Substring(1) } else { $releaseTag }
if ($normalizedTag -ne $version) {
    throw "Release tag '$releaseTag' does not match project <Version> '$version'."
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

$readmeZipMatches = [regex]::Matches($readmeText, 'BOOBS-(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\.zip')
if ($readmeZipMatches.Count -eq 0) {
    throw "README.md does not reference 'BOOBS-$version.zip'."
}
foreach ($m in $readmeZipMatches) {
    if ($m.Groups[1].Value -ne $version) {
        throw "README.md references stale archive '$($m.Value)' (expected 'BOOBS-$version.zip')."
    }
}

if (Test-Path -LiteralPath $bugReportTemplatePath) {
    $bugReportText = [System.IO.File]::ReadAllText($bugReportTemplatePath, [System.Text.Encoding]::UTF8)
    $bugVerMatch = [regex]::Match($bugReportText, '(?ms)^\s*id:\s*mod-version\s*\r?\n(?:(?!^\s*-\s*type:).)*?^\s*placeholder:\s*"([^"]+)"')
    if (-not $bugVerMatch.Success) {
        throw "Could not parse mod-version placeholder in '$bugReportTemplatePath'."
    }
    if ($bugVerMatch.Groups[1].Value -ne $version) {
        throw "Bug report template mod-version placeholder is '$($bugVerMatch.Groups[1].Value)' (expected '$version')."
    }
}

if (-not (Test-Path -LiteralPath $changelogPath)) {
    throw "Required CHANGELOG.md not found at '$changelogPath'."
}
$changelogLines = Get-Content -LiteralPath $changelogPath -Encoding UTF8
$inVersion = $false
$matchedHeadingCount = 0
$changelogNotes = @()
foreach ($line in $changelogLines) {
    if ($line -match "^## \[([^\]]+)\]") {
        $matchedVersion = $matches[1].Trim()
        if ($matchedVersion -eq $version) {
            $matchedHeadingCount++
            if ($matchedHeadingCount -gt 1) {
                throw "CHANGELOG.md contains duplicate headings for '## [$version]'."
            }
            $inVersion = $true
            continue
        } elseif ($inVersion) {
            $inVersion = $false
        }
    }
    if ($inVersion) {
        $changelogNotes += $line
    }
}
$firstNoteIdx = 0
while ($firstNoteIdx -lt $changelogNotes.Count -and [string]::IsNullOrWhiteSpace($changelogNotes[$firstNoteIdx])) { $firstNoteIdx++ }
$lastNoteIdx = $changelogNotes.Count - 1
while ($lastNoteIdx -ge $firstNoteIdx -and [string]::IsNullOrWhiteSpace($changelogNotes[$lastNoteIdx])) { $lastNoteIdx-- }
$changelogNotes = if ($firstNoteIdx -le $lastNoteIdx) { $changelogNotes[$firstNoteIdx..$lastNoteIdx] } else { @() }
if ($matchedHeadingCount -eq 0 -or $changelogNotes.Count -eq 0) {
    throw "CHANGELOG.md does not contain non-empty release notes under heading '## [$version]'."
}
$changelogNotesText = $changelogNotes -join "`n"
if ($changelogNotesText -match '<!--\s*TODO\b') {
    throw "CHANGELOG.md section '## [$version]' still contains a TODO placeholder. Write accurate release notes for $version before packaging or releasing."
}
$changelogZipMatches = [regex]::Matches($changelogNotesText, 'BOOBS-(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\.zip')
if ($changelogZipMatches.Count -eq 0) {
    throw "CHANGELOG.md '## [$version]' section does not reference 'BOOBS-$version.zip'."
}
foreach ($m in $changelogZipMatches) {
    if ($m.Groups[1].Value -ne $version) {
        throw "CHANGELOG.md '## [$version]' section references stale archive '$($m.Value)' (expected 'BOOBS-$version.zip')."
    }
}

if (-not $PackageOnly) {
    Write-Host "Verifying clean git working tree and pushed HEAD against origin/main or tag '$releaseTag'..."
    $dirtyStatus = @(& git @("-C", $repoRoot, "status", "--porcelain"))
    if ($LASTEXITCODE -ne 0) {
        throw "git status failed with exit code $LASTEXITCODE"
    }
    if ($dirtyStatus.Count -gt 0) {
        $preview = ($dirtyStatus | Select-Object -First 10) -join "; "
        throw "Refusing to publish GitHub Release from a dirty working tree: $preview"
    }

    $localHead = (& git @("-C", $repoRoot, "rev-parse", "HEAD")).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($localHead)) {
        throw "Failed to resolve local HEAD commit SHA."
    }

    & git @("-C", $repoRoot, "fetch", "origin", "main", "--quiet")
    if ($LASTEXITCODE -ne 0) {
        throw "git fetch origin main failed with exit code $LASTEXITCODE"
    }
    $originMain = (& git @("-C", $repoRoot, "rev-parse", "FETCH_HEAD")).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($originMain)) {
        throw "Failed to resolve fetched origin/main commit SHA."
    }

    $isPrerelease = $version.Contains("-")
    $headMatchesRemote = ($localHead -eq $originMain)
    if (-not $headMatchesRemote) {
        $prevFetchEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            & git @("-C", $repoRoot, "fetch", "origin", "refs/tags/$releaseTag", "--quiet") *> $null
            $tagFetchExit = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $prevFetchEap
        }

        if ($tagFetchExit -eq 0) {
            $originTagCommit = (& git @("-C", $repoRoot, "rev-parse", "FETCH_HEAD^{commit}")).Trim()
            if ($LASTEXITCODE -eq 0 -and $originTagCommit -eq $localHead) {
                if ($isPrerelease) {
                    Write-Host "Verified local HEAD ($localHead) matches pushed prerelease tag 'refs/tags/$releaseTag'."
                    $headMatchesRemote = $true
                } else {
                    $prevAncEap = $ErrorActionPreference
                    $ErrorActionPreference = "Continue"
                    try {
                        & git @("-C", $repoRoot, "merge-base", "--is-ancestor", $localHead, $originMain) *> $null
                        $isOnMainExit = $LASTEXITCODE
                    } finally {
                        $ErrorActionPreference = $prevAncEap
                    }

                    if ($isOnMainExit -ne 0) {
                        throw "Refusing to publish GitHub Release: pushed tag 'refs/tags/$releaseTag' ($localHead) is not an ancestor of origin/main ($originMain). Merge your PR to main first, then tag a commit on main."
                    }

                    Write-Host "Verified local HEAD ($localHead) matches pushed remote tag 'refs/tags/$releaseTag' on origin/main."
                    $headMatchesRemote = $true
                }
            }
        }
    }

    if (-not $headMatchesRemote) {
        throw "Refusing to publish GitHub Release: local HEAD ($localHead) does not match origin/main ($originMain) or a pushed tag 'refs/tags/$releaseTag' on origin/main. Merge your PR to main and run 'git checkout main && git pull --ff-only' first."
    }
}

$expectedEntries = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
@(
    "SPT_Runtime/user/mods/BOOBS/BOOBS.dll",
    "SPT_Runtime/user/mods/BOOBS/LICENSE.txt",
    "SPT_Runtime/user/mods/BOOBS/config.jsonc",
    "SPT_Runtime/user/mods/BOOBS/data/ammo_catalog.jsonc",
    "SPT_Runtime/user/mods/BOOBS/schemas/config.schema.json",
    "SPT_Runtime/user/mods/BOOBS/schemas/config.user.schema.json",
    "SPT_Runtime/user/mods/BOOBS/schemas/ammo_catalog.schema.json"
) | ForEach-Object { [void]$expectedEntries.Add($_) }

$zipName = "BOOBS-$version.zip"
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

if ([string]::IsNullOrWhiteSpace($ZipPath)) {
    if (-not $SkipTests) {
        if ([string]::IsNullOrWhiteSpace($env:SPT_DATA_PATH)) {
            Write-Warning "SPT_DATA_PATH is not set; live SPT_Data integration tests will be skipped."
        }
        Write-Host "Running Release test suite..."
        & dotnet @("test", $testCsprojPath, "-c", "Release")
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet test failed with exit code $LASTEXITCODE"
        }
    } else {
        Write-Host "Skipping tests (-SkipTests set)."
    }

    Write-Host "Building clean Release staging tree for BOOBS v$version..."
    if (Test-Path -LiteralPath $distRootPath) {
        Remove-Item -LiteralPath $distRootPath -Recurse -Force
    }
    $buildArgs = @("build", $csprojPath, "-c", "Release", "--no-incremental")
    if (-not $SkipTests) {
        $buildArgs += "--no-restore"
    }
    & dotnet $buildArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE"
    }
    if (-not (Test-Path -LiteralPath $distModPath)) {
        throw "Expected build output directory '$distModPath' was not created."
    }

    Write-Host "Verifying 7-file Forge ServerModLocationCheck allowlist and compiled DLL PE metadata..."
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
    $entryPairs = [System.Collections.Generic.List[PSCustomObject]]::new()
    foreach ($file in $stagedFiles) {
        if (-not $file.FullName.StartsWith($stagePrefix, [System.StringComparison]::Ordinal)) {
            throw "Staged file '$($file.FullName)' is outside '$stagePrefix'."
        }
        $relPosix = $file.FullName.Substring($stagePrefix.Length).Replace('\', '/')
        if (-not $expectedEntries.Contains($relPosix)) {
            throw "Unexpected file staged in dist: '$relPosix'"
        }
        [void]$seenEntries.Add($relPosix)
        $entryPairs.Add([PSCustomObject]@{
            FullName  = $file.FullName
            EntryName = $relPosix
        })
    }
    if ($seenEntries.Count -ne $expectedEntries.Count) {
        $missing = @($expectedEntries | Where-Object { -not $seenEntries.Contains($_) }) -join ", "
        throw "Incomplete staging tree in dist; missing required files: $missing"
    }
    $entryPairs.Sort([System.Comparison[PSCustomObject]]{
        param($a, $b)
        [System.StringComparer]::Ordinal.Compare($a.EntryName, $b.EntryName)
    })

    $builtDllPath = [System.IO.Path]::Combine($distModPath, "BOOBS.dll")
    $builtAsmVersion = [System.Reflection.AssemblyName]::GetAssemblyName($builtDllPath).Version
    if ($null -eq $builtAsmVersion -or "$($builtAsmVersion.Major).$($builtAsmVersion.Minor).$($builtAsmVersion.Build)" -ne $coreVersion) {
        throw "Built DLL AssemblyVersion '$builtAsmVersion' does not match project version '$version' (core '$coreVersion')."
    }
    $builtFileVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($builtDllPath)
    $builtFileCore = "$($builtFileVer.FileMajorPart).$($builtFileVer.FileMinorPart).$($builtFileVer.FileBuildPart)"
    if ($builtFileCore -ne $coreVersion) {
        throw "Built DLL FileVersion '$($builtFileVer.FileVersion)' does not match project version '$version' (core '$coreVersion')."
    }
    $builtProductVer = if ($null -ne $builtFileVer.ProductVersion) { $builtFileVer.ProductVersion.Trim() } else { "" }
    if ($builtProductVer -ne $version -and -not $builtProductVer.StartsWith("$version+", [System.StringComparison]::Ordinal)) {
        throw "Built DLL ProductVersion/InformationalVersion '$builtProductVer' does not match project version '$version'."
    }

    $resolvedOutputDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
        $repoRoot
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
    }
    if (-not (Test-Path -LiteralPath $resolvedOutputDir)) {
        [void](New-Item -ItemType Directory -Path $resolvedOutputDir -Force)
    }

    $resolvedZipPath = [System.IO.Path]::Combine($resolvedOutputDir, $zipName)
    if (Test-Path -LiteralPath $resolvedZipPath) {
        Remove-Item -LiteralPath $resolvedZipPath -Force
    }

    Write-Host "Creating deterministic POSIX zip archive at $resolvedZipPath..."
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
} else {
    $resolvedZipPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ZipPath)
    if (-not (Test-Path -LiteralPath $resolvedZipPath -PathType Leaf)) {
        throw "Specified -ZipPath archive not found: '$resolvedZipPath'"
    }
    $providedName = [System.IO.Path]::GetFileName($resolvedZipPath)
    if ($providedName -cne $zipName) {
        throw "Specified -ZipPath filename '$providedName' does not match expected archive name '$zipName'."
    }
    Write-Host "Using pre-built release archive at $resolvedZipPath (skipping dotnet test/build)..."
}

$verifyArchive = [System.IO.Compression.ZipFile]::OpenRead($resolvedZipPath)
try {
    if ($verifyArchive.Entries.Count -ne $expectedEntries.Count) {
        throw "Zip verification failed: expected $($expectedEntries.Count) entries, got $($verifyArchive.Entries.Count)."
    }
    $verifiedEntries = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $previousEntryName = $null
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
        if ($null -ne $previousEntryName -and [System.StringComparer]::Ordinal.Compare($previousEntryName, $entry.FullName) -ge 0) {
            throw "Zip verification failed: archive entries are not strictly sorted ordinally ('$previousEntryName' before '$($entry.FullName)')."
        }
        $previousEntryName = $entry.FullName
        [void]$verifiedEntries.Add($entry.FullName)
    }
    if ($verifiedEntries.Count -ne $expectedEntries.Count) {
        $missingZip = @($expectedEntries | Where-Object { -not $verifiedEntries.Contains($_) }) -join ", "
        throw "Zip verification failed: missing expected archive entries: $missingZip"
    }
} finally {
    $verifyArchive.Dispose()
}

Write-Host "Release packaged and verified at $resolvedZipPath ($($expectedEntries.Count) POSIX entries)."

if ($PackageOnly) {
    Write-Host "PackageOnly switch set; skipping GitHub Release upload."
    exit 0
}

function Test-GitHubReleaseExists {
    param(
        [Parameter(Mandatory = $true)][string]$Repository,
        [Parameter(Mandatory = $true)][string]$Tag
    )

    $encodedTag = [System.Uri]::EscapeDataString($Tag)
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = (& gh @("api", "repos/$Repository/releases/tags/$encodedTag", "-i") 2>&1 | Out-String)
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if ($exitCode -eq 0) {
        return $true
    }
    if ($output -match '(?m)^HTTP/\S+\s+404\b|\(HTTP 404\)') {
        return $false
    }
    throw "gh api repos/$Repository/releases/tags/$encodedTag failed (exit $exitCode): $($output.Trim())"
}

if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY)) {
    $repoSlug = $env:GITHUB_REPOSITORY.Trim()
} else {
    $repoSlug = (& gh @("repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner")).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($repoSlug)) {
        throw "Failed to resolve GitHub repository slug (owner/repo)."
    }
}

$tempDir = if (-not [string]::IsNullOrWhiteSpace($env:TEMP)) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }
$notesFile = [System.IO.Path]::Combine($tempDir, "BOOBS_release_notes_${version}_$([Guid]::NewGuid().ToString('N')).md")

try {
    [System.IO.File]::WriteAllText($notesFile, ($changelogNotes -join "`n") + "`n", $utf8NoBom)

    Write-Host "Checking GitHub Releases in $repoSlug for tag '$releaseTag'..."
    $alternateTag = if ($releaseTag.StartsWith("v")) { $releaseTag.Substring(1) } else { "v$releaseTag" }
    if (Test-GitHubReleaseExists -Repository $repoSlug -Tag $alternateTag) {
        throw "Refusing to publish '$releaseTag': a GitHub Release already exists under alternate tag '$alternateTag'. Keep one consistent tag per version."
    }

    $releaseExists = Test-GitHubReleaseExists -Repository $repoSlug -Tag $releaseTag

    if ($releaseExists) {
        if (-not $Overwrite) {
            throw "Release '$releaseTag' already exists. Pass -Overwrite to clobber existing release assets."
        }
        $existingAssets = @(& gh @("release", "view", $releaseTag, "--repo", $repoSlug, "--json", "assets", "--jq", ".assets[].name"))
        if ($LASTEXITCODE -eq 0) {
            $staleAssets = @($existingAssets | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and $_ -ne $zipName })
            if ($staleAssets.Count -gt 0) {
                Write-Warning "Release '$releaseTag' contains differently-named existing asset(s) that --clobber will NOT remove: $($staleAssets -join ', '). Delete them manually (gh release delete-asset) or recreate the release if they are obsolete."
            }
        }
        Write-Host "Release '$releaseTag' already exists and -Overwrite is set. Uploading asset..."
        & gh @("release", "upload", $releaseTag, $resolvedZipPath, "--repo", $repoSlug, "--clobber")
        if ($LASTEXITCODE -ne 0) {
            throw "gh release upload failed with exit code $LASTEXITCODE"
        }
        Write-Host "Updating release title and notes for '$releaseTag'..."
        & gh @("release", "edit", $releaseTag, "--repo", $repoSlug, "--title", $releaseTitle, "--notes-file", $notesFile)
        if ($LASTEXITCODE -ne 0) {
            throw "gh release edit failed with exit code $LASTEXITCODE"
        }
        if ($env:GITHUB_ACTIONS -ne "true") {
            Write-Host "Triggering VirusTotal Release Scan workflow for overwritten release '$releaseTag'..."
            $prevVtEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            try {
                & gh @("workflow", "run", "virustotal-scan.yml", "--repo", $repoSlug, "-f", "tag=$releaseTag")
                $vtDispatchExit = $LASTEXITCODE
            } finally {
                $ErrorActionPreference = $prevVtEap
            }
            if ($vtDispatchExit -ne 0) {
                Write-Warning "Could not automatically dispatch virustotal-scan.yml for '$releaseTag' (exit $vtDispatchExit). Trigger 'VirusTotal Release Scan' manually in GitHub Actions so the release body receives a fresh VirusTotal link."
            }
        }
    } else {
        $createArgs = @("release", "create", $releaseTag, $resolvedZipPath, "--repo", $repoSlug, "--title", $releaseTitle, "--target", $localHead, "--notes-file", $notesFile)
        if ($version.Contains("-")) {
            $createArgs += "--prerelease"
        }
        Write-Host "Creating new GitHub Release '$releaseTag' (target commit $localHead, prerelease=$($version.Contains('-')))..."
        & gh $createArgs
        if ($LASTEXITCODE -ne 0) {
            throw "gh release create failed with exit code $LASTEXITCODE"
        }
    }

    Write-Host "Successfully published $zipName to GitHub Release '$releaseTag'."
} finally {
    if (Test-Path -LiteralPath $notesFile) {
        Remove-Item -LiteralPath $notesFile -Force -ErrorAction SilentlyContinue
    }
}
