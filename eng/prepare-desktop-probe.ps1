[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $OutputDirectory,
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $RuntimeIdentifier,
    [switch] $UseXvfb
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$version = '0.1.0-preview.1'
$scriptPath = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
$repositoryRoot = [IO.Path]::GetFullPath([IO.Path]::Combine([IO.Path]::GetDirectoryName($scriptPath), '..'))
$harnessSource = Join-Path $repositoryRoot 'tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness'
$harnessProjectName = 'Mosaica.UI.Avalonia.RuntimeHarness.csproj'
$dotnetRoot = $env:DOTNET_ROOT
$dotnetCommand = if (-not [String]::IsNullOrWhiteSpace($dotnetRoot) -and (Test-Path (Join-Path $dotnetRoot 'dotnet.exe'))) {
    Join-Path $dotnetRoot 'dotnet.exe'
}
else {
    (Get-Command dotnet -ErrorAction Stop).Source
}

$packageSpecs = @(
    [pscustomobject]@{ Id = 'Mosaica.Core'; Project = 'src/Mosaica.Core/Mosaica.Core.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Core.Http'; Project = 'src/Mosaica.Core.Http/Mosaica.Core.Http.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Style'; Project = 'src/Mosaica.Style/Mosaica.Style.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Style.Http'; Project = 'src/Mosaica.Style.Http/Mosaica.Style.Http.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Rendering'; Project = 'src/Mosaica.Rendering/Mosaica.Rendering.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Rendering.Skia'; Project = 'src/Mosaica.Rendering.Skia/Mosaica.Rendering.Skia.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Hosting.Skia'; Project = 'src/Mosaica.Hosting.Skia/Mosaica.Hosting.Skia.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Control'; Project = 'src/Mosaica.Control/Mosaica.Control.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Control.Http'; Project = 'src/Mosaica.Control.Http/Mosaica.Control.Http.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.Control.PmTiles'; Project = 'src/Mosaica.Control.PmTiles/Mosaica.Control.PmTiles.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.PmTiles'; Project = 'src/Mosaica.PmTiles/Mosaica.PmTiles.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.PmTiles.Io'; Project = 'src/Mosaica.PmTiles.Io/Mosaica.PmTiles.Io.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.PmTiles.Http'; Project = 'src/Mosaica.PmTiles.Http/Mosaica.PmTiles.Http.csproj' },
    [pscustomobject]@{ Id = 'Mosaica.UI.Avalonia'; Project = 'src/Mosaica.UI.Avalonia/Mosaica.UI.Avalonia.csproj' }
)
if ($packageSpecs.Count -ne 14) { throw 'The desktop probe package list must contain exactly fourteen packages.' }

function FullPath([string] $path) { [IO.Path]::GetFullPath($path) }

function Normalize-Path([string] $path) {
    (FullPath $path).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
}

function Get-RuntimeRidParts([string] $rid) {
    if ([String]::IsNullOrWhiteSpace($rid)) { return $null }
    $parts = $rid.ToLowerInvariant().Split('-')
    if ($parts.Count -lt 2) { return $null }
    [pscustomobject]@{
        Platform = ($parts[0] -replace '\d+$', '')
        Architecture = $parts[$parts.Count - 1]
    }
}

function Test-RuntimeIdentifierCompatible([string] $requested, [string] $observed) {
    $expectedParts = Get-RuntimeRidParts $requested
    $observedParts = Get-RuntimeRidParts $observed
    if ($null -eq $expectedParts -or $null -eq $observedParts) { return $false }
    return $expectedParts.Platform -eq $observedParts.Platform -and
        $expectedParts.Architecture -eq $observedParts.Architecture
}

function Get-RestoreSourceComparer() {
    if ([Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
        return [StringComparer]::OrdinalIgnoreCase
    }
    return [StringComparer]::Ordinal
}

function Test-RestoreSourceCredential([string] $source) {
    if ([String]::IsNullOrWhiteSpace($source)) { return $false }
    $candidate = $source.Trim()
    $uri = $null
    if ([Uri]::TryCreate($candidate, [UriKind]::Absolute, [ref]$uri)) {
        if (-not [String]::IsNullOrEmpty($uri.UserInfo)) { return $true }
        if (-not $uri.IsFile -and $candidate -match '(?i)^[a-z][a-z0-9+.-]*:[^/?#]*@') { return $true }
        return $false
    }
    return $candidate -match '(?i)^[a-z][a-z0-9+.-]*:(?:\/\/)?[^/?#]*@'
}

function Format-RestoreSourceForDiagnostic([string] $source) {
    if ([String]::IsNullOrWhiteSpace($source)) { return '<empty>' }
    $candidate = $source.Trim() -replace '[\r\n\t]', ' '
    $uri = $null
    if ([Uri]::TryCreate($candidate, [UriKind]::Absolute, [ref]$uri)) {
        if ($uri.IsFile -or $candidate -match '(?i)^[A-Za-z]:[\\/]') {
            if ($candidate -match '(?i)^(?<scheme>[a-z][a-z0-9+.-]*):\/\/') {
                $userinfo = if ([String]::IsNullOrWhiteSpace($uri.UserInfo)) { '' } else { '<redacted>@' }
                $host = if ([String]::IsNullOrWhiteSpace($uri.Host)) { '<invalid-host>' } else { $uri.Host }
                return "$($uri.Scheme)://$userinfo$host$($uri.AbsolutePath)"
            }
            return $candidate
        }
        return "$($uri.Scheme):<redacted>"
    }
    if ($candidate -match '(?i)^(?<scheme>[a-z][a-z0-9+.-]*):\/\/') {
        # Do not echo a malformed authority: it may contain a credential or secret.
        return "$($Matches['scheme'])://<redacted-authority>"
    }
    if ($candidate -match '(?i)^(?<scheme>[a-z][a-z0-9+.-]*):') {
        if ($candidate -match '(?i)^[A-Za-z]:[\\/]') { return $candidate }
        # Opaque absolute URI fallback: do not echo its scheme-specific part.
        return "$($Matches['scheme']):<redacted>"
    }
    return $candidate
}

function Join-RestoreSourceDiagnostics($sources) {
    return (@($sources | ForEach-Object { Format-RestoreSourceForDiagnostic ([string]$_) }) -join ' | ')
}

function Test-RestoreSourceNetwork([string] $source) {
    if ([String]::IsNullOrWhiteSpace($source)) { return $false }
    $candidate = $source.Trim()
    if ($candidate -match '(?i)nuget\.org') { return $true }
    $uri = $null
    if ([Uri]::TryCreate($candidate, [UriKind]::Absolute, [ref]$uri)) {
        if ($uri.IsFile -or $candidate -match '(?i)^[A-Za-z]:[\\/]') { return $false }
        return $true
    }
    if ($candidate -match '(?i)^[a-z][a-z0-9+.-]*:\/\/') { return $true }
    if ($candidate -match '(?i)^[a-z][a-z0-9+.-]*:') {
        return $candidate -notmatch '(?i)^[A-Za-z]:[\\/]'
    }
    return $false
}

function Normalize-RestoreSource([string] $source) {
    if ([String]::IsNullOrWhiteSpace($source)) { throw 'Restore source is empty.' }
    $candidate = $source.Trim()
    if ($candidate -match '(?i)(?:^|[\\/])\.\.(?:[\\/]|$)') {
        throw "Restore source contains path traversal: $(Format-RestoreSourceForDiagnostic $source)"
    }
    if ($candidate -match '(?i)^file://') {
        try {
            $uri = [Uri]$candidate
            if (-not $uri.IsFile) { throw 'The restore source file URI is not a file URI.' }
            $candidate = $uri.LocalPath
        }
        catch {
            if ($candidate -match '(?i)^file:///[A-Za-z]:[\\/]') {
                $candidate = $candidate.Substring(8)
            }
            elseif ($candidate -match '(?i)^file://') {
                $candidate = $candidate.Substring(7).TrimStart('/')
            }
            else {
                throw "Invalid restore source URI: $(Format-RestoreSourceForDiagnostic $source)"
            }
        }
    }
    if ($candidate -match '(?i)(?:^|[\\/])\.\.(?:[\\/]|$)') {
        throw "Restore source contains path traversal: $(Format-RestoreSourceForDiagnostic $source)"
    }
    if ($candidate -match '(?i)^/[A-Za-z]:[\\/]') { $candidate = $candidate.Substring(1) }
    return (Normalize-Path $candidate)
}

function Get-RestoreSourceValues($sourceObject) {
    $values = [Collections.Generic.List[string]]::new()
    if ($null -eq $sourceObject) { return @() }
    if ($sourceObject -is [Collections.IEnumerable] -and
        -not ($sourceObject -is [string]) -and
        -not ($sourceObject -is [Collections.IDictionary])) {
        foreach ($item in @($sourceObject)) {
            $text = [string]$item
            if (-not [String]::IsNullOrWhiteSpace($text)) { $values.Add($text) }
        }
        return @($values)
    }
    foreach ($property in @($sourceObject.PSObject.Properties)) {
        $name = [string]$property.Name
        $value = [string]$property.Value
        if ($name -match '^\d+$' -and -not [String]::IsNullOrWhiteSpace($value)) {
            $values.Add($value)
        }
        elseif (-not [String]::IsNullOrWhiteSpace($name)) {
            $values.Add($name)
        }
    }
    return @($values)
}

function Invoke-DotNet([string[]] $arguments) {
    $output = @(& $dotnetCommand @arguments 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($arguments -join ' ') failed with exit code $LASTEXITCODE.`n$($output -join [Environment]::NewLine)"
    }
    return $output
}

function Read-NuspecDependencies([string] $archivePath) {
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $entry = @($archive.Entries | Where-Object { $_.FullName -match '(?i)\.nuspec$' }) | Select-Object -First 1
        if ($null -eq $entry) { throw "Package archive has no nuspec: $archivePath" }
        $reader = [IO.StreamReader]::new($entry.Open(), [Text.UTF8Encoding]::new($false, $true), $true)
        try { [xml]$document = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
    }
    finally { $archive.Dispose() }

    $groups = @($document.SelectNodes("//*[local-name()='dependencies']/*[local-name()='group']"))
    $selected = @($groups | Where-Object { [string]$_.targetFramework -eq 'net10.0' })
    if ($selected.Count -eq 0) {
        $generic = @($groups | ForEach-Object {
            $framework = [string]$_.targetFramework
            if ($framework -match '^net(?<major>\d+)(?:\.(?<minor>\d+))?$') {
                $major = [int]$Matches['major']
                $minor = if ($Matches['minor']) { [int]$Matches['minor'] } else { 0 }
                if ($major -le 10) { [pscustomobject]@{ Group = $_; Version = [Version]::new($major, $minor) } }
            }
        } | Sort-Object Version -Descending | Select-Object -First 1)
        if ($generic.Count -gt 0) { $selected = @($generic.Group) }
    }
    if ($selected.Count -eq 0) { $selected = @($groups | Where-Object { [String]::IsNullOrWhiteSpace([string]$_.targetFramework) }) }
    $nodes = if ($selected.Count -gt 0) {
        @($selected | ForEach-Object { $_.SelectNodes("./*[local-name()='dependency']") })
    }
    else {
        @($document.SelectNodes("//*[local-name()='dependencies']/*[local-name()='dependency']"))
    }
    return @($nodes | ForEach-Object {
        [pscustomobject]@{ Id = [string]$_.id; Version = [string]$_.version }
    } | Where-Object { -not [String]::IsNullOrWhiteSpace($_.Id) -and -not [String]::IsNullOrWhiteSpace($_.Version) })
}

function Get-ExactVersion([string] $versionRange) {
    if ([String]::IsNullOrWhiteSpace($versionRange)) { throw 'External dependency version is empty.' }
    $clean = $versionRange.Trim()
    if ($clean -match '^\[([^,\]]+)\]$') { return $Matches[1] }
    if ($clean -match '(?<version>\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.-]+)?)') { return $Matches['version'] }
    throw "External dependency version is not bounded: $versionRange"
}

function Resolve-CachedArchive([string] $id, [string] $versionRange, [string] $cacheRoot) {
    $packageRoot = Join-Path $cacheRoot $id.ToLowerInvariant()
    if (-not (Test-Path -LiteralPath $packageRoot -PathType Container)) {
        throw "External package is not available in the source cache: $id $versionRange"
    }

    $exact = Get-ExactVersion $versionRange
    $archive = Join-Path (Join-Path $packageRoot $exact) "$($id.ToLowerInvariant()).$exact.nupkg"
    if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
        throw "External dependency exact archive is not available: $id $exact"
    }
    [pscustomobject]@{ Id = $id; Version = $exact; Path = (FullPath $archive) }
}

function Get-NativeAssetRid([string] $assetPath) {
    if ([String]::IsNullOrWhiteSpace($assetPath)) { return $null }
    if ($assetPath -match '(?i)(?:^|/)runtimes/(?<rid>[^/]+)/native(?:/|$)') { return $Matches['rid'] }
    return $null
}

function Test-NativeAssetRidCompatible([string] $requested, [string] $assetRid) {
    if ([String]::IsNullOrWhiteSpace($requested) -or [String]::IsNullOrWhiteSpace($assetRid)) { return $false }
    $compatibility = @{
        'osx-arm64' = @('osx-arm64', 'osx')
        'win-x64' = @('win-x64')
        'linux-x64' = @('linux-x64')
    }
    if ($compatibility.ContainsKey($requested)) {
        foreach ($candidate in $compatibility[$requested]) {
            if ([StringComparer]::OrdinalIgnoreCase.Equals($candidate, $assetRid)) { return $true }
        }
        return $false
    }
    return [StringComparer]::OrdinalIgnoreCase.Equals($requested, $assetRid)
}

function Assert-EmptyDirectory([string] $path) {
    if (Test-Path -LiteralPath $path -PathType Leaf) { throw "Expected an output directory, observed a file: $path" }
    if (-not (Test-Path -LiteralPath $path -PathType Container)) { [IO.Directory]::CreateDirectory($path) | Out-Null }
    if (@(Get-ChildItem -LiteralPath $path -Force).Count -ne 0) { throw 'OutputDirectory must exist and be empty.' }
}

$output = FullPath $OutputDirectory
if (-not [IO.Path]::IsPathFullyQualified($OutputDirectory)) { throw 'OutputDirectory must be an absolute path.' }
Assert-EmptyDirectory $output
if (-not (Test-Path -LiteralPath $harnessSource -PathType Container)) { throw "Missing runtime harness source: $harnessSource" }

$head = ((& git -c ("safe.directory=" + $repositoryRoot.Replace('\', '/')) -C $repositoryRoot rev-parse --verify HEAD 2>&1) -join '').Trim()
if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') { throw 'Unable to resolve the source HEAD.' }

$probeRoot = Join-Path ([IO.Path]::GetTempPath()) ('mosaica-desktop-probe-' + [Guid]::NewGuid().ToString('N'))
$probeRootCreated = $false
$originalUserProfile = $env:USERPROFILE
$originalDotNetHome = $env:DOTNET_CLI_HOME
$originalAddGlobalToolsToPath = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
$originalNuGetPackages = $env:NUGET_PACKAGES
$originalAppData = $env:APPDATA
$originalLocalAppData = $env:LOCALAPPDATA
$originalTelemetry = $env:AVALONIA_TELEMETRY_OPTOUT

try {
    [IO.Directory]::CreateDirectory($probeRoot) | Out-Null
    $probeRootCreated = $true
    $localFeed = Join-Path $probeRoot 'mosaica-local'
    $externalFeed = Join-Path $probeRoot 'external-seed'
    $sourceCache = Join-Path $probeRoot 'source-cache'
    $seedProject = Join-Path $probeRoot 'external-preseed'
    $seedProfile = Join-Path $probeRoot 'seed-profile'
    $seedDotNetHome = Join-Path $probeRoot 'seed-dotnet-home'
    $seedAppData = Join-Path $probeRoot 'seed-appdata'
    $globalPackages = Join-Path $probeRoot 'global-packages'
    $consumer = Join-Path $probeRoot 'consumer'
    $packScratch = Join-Path $probeRoot 'pack-scratch'
    $isolatedAppData = Join-Path $probeRoot 'appdata'
    foreach ($directory in @($localFeed, $externalFeed, $sourceCache, $seedProject, $seedProfile, $seedDotNetHome, $seedAppData, $globalPackages, $consumer, $packScratch, $isolatedAppData)) {
        [IO.Directory]::CreateDirectory($directory) | Out-Null
    }

    $env:AVALONIA_TELEMETRY_OPTOUT = '1'
    foreach ($spec in $packageSpecs) {
        $project = FullPath (Join-Path $repositoryRoot $spec.Project)
        if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw "Missing package project: $project" }
        Invoke-DotNet @(
            'pack', $project, '--configuration', 'Release', '--no-restore', '--output', $packScratch, '--nologo',
            "-p:PackageVersion=$version", "-p:RepositoryCommit=$head", '-p:IncludeSymbols=true',
            '-p:SymbolPackageFormat=snupkg', "-p:PackageReleaseNotes=https://github.com/kuga00/Mosaica/blob/$head/CHANGELOG.md#010-preview1",
            '-p:PublishRepositoryUrl=true', '-p:EmbedUntrackedSources=true') | Out-Null
    }

    $archives = @(Get-ChildItem -LiteralPath $packScratch -File -Filter '*.nupkg' | Where-Object { $_.Name -notlike '*.snupkg' })
    if ($archives.Count -ne 14) { throw "Expected fourteen generated nupkg archives, observed $($archives.Count)." }
    $archiveById = @{}
    foreach ($archive in $archives) {
        $id = $archive.BaseName -replace '\.0\.1\.0-preview\.1$',''
        if ($id -notmatch '^Mosaica\.' -or $packageSpecs.Id -notcontains $id) { throw "Unexpected generated archive: $($archive.Name)" }
        if ($archiveById.ContainsKey($id)) { throw "Duplicate generated archive: $id" }
        $archiveById[$id] = $archive
        Copy-Item -LiteralPath $archive.FullName -Destination (Join-Path $localFeed $archive.Name)
    }

    # This network-allowed preseed uses the exact package-only harness project
    # and RID restore graph.  The SDK, rather than an installed shared-runtime
    # list, chooses the runtime-pack versions for this consumer.
    $preseedSource = 'https://api.nuget.org/v3/index.json'
    $seedConfigPath = Join-Path $seedProject 'NuGet.Config'
    $localXml = [Security.SecurityElement]::Escape($localFeed)
    $preseedXml = [Security.SecurityElement]::Escape($preseedSource)
    $preseedConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="mosaica-local" value="$localXml" />
    <add key="nuget.org-preseed" value="$preseedXml" protocolVersion="3" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="mosaica-local"><package pattern="Mosaica.*" /></packageSource>
    <packageSource key="nuget.org-preseed"><package pattern="*" /></packageSource>
  </packageSourceMapping>
  <auditSources><clear /></auditSources>
</configuration>
"@
    [IO.File]::WriteAllText($seedConfigPath, $preseedConfig, [Text.UTF8Encoding]::new($false))
    $seedProjectFile = Join-Path $seedProject $harnessProjectName
    Copy-Item -LiteralPath (Join-Path $harnessSource $harnessProjectName) -Destination $seedProjectFile
    $env:USERPROFILE = $seedProfile
    $env:DOTNET_CLI_HOME = $seedDotNetHome
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $env:NUGET_PACKAGES = $sourceCache
    $env:APPDATA = $seedAppData
    $env:LOCALAPPDATA = $seedAppData
    try {
        Invoke-DotNet @('restore', $seedProjectFile, '--configfile', $seedConfigPath, '--packages', $sourceCache, '--runtime', $RuntimeIdentifier, '--force', '--no-cache', '-p:NuGetAudit=false', '--nologo') | Out-Null
    }
    finally {
        $env:USERPROFILE = $originalUserProfile
        $env:DOTNET_CLI_HOME = $originalDotNetHome
        $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $originalAddGlobalToolsToPath
        $env:NUGET_PACKAGES = $originalNuGetPackages
        $env:APPDATA = $originalAppData
        $env:LOCALAPPDATA = $originalLocalAppData
    }

    $seedAssetsPath = Join-Path (Join-Path $seedProject 'obj') 'project.assets.json'
    if (-not (Test-Path -LiteralPath $seedAssetsPath -PathType Leaf)) { throw 'The external preseed did not produce project.assets.json.' }
    $seedAssets = Get-Content -Raw -LiteralPath $seedAssetsPath | ConvertFrom-Json
    $seedLibraries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($library in @($seedAssets.libraries.PSObject.Properties | ForEach-Object { [string]$_.Name } | Where-Object { $_ -notmatch '^Mosaica\.' })) {
        if (-not $seedLibraries.Add($library)) { continue }
    }
    # Runtime packs are evaluated by the SDK but are not emitted as ordinary
    # libraries in project.assets.json.  project.nuget.cache records their
    # exact archive paths; merge that evaluated list into the same closure.
    $seedNuGetCachePath = Join-Path (Join-Path $seedProject 'obj') 'project.nuget.cache'
    if (-not (Test-Path -LiteralPath $seedNuGetCachePath -PathType Leaf)) { throw 'The external preseed did not produce project.nuget.cache.' }
    $seedNuGetCache = Get-Content -Raw -LiteralPath $seedNuGetCachePath | ConvertFrom-Json
    foreach ($archivePath in @($seedNuGetCache.expectedPackageFiles)) {
        $archiveText = ([string]$archivePath).Replace('\', '/')
        if ($archiveText -match '(?i)/(?<id>[^/]+)/(?<version>[^/]+)/[^/]+\.nupkg\.sha512$' -and $Matches['id'] -notmatch '^Mosaica\.') {
            $null = $seedLibraries.Add("$($Matches['id'])/$($Matches['version'])")
        }
    }
    if ($seedLibraries.Count -eq 0) { throw 'The external preseed closure is empty.' }
    $runtimePackLibraries = @($seedLibraries | Where-Object { $_ -match '(?i)^Microsoft\.(?:NETCore|AspNetCore|WindowsDesktop)\.App\.Runtime\.[^/]+/\d' })
    if ($runtimePackLibraries.Count -eq 0) { throw 'The preseed restore evaluated no runtime pack for the requested RID.' }
    if ($runtimePackLibraries | Where-Object { $_ -notmatch ('(?i)^Microsoft\.(?:NETCore|AspNetCore|WindowsDesktop)\.App\.Runtime\.' + [regex]::Escape($RuntimeIdentifier) + '/') }) {
        throw "The preseed closure contains a runtime pack for a different RID than $RuntimeIdentifier."
    }
    $runtimePackSpecs = @($runtimePackLibraries | ForEach-Object {
        $separator = $_.LastIndexOf('/')
        if ($separator -le 0 -or $separator -ge ($_.Length - 1)) { throw "Invalid runtime pack identity: $_" }
        [pscustomobject]@{ Id = $_.Substring(0, $separator); Version = $_.Substring($separator + 1) }
    })
    $externalQueue = [Collections.Generic.Queue[object]]::new()
    foreach ($library in $seedLibraries) {
        $separator = $library.LastIndexOf('/')
        if ($separator -le 0 -or $separator -ge ($library.Length - 1)) { throw "Invalid preseed library identity: $library" }
        $externalQueue.Enqueue([pscustomobject]@{ Id = $library.Substring(0, $separator); Version = $library.Substring($separator + 1) })
    }
    foreach ($runtimePack in $runtimePackSpecs) {
        $runtimePackageRoot = Join-Path (Join-Path $sourceCache $runtimePack.Id.ToLowerInvariant()) $runtimePack.Version
        $runtimeArchivePath = Join-Path $runtimePackageRoot "$($runtimePack.Id.ToLowerInvariant()).$($runtimePack.Version).nupkg"
        if (-not (Test-Path -LiteralPath $runtimeArchivePath -PathType Leaf)) {
            throw "The preseed restore omitted evaluated runtime pack: $($runtimePack.Id) $($runtimePack.Version)"
        }
        $runtimePackArchive = Resolve-CachedArchive $runtimePack.Id "[$($runtimePack.Version)]" $sourceCache
        if ($null -eq $runtimePackArchive) { throw "The preseed runtime pack archive is missing: $($runtimePack.Id)" }
    }
    $cacheRoot = $sourceCache
    $externalSeen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    while ($externalQueue.Count -gt 0) {
        $dependency = $externalQueue.Dequeue()
        $cached = Resolve-CachedArchive $dependency.Id $dependency.Version $cacheRoot
        $key = "$($cached.Id)|$($cached.Version)"
        if (-not $externalSeen.Add($key)) { continue }
        Copy-Item -LiteralPath $cached.Path -Destination (Join-Path $externalFeed ([IO.Path]::GetFileName($cached.Path)))
    }
    if ($externalSeen.Count -eq 0) { throw 'The external dependency closure is empty.' }

    $localXml = [Security.SecurityElement]::Escape($localFeed)
    $externalXml = [Security.SecurityElement]::Escape($externalFeed)
    $nugetConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="mosaica-local" value="$localXml" />
    <add key="external-seed" value="$externalXml" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="mosaica-local"><package pattern="Mosaica.*" /></packageSource>
    <packageSource key="external-seed"><package pattern="*" /></packageSource>
  </packageSourceMapping>
  <auditSources><clear /></auditSources>
</configuration>
"@
    $configPath = Join-Path $consumer 'NuGet.Config'
    [IO.File]::WriteAllText($configPath, $nugetConfig, [Text.UTF8Encoding]::new($false))

    foreach ($sourceFile in @('Mosaica.UI.Avalonia.RuntimeHarness.csproj', 'Program.cs', 'SyntheticMapContent.cs')) {
        Copy-Item -LiteralPath (Join-Path $harnessSource $sourceFile) -Destination (Join-Path $consumer $sourceFile)
    }
    $consumerProject = Join-Path $consumer $harnessProjectName
    $globalXml = [Security.SecurityElement]::Escape($globalPackages)
    $projectText = [IO.File]::ReadAllText($consumerProject)
    if ($projectText -match '(?i)<\s*ProjectReference\b|<\s*InternalsVisibleTo\b') { throw 'The package-only harness contains a repository boundary escape.' }
    if ($projectText -notmatch '<IsPackable>\s*false\s*</IsPackable>' -or $projectText -notmatch '<IsPublishable>\s*false\s*</IsPublishable>') { throw 'The harness must be non-packable and non-publishable.' }
    if ($projectText -notmatch 'Version="0\.1\.0-preview\.1"') { throw 'The harness Mosaica package version is not exact.' }

    $isolatedProfile = Join-Path $probeRoot 'user-profile'
    $isolatedDotNetHome = Join-Path $probeRoot 'dotnet-home'
    [IO.Directory]::CreateDirectory($isolatedProfile) | Out-Null
    [IO.Directory]::CreateDirectory($isolatedDotNetHome) | Out-Null
    $env:USERPROFILE = $isolatedProfile
    $env:DOTNET_CLI_HOME = $isolatedDotNetHome
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $env:NUGET_PACKAGES = $globalPackages
    $env:APPDATA = $isolatedAppData
    $env:LOCALAPPDATA = $isolatedAppData

    Invoke-DotNet @('restore', $consumerProject, '--configfile', $configPath, '--packages', $globalPackages, '--runtime', $RuntimeIdentifier, '--no-cache', '-p:NuGetAudit=false', '-p:DisableImplicitLibraryPacksFolder=true', '--nologo') | Out-Null
    Invoke-DotNet @('build', $consumerProject, '--configuration', 'Release', '--no-restore', '-p:DisableImplicitLibraryPacksFolder=true', '--nologo') | Out-Null

    $assetsPath = Join-Path (Join-Path $consumer 'obj') 'project.assets.json'
    if (-not (Test-Path -LiteralPath $assetsPath -PathType Leaf)) { throw 'The isolated restore did not produce project.assets.json.' }
    $assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json
    $libraries = @($assets.libraries.PSObject.Properties.Name)
    $mosaicaLibraries = @($libraries | Where-Object { $_ -like 'Mosaica.*/*' })
    if ($mosaicaLibraries.Count -ne 14) { throw "The package restore graph contains $($mosaicaLibraries.Count) Mosaica libraries, expected 14." }
    $restoreSourceComparer = Get-RestoreSourceComparer
    foreach ($library in $mosaicaLibraries) {
        if ($library -notmatch '/0\.1\.0-preview\.1$') { throw "Mosaica package version drift: $library" }
        $parts = $library.Split('/')
        $id = $parts[0]
        $archivePath = Join-Path $localFeed "$id.$version.nupkg"
        $cacheDirectory = Join-Path (Join-Path $globalPackages $id.ToLowerInvariant()) $parts[1]
        $metadataPath = Join-Path $cacheDirectory '.nupkg.metadata'
        $cachedArchive = Join-Path $cacheDirectory "$($id.ToLowerInvariant()).$($parts[1]).nupkg"
        if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf) -or -not (Test-Path -LiteralPath $cachedArchive -PathType Leaf)) { throw "Isolated cache is missing $library." }
        $metadata = Get-Content -Raw -LiteralPath $metadataPath | ConvertFrom-Json
        $metadataSource = [string]$metadata.source
        if (Test-RestoreSourceCredential $metadataSource -or Test-RestoreSourceNetwork $metadataSource) { throw "Restore source drift for $library." }
        if (-not $restoreSourceComparer.Equals((Normalize-RestoreSource $metadataSource), (Normalize-RestoreSource $localFeed))) { throw "Restore source drift for $library." }
        $generatedHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $restoredHash = (Get-FileHash -LiteralPath $cachedArchive -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($generatedHash -ne $restoredHash) { throw "Archive hash drift for $library." }
    }
    $restoreSources = @(Get-RestoreSourceValues $assets.project.restore.sources)
    $credentialSources = @($restoreSources | Where-Object { Test-RestoreSourceCredential $_ })
    if ($credentialSources.Count -gt 0) {
        throw "The desktop probe restore source contains credentials. actual=$(Join-RestoreSourceDiagnostics $restoreSources)"
    }
    $unexpectedNetworkSources = @($restoreSources | Where-Object { Test-RestoreSourceNetwork $_ })
    if ($unexpectedNetworkSources.Count -gt 0) {
        throw "The desktop probe restore used a network source. actual=$(Join-RestoreSourceDiagnostics $restoreSources)"
    }
    $normalizedRestoreSources = @($restoreSources | ForEach-Object { Normalize-RestoreSource $_ })
    $expectedRestoreSources = @((Normalize-RestoreSource $localFeed), (Normalize-RestoreSource $externalFeed))
    $normalizedSourceSet = [Collections.Generic.HashSet[string]]::new($restoreSourceComparer)
    foreach ($normalizedSource in $normalizedRestoreSources) { $null = $normalizedSourceSet.Add($normalizedSource) }
    $expectedSourceSet = [Collections.Generic.HashSet[string]]::new($restoreSourceComparer)
    foreach ($expectedSource in $expectedRestoreSources) { $null = $expectedSourceSet.Add($expectedSource) }
    $missingSources = @($expectedRestoreSources | Where-Object { -not $normalizedSourceSet.Contains($_) })
    $extraSources = @($normalizedRestoreSources | Where-Object { -not $expectedSourceSet.Contains($_) })
    $duplicateSources = $normalizedSourceSet.Count -ne $normalizedRestoreSources.Count
    if ($normalizedRestoreSources.Count -ne 2 -or $duplicateSources -or $missingSources.Count -gt 0 -or $extraSources.Count -gt 0) {
        throw "The isolated restore did not use the exact two generated sources. actual=$(Join-RestoreSourceDiagnostics $restoreSources) normalized=$($normalizedRestoreSources -join ' | ') expected=$($expectedRestoreSources -join ' | ')"
    }
    $restoreSourcesObserved = $normalizedRestoreSources

    $publish = Join-Path $consumer 'publish'
    Invoke-DotNet @('publish', $consumerProject, '--configuration', 'Release', '--runtime', $RuntimeIdentifier, '--self-contained', 'false', '--no-restore', '-p:IsPublishable=true', '--output', $publish, '--nologo') | Out-Null
    $deps = Get-ChildItem -LiteralPath $publish -File -Filter '*.deps.json' | Select-Object -First 1
    if ($null -eq $deps) { throw 'Framework-dependent publish did not produce a deps.json.' }
    $depsDocument = Get-Content -Raw -LiteralPath $deps.FullName | ConvertFrom-Json
    $runtimeTargetName = [string]$depsDocument.runtimeTarget.name
    if ([String]::IsNullOrWhiteSpace($runtimeTargetName) -or $runtimeTargetName -notmatch ("/" + [regex]::Escape($RuntimeIdentifier) + "$") ) {
        throw "Publish deps.json has no runtime target for $RuntimeIdentifier."
    }
    $targetProperty = $depsDocument.targets.PSObject.Properties[$runtimeTargetName]
    if ($null -eq $targetProperty) { throw "Publish deps.json target is missing: $runtimeTargetName" }
    $targetLibraries = @($targetProperty.Value.PSObject.Properties)
    if (-not ($targetLibraries.Name | Where-Object { $_ -match '(?i)^Avalonia(?:\.|/)' })) {
        throw 'Publish deps.json runtime target does not include an Avalonia library.'
    }
    if (-not ($targetLibraries.Name | Where-Object { $_ -match '(?i)SkiaSharp' })) {
        throw 'Publish deps.json runtime target does not include a SkiaSharp library.'
    }

    $nativeAssetFiles = @()
    foreach ($libraryProperty in $targetLibraries) {
        $nativeProperty = $libraryProperty.Value.PSObject.Properties['native']
        if ($null -eq $nativeProperty) { continue }
        foreach ($assetProperty in @($nativeProperty.Value.PSObject.Properties)) {
            $assetPath = ([string]$assetProperty.Name).Replace('\', '/')
            if ([IO.Path]::IsPathRooted($assetPath) -or $assetPath -match '(^|/)\.\.(?:/|$)') {
                throw "Native asset path escapes the package root: $assetPath"
            }
            $assetRid = Get-NativeAssetRid $assetPath
            if (-not (Test-NativeAssetRidCompatible $RuntimeIdentifier $assetRid)) {
                throw "Native asset RID is not compatible with ${RuntimeIdentifier}: $assetPath"
            }
            $leaf = [IO.Path]::GetFileName($assetPath)
            if ([String]::IsNullOrWhiteSpace($leaf)) { throw "Native asset has no file name: $assetPath" }
            if (-not (Test-Path -LiteralPath $publish -PathType Container)) { throw "Publish directory is missing: $publish" }
            $resolved = @(Get-ChildItem -LiteralPath $publish -File -Recurse -ErrorAction Stop | Where-Object { $_.Name -eq $leaf })
            if ($resolved.Count -eq 0) { throw "Published native asset is missing: $assetPath" }
            $nativeAssetFiles += [pscustomobject]@{
                Library = [string]$libraryProperty.Name
                Asset = $assetPath
                AssetRid = $assetRid
                PublishedPath = [string]$resolved[0].FullName
            }
        }
    }
    if ($nativeAssetFiles.Count -eq 0) { throw "Publish deps.json contains no native assets for $RuntimeIdentifier." }
    if (-not ($nativeAssetFiles | Where-Object { $_.Library -match '(?i)SkiaSharp' -or $_.Asset -match '(?i)skia' })) {
        throw "Publish deps.json did not resolve a SkiaSharp native asset for $RuntimeIdentifier."
    }
    $nativeAssetsResolved = $true

    $recordPath = Join-Path $consumer 'semantic-record.json'
    $env:MOSAICA_DESKTOP_PROBE_RECORD = $recordPath
    if ($UseXvfb) {
        $runOutput = @(& xvfb-run --auto-servernum --server-args '-screen 0 1280x1024x24' $dotnetCommand (Join-Path $publish 'Mosaica.UI.Avalonia.RuntimeHarness.dll') 2>&1)
    }
    else {
        $runOutput = @(& $dotnetCommand (Join-Path $publish 'Mosaica.UI.Avalonia.RuntimeHarness.dll') 2>&1)
    }
    $runExitCode = $LASTEXITCODE
    if (-not (Test-Path -LiteralPath $recordPath -PathType Leaf)) {
        throw "The runtime harness did not emit its semantic record (exit=$runExitCode).`n$($runOutput -join [Environment]::NewLine)"
    }
    Copy-Item -LiteralPath $recordPath -Destination (Join-Path $output 'semantic-record.json')
    $record = Get-Content -Raw -LiteralPath $recordPath | ConvertFrom-Json
    $requiredRecordProperties = @('SchemaVersion', 'PackageVersion', 'RuntimeIdentifier', 'WindowAttached', 'PublicControlComposition', 'PresentationCallbacks', 'NonBackgroundPixels', 'MarkerPixels', 'PolylinePixels', 'PolygonPixels', 'AttributionRegionChangedPixels', 'CameraFrameChangedPixels', 'MarkerObserved', 'PolylineObserved', 'PolygonObserved', 'AttributionVisualObserved', 'BeforeRevision', 'AfterRevision', 'BeforePresentationCallbacks', 'AfterPresentationCallbacks', 'BeforePresentationSequence', 'AfterPresentationSequence', 'OverlayPresentations', 'PanApplied', 'FractionalZoomApplied', 'CleanupCompleted', 'ExitCode', 'Errors')
    foreach ($property in $requiredRecordProperties) {
        if ($null -eq $record.PSObject.Properties[$property]) { throw "Semantic record is missing measured property: $property" }
    }
    if ($runExitCode -ne 0 -or [int]$record.ExitCode -ne 0) { throw "Runtime harness failed with exit=$runExitCode recordExit=$($record.ExitCode).`n$($runOutput -join [Environment]::NewLine)" }
    if (-not (Test-RuntimeIdentifierCompatible $RuntimeIdentifier ([string]$record.RuntimeIdentifier))) {
        throw "Runtime harness RID mismatch: requested=$RuntimeIdentifier observed=$($record.RuntimeIdentifier)."
    }
    $overlaySamples = @($record.OverlayPresentations)
    if ($overlaySamples.Count -ne 3) { throw "Runtime harness emitted $($overlaySamples.Count) overlay presentation samples, expected 3." }
    foreach ($sample in $overlaySamples) {
        if ([int]$sample.AfterCallbacks -le [int]$sample.BeforeCallbacks -or [uint64]$sample.AfterSequence -le [uint64]$sample.BeforeSequence) {
            throw "Overlay presentation did not advance for $($sample.Kind)."
        }
    }
    if (-not [bool]$record.WindowAttached -or -not [bool]$record.PublicControlComposition -or [int]$record.PresentationCallbacks -le 0 -or [int]$record.NonBackgroundPixels -le 0 -or [int]$record.MarkerPixels -le 0 -or [int]$record.PolylinePixels -le 0 -or [int]$record.PolygonPixels -le 0 -or [int]$record.AttributionRegionChangedPixels -le 0 -or -not [bool]$record.MarkerObserved -or -not [bool]$record.PolylineObserved -or -not [bool]$record.PolygonObserved -or -not [bool]$record.AttributionVisualObserved -or -not [bool]$record.PanApplied -or -not [bool]$record.FractionalZoomApplied -or [uint64]$record.AfterRevision -le [uint64]$record.BeforeRevision -or [int]$record.AfterPresentationCallbacks -le [int]$record.BeforePresentationCallbacks -or [uint64]$record.AfterPresentationSequence -le [uint64]$record.BeforePresentationSequence -or -not [bool]$record.CleanupCompleted) {
        throw 'The runtime harness semantic observation did not satisfy the desktop contract.'
    }

    $summary = [ordered]@{
        schemaVersion = 1
        packageVersion = $version
        repositoryHead = $head
        runtimeIdentifier = $RuntimeIdentifier
        runtimeIdentifierObserved = [string]$record.RuntimeIdentifier
        localPackageCount = $archives.Count
        restoredMosaicaPackageCount = $mosaicaLibraries.Count
        externalPackageCount = $externalSeen.Count
        preseedSource = $preseedSource
        preseedSourceCache = 'fresh-job-owned-source-cache'
        preseedRuntimePackCount = $runtimePackSpecs.Count
        preseedRuntimePacks = @($runtimePackSpecs | ForEach-Object { "$($_.Id)/$($_.Version)" })
        offlineRestore = 'exact-two-feeds-no-cache'
        restoreSourcesObserved = $restoreSourcesObserved
        nativeAssetsResolved = $nativeAssetsResolved
        nativeAssetFiles = $nativeAssetFiles.Count
        overlayPresentationSamples = $overlaySamples.Count
        trimming = 'not-tested'
        nativeAot = 'not-tested'
        semanticRecord = 'semantic-record.json'
        harnessExitCode = [int]$record.ExitCode
    }
    $summaryJson = ($summary | ConvertTo-Json -Depth 6) -replace "`r`n", "`n" -replace "`r", "`n"
    [IO.File]::WriteAllText((Join-Path $output 'desktop-probe-summary.json'), $summaryJson + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output "desktop probe verified: rid=$RuntimeIdentifier packages=14 restored=14 external=$($externalSeen.Count) semantic=passed trimming=not-tested nativeAot=not-tested"
}
finally {
    $env:USERPROFILE = $originalUserProfile
    $env:DOTNET_CLI_HOME = $originalDotNetHome
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $originalAddGlobalToolsToPath
    $env:NUGET_PACKAGES = $originalNuGetPackages
    $env:APPDATA = $originalAppData
    $env:LOCALAPPDATA = $originalLocalAppData
    $env:AVALONIA_TELEMETRY_OPTOUT = $originalTelemetry
    Remove-Item Env:MOSAICA_DESKTOP_PROBE_RECORD -ErrorAction SilentlyContinue
    if ($probeRootCreated -and (Test-Path -LiteralPath $probeRoot -PathType Container)) {
        Remove-Item -LiteralPath $probeRoot -Recurse -Force
    }
}
