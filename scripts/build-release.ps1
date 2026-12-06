[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [ValidateSet('dev', 'stable')]
    [string]$Channel,

    [switch]$KeepPreviousReleases,
    [string]$ArtifactDirectory,
    [Parameter(Mandatory = $true)][string]$StrictUpdaterPath,
    [Parameter(Mandatory = $true)][string]$VpkArchive,
    [string]$PythonPath = 'python'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$') {
    throw "Version '$Version' is not a supported semantic package version."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$artifactsRoot = Join-Path $repoRoot 'artifacts'
if ($ArtifactDirectory) {
    $artifactsRoot = [System.IO.Path]::GetFullPath($ArtifactDirectory, $repoRoot)
    $allowedArtifacts = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts')) + [System.IO.Path]::DirectorySeparatorChar
    if (!$artifactsRoot.StartsWith($allowedArtifacts, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Isolated packaging output must be a dedicated directory below repository artifacts.'
    }
}
$publishRoot = Join-Path $artifactsRoot 'publish'
$publishDir = Join-Path $publishRoot $Version
$releaseRoot = Join-Path $artifactsRoot 'releases'
$releaseDir = Join-Path $releaseRoot $Channel
$project = Join-Path $repoRoot 'src\Launcher.App\Launcher.App.csproj'
$solution = Join-Path $repoRoot 'MinecraftLauncher.sln'
$mainExe = 'MinecraftLauncher.exe'
$iconPath = Join-Path $repoRoot 'src\Launcher.App\Assets\Launcher.ico'

# Validate exact absolute generated targets, including existing ancestors, before
# the pre-existing cleanup step. An artifact-directory junction is not a workspace.
foreach ($target in @($publishDir, $releaseDir)) {
    $absolute = [System.IO.Path]::GetFullPath($target)
    $boundary = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts')) + [System.IO.Path]::DirectorySeparatorChar
    if (!$absolute.StartsWith($boundary, [System.StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe packaging cleanup target.' }
    $entry = [System.IO.DirectoryInfo]::new($absolute)
    while ($entry) {
        if ($entry.Exists -and $entry.Attributes.HasFlag([System.IO.FileAttributes]::ReparsePoint)) { throw 'Linked packaging output is forbidden.' }
        $entry = $entry.Parent
    }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK 10 is required.'
}

if (-not (Test-Path -LiteralPath (Join-Path $repoRoot '.config\dotnet-tools.json'))) {
    throw 'Repository-local dotnet tool manifest is missing.'
}

if (-not (Test-Path -LiteralPath $iconPath)) {
    throw "Launcher icon is missing: $iconPath"
}

# Never use the global/tool-manifest stock helper. Verify both inputs before publish cleanup.
$strictStage = Join-Path $artifactsRoot ('strict-pack-' + [Guid]::NewGuid().ToString('N'))
$strictScript = Join-Path $repoRoot 'scripts\strict-updater-package.py'
$privateToolJson = & $PythonPath -B $strictScript prepare --updater $StrictUpdaterPath --vpk $VpkArchive --stage $strictStage
if ($LASTEXITCODE -ne 0) { throw 'Strict updater/vpk provenance preflight failed.' }
$privateVpk = ($privateToolJson | ConvertFrom-Json).Tool

New-Item -ItemType Directory -Force -Path $publishRoot, $releaseRoot | Out-Null
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

if (-not $KeepPreviousReleases -and (Test-Path -LiteralPath $releaseDir)) {
    Remove-Item -LiteralPath $releaseDir -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $publishDir, $releaseDir | Out-Null

Push-Location $repoRoot
try {
    dotnet restore $solution -r win-x64
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed.' }

    dotnet publish $project `
        --configuration Release `
        --runtime win-x64 `
        --self-contained true `
        --no-restore `
        --output $publishDir `
        -p:Version=$Version `
        -p:PublishSingleFile=false
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

    $exePath = Join-Path $publishDir $mainExe
    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "Published main executable is missing: $exePath"
    }

    $publishedVersion = (Get-Item -LiteralPath $exePath).VersionInfo.ProductVersion
    if ($publishedVersion -ne $Version) {
        throw "Published version '$publishedVersion' does not match package version '$Version'."
    }

    $notesPath = Join-Path $repoRoot "docs\release-notes\$Version.md"
    $vpkArguments = @(
        $privateVpk, 'pack',
        '--packId', 'lDiestrol.MinecraftLauncher',
        '--packVersion', $Version,
        '--packDir', $publishDir,
        '--mainExe', $mainExe,
        '--packTitle', 'Minecraft Launcher',
        '--packAuthors', 'lDiestrol',
        '--icon', $iconPath,
        '--channel', $Channel,
        '--runtime', 'win-x64',
        '--outputDir', $releaseDir
    )
    if (Test-Path -LiteralPath $notesPath) {
        $vpkArguments += @('--releaseNotes', $notesPath)
    }

    & dotnet @vpkArguments
    if ($LASTEXITCODE -ne 0) { throw 'vpk pack failed.' }

    & $PythonPath -B $strictScript verify --updater $StrictUpdaterPath --artifacts $releaseDir --stage (Join-Path $strictStage 'verification')
    if ($LASTEXITCODE -ne 0) { throw 'Strict updater artifact verification failed; artifacts must not be published.' }

    $requiredArtifacts = @(
        (Get-ChildItem -LiteralPath $releaseDir -Filter '*-Setup.exe' -File),
        (Get-ChildItem -LiteralPath $releaseDir -Filter '*-full.nupkg' -File),
        (Get-ChildItem -LiteralPath $releaseDir -Filter '*-Portable.zip' -File),
        (Get-Item -LiteralPath (Join-Path $releaseDir "releases.$Channel.json") -ErrorAction SilentlyContinue)
    ) | Where-Object { $null -ne $_ }

    if ($requiredArtifacts.Count -lt 4) {
        throw 'Velopack did not create Setup, full package, portable ZIP, and release index.'
    }

    # The public Setup is our native GUI. The vendor Setup stays inside the pinned
    # bundle/build workspace; it is never a second user-facing release artifact.
    $bootstrapperOutput = @(& (Join-Path $repoRoot 'scripts\build-bootstrapper.ps1') -ReleaseDirectory $releaseDir -Version $Version -Channel $Channel)
    $bootstrapper = $bootstrapperOutput[-1]
    if (!(Test-Path -LiteralPath $bootstrapper -PathType Leaf)) { throw 'Native bootstrapper output is missing.' }
    Copy-Item -LiteralPath $bootstrapper -Destination (Join-Path $releaseDir "lDiestrol.MinecraftLauncher-$Channel-Setup.exe") -Force

    $finalizeFeedScript = Join-Path $repoRoot 'scripts\finalize-github-release-feed.ps1'
    & $finalizeFeedScript -ReleaseDirectory $releaseDir -Version $Version -Channel $Channel

    $hashFile = Join-Path $releaseDir 'SHA256SUMS.txt'
    Write-Host "Release created: version=$Version channel=$Channel"
    Get-Content -LiteralPath $hashFile |
        ForEach-Object { $_ -replace '^[0-9a-f]{64}  ', '' } |
        ForEach-Object { Get-Item -LiteralPath (Join-Path $releaseDir $_) } |
        Select-Object Name, Length, FullName |
        Format-Table -AutoSize
}
finally {
    Pop-Location
}
