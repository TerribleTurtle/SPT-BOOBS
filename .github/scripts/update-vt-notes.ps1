#Requires -Version 7.0
param(
    [Parameter(Mandatory = $true)][string]$ReleaseTag,
    [Parameter(Mandatory = $true)][string]$Repository,
    [AllowEmptyString()][string]$Analysis = ""
)
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Analysis)) {
    throw "VirusTotal scan produced empty analysis output for release '$ReleaseTag'."
}

$links = @()
foreach ($entry in ($Analysis -split ",")) {
    $parts = $entry -split "=", 2
    if ($parts.Count -eq 2 -and -not [string]::IsNullOrWhiteSpace($parts[0]) -and -not [string]::IsNullOrWhiteSpace($parts[1])) {
        $fileName = [System.IO.Path]::GetFileName($parts[0].Trim())
        $url = $parts[1].Trim()
        if (-not [string]::IsNullOrWhiteSpace($fileName)) {
            $links += "  * [``$fileName``]($url)"
        }
    }
}

if ($links.Count -eq 0) {
    throw "VirusTotal analysis output for '$ReleaseTag' contained no valid file=url entries."
}

$currentBody = & gh @("release", "view", $ReleaseTag, "--repo", $Repository, "--json", "body", "--jq", ".body")
if ($LASTEXITCODE -ne 0) {
    throw "Failed to read release body for '$ReleaseTag' in '$Repository' (exit $LASTEXITCODE)."
}

$bodyText = ((@($currentBody) -join "`n") -replace "`r`n", "`n")
$cleanBody = [regex]::Replace($bodyText, '(?s)\r?\n*🛡\uFE0F? \[VirusTotal GitHub Action\].*$', '').TrimEnd()
$vtSection = "`n`n🛡 [VirusTotal GitHub Action](https://github.com/crazy-max/ghaction-virustotal) analysis:`n" + ($links -join "`n")
$updatedBody = $cleanBody + $vtSection + "`n"

$tempBody = Join-Path ([System.IO.Path]::GetTempPath()) "boobs_vt_notes_$([Guid]::NewGuid().ToString('N')).md"
try {
    [System.IO.File]::WriteAllText($tempBody, $updatedBody, [System.Text.UTF8Encoding]::new($false))
    & gh @("release", "edit", $ReleaseTag, "--repo", $Repository, "--notes-file", $tempBody)
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to update release body for '$ReleaseTag' in '$Repository' (exit $LASTEXITCODE)."
    }
    Write-Host "Updated VirusTotal analysis link(s) on release '$ReleaseTag' ($($links.Count) entry/entries)."
} finally {
    if (Test-Path -LiteralPath $tempBody) {
        Remove-Item -LiteralPath $tempBody -Force -ErrorAction SilentlyContinue
    }
}
