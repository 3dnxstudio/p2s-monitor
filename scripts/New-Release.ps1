[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string] $Tag,

    [string] $OutputDirectory = 'dist/release',

    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$projectRoot = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $projectRoot 'P2SMonitor.csproj'
$version = ([xml](Get-Content -Raw -LiteralPath $projectFile)).Project.PropertyGroup.Version
if ($Tag -cne "v$version") {
    throw "Release tag $Tag does not match the project version $version."
}

$outputPath = [IO.Path]::GetFullPath($OutputDirectory, $projectRoot)
New-Item -ItemType Directory -Force -Path $outputPath | Out-Null
$archiveName = "P2S-Monitor-$Tag-win-x64.zip"
$archivePath = Join-Path $outputPath $archiveName
$checksumPath = "$archivePath.sha256"
if ((Test-Path -LiteralPath $archivePath) -or (Test-Path -LiteralPath $checksumPath)) {
    throw 'The release files already exist. Choose a fresh output directory.'
}

$objectPath = [IO.Path]::GetFullPath((Join-Path $projectRoot 'obj'))
$stage = [IO.Path]::GetFullPath((Join-Path $objectPath ("release-" + [Guid]::NewGuid().ToString('N'))))
if (![string]::Equals((Split-Path -Parent $stage), $objectPath, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The release staging directory must be under obj.'
}

function Copy-RuntimeNotices {
    param([string] $StagingDirectory, [string] $AssetsPath)

    $assets = Get-Content -Raw -LiteralPath $AssetsPath | ConvertFrom-Json -AsHashtable
    foreach ($packName in @('Microsoft.NETCore.App.Runtime.win-x64', 'Microsoft.WindowsDesktop.App.Runtime.win-x64')) {
        $pack = $assets.project.frameworks.Values |
            ForEach-Object { $_['downloadDependencies'] } |
            Where-Object { $_.name -eq $packName } | Select-Object -First 1
        if ($null -eq $pack -or $pack.version -notmatch '^\[([^,\]]+),\s*\1\]$') {
            throw "Could not identify the restored version of $packName."
        }

        $packageVersion = $Matches[1]
        $relativeDirectory = Join-Path $packName.ToLowerInvariant() $packageVersion
        $packageDirectory = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $relativeDirectory } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$packageDirectory) { throw "Could not find the restored package $packName $packageVersion." }

        $notices = @(Get-ChildItem -LiteralPath $packageDirectory -File |
            Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)(\.txt)?$' })
        if (!($notices | Where-Object Name -Match '^LICENSE(\.txt)?$') -or
            ($packName -like 'Microsoft.NETCore.*' -and !($notices | Where-Object Name -Match '^THIRD-PARTY-NOTICES(\.txt)?$'))) {
            throw "License files are missing from $packName $packageVersion."
        }

        $destination = Join-Path $StagingDirectory "ThirdParty/$packName-$packageVersion"
        New-Item -ItemType Directory -Path $destination | Out-Null
        foreach ($notice in $notices) {
            Copy-Item -LiteralPath $notice.FullName -Destination $destination
        }
    }
}

try {
    $publishArguments = @(
        'publish', $projectFile, '--configuration', 'Release', '--runtime', 'win-x64',
        '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=none', '--output', $stage
    )
    if ($NoRestore) { $publishArguments += '--no-restore' }
    & dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }

    foreach ($file in @('P2SMonitor.exe', 'LICENSE', 'ThirdParty/BambuBar/LICENSE', 'ThirdParty/MQTTnet/LICENSE')) {
        if (!(Test-Path -LiteralPath (Join-Path $stage $file) -PathType Leaf)) {
            throw "Release file missing: $file"
        }
    }
    Copy-RuntimeNotices -StagingDirectory $stage -AssetsPath (Join-Path $objectPath 'project.assets.json')

    $unexpected = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Where-Object {
        $relativePath = [IO.Path]::GetRelativePath($stage, $_.FullName).Replace('\', '/')
        $relativePath -notmatch '^(P2SMonitor\.exe|LICENSE|ThirdParty/[^/]+/(LICENSE|THIRD-PARTY-NOTICES)(\.txt)?)$'
    })
    if ($unexpected.Count -gt 0) {
        throw "Unexpected files in the release: $($unexpected.Name -join ', ')"
    }

    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $archivePath, [IO.Compression.CompressionLevel]::Optimal, $false)
    $digest = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($checksumPath, "$digest  $archiveName`n", [Text.Encoding]::ASCII)
    Get-Item -LiteralPath $archivePath, $checksumPath
}
finally {
    if (Test-Path -LiteralPath $stage -PathType Container) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
