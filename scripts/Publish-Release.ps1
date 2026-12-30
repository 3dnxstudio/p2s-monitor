[CmdletBinding(DefaultParameterSetName = 'Publish')]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+$')]
    [string] $Tag,

    [Parameter(Mandatory, ParameterSetName = 'Publish')]
    [string] $ArchiveDirectory,

    [Parameter(Mandatory, ParameterSetName = 'Verify')]
    [switch] $VerifyOnly,

    [string] $Repository = $env:GH_REPO
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw 'Set GH_REPO or specify a GitHub repository as owner/name.'
}

$archiveName = "P2S-Monitor-$Tag-win-x64.zip"
if (!$VerifyOnly) {
    $archive = Join-Path $ArchiveDirectory $archiveName
    $checksum = "$archive.sha256"
    $localDigest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ((Get-Content -Raw -LiteralPath $checksum).Trim() -cne "$localDigest  $archiveName") {
        throw "Checksum mismatch for $archive."
    }
}

$filter = ".[] | select(.tag_name == `"$Tag`") | .id"
$ids = @(gh api --paginate "repos/$Repository/releases?per_page=100" --jq $filter)
if ($LASTEXITCODE -ne 0) { throw 'Could not check existing GitHub releases.' }
if ($ids.Count -gt 1) { throw "More than one GitHub release found for $Tag." }

if ($ids.Count -eq 0) {
    if ($VerifyOnly) { throw "No GitHub release found for $Tag." }
    gh release create $Tag $archive $checksum --repo $Repository --verify-tag `
        --title "P2S Monitor $Tag" --generate-notes `
        --notes 'Extract the Windows x64 ZIP and run P2SMonitor.exe. Install FFmpeg separately for camera playback.'
    if ($LASTEXITCODE -ne 0) { throw "GitHub could not publish $Tag." }
    return
}

$release = gh api "repos/$Repository/releases/$($ids[0])" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Could not read the GitHub release for $Tag." }
if ($release.draft) { throw "A draft already exists for $Tag. Review its assets before publishing." }

# Existing archives retain their original bytes even when a re-run uses a different SDK patch.
$publishedArchive = $release.assets | Where-Object name -CEQ $archiveName
if (!$publishedArchive -or $publishedArchive.state -ne 'uploaded' -or
    $publishedArchive.digest -cnotmatch '^sha256:([a-f0-9]{64})$') {
    throw "The published ZIP for $Tag has no verified SHA-256 digest."
}
$publishedDigest = $Matches[1]
$publishedChecksum = Join-Path ([IO.Path]::GetTempPath()) ("p2s-release-" + [Guid]::NewGuid().ToString('N') + '.sha256')
try {
    gh release download $Tag --repo $Repository --pattern "$archiveName.sha256" --output $publishedChecksum
    if ($LASTEXITCODE -ne 0) { throw "Could not download the published checksum for $Tag." }
    if ((Get-Content -Raw -LiteralPath $publishedChecksum).Trim() -cne "$publishedDigest  $archiveName") {
        throw "The published checksum for $Tag does not match the ZIP."
    }
}
finally {
    if (Test-Path -LiteralPath $publishedChecksum) { Remove-Item -LiteralPath $publishedChecksum }
}
Write-Output "Verified the existing release for $Tag. $($release.html_url)"
