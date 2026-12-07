[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateNotNullOrEmpty()]
    [string] $OutputDirectory,
    # Hidden pipeline sentinel: the only user-facing argument remains
    # OutputDirectory, while pipeline input is rejected before any work.
    [Parameter(ValueFromPipeline = $true, DontShow = $true)]
    [object] $PipelineInput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$version = '0.1.0-preview.1'
$scriptPath = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
$engDirectory = [IO.Path]::GetDirectoryName($scriptPath)
$repositoryRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($engDirectory, '..'))
$canonicalScript = [IO.Path]::Combine($repositoryRoot, 'eng', 'pack-local-release-candidate.ps1')

if (-not [String]::Equals($scriptPath, $canonicalScript, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The local release candidate must be run from the canonical repository script path.'
}
$extraArguments = Get-Variable -Name args -ErrorAction SilentlyContinue
if ($PSBoundParameters.ContainsKey('PipelineInput') -or $PSBoundParameters.Count -ne 1 -or ($null -ne $extraArguments -and $extraArguments.Value.Count -ne 0)) {
    throw 'Only -OutputDirectory is accepted by the canonical local release candidate script.'
}

$packageSpecs = @(
    [pscustomobject]@{ Id = 'Mosaica.Core'; Project = 'src/Mosaica.Core/Mosaica.Core.csproj'; Dependencies = @() },
    [pscustomobject]@{ Id = 'Mosaica.Core.Http'; Project = 'src/Mosaica.Core.Http/Mosaica.Core.Http.csproj'; Dependencies = @('Mosaica.Core') },
    [pscustomobject]@{ Id = 'Mosaica.Style'; Project = 'src/Mosaica.Style/Mosaica.Style.csproj'; Dependencies = @('Mosaica.Core') },
    [pscustomobject]@{ Id = 'Mosaica.Style.Http'; Project = 'src/Mosaica.Style.Http/Mosaica.Style.Http.csproj'; Dependencies = @('Mosaica.Core', 'Mosaica.Style') },
    [pscustomobject]@{ Id = 'Mosaica.Rendering'; Project = 'src/Mosaica.Rendering/Mosaica.Rendering.csproj'; Dependencies = @('Mosaica.Core', 'Mosaica.Style') },
    [pscustomobject]@{ Id = 'Mosaica.Rendering.Skia'; Project = 'src/Mosaica.Rendering.Skia/Mosaica.Rendering.Skia.csproj'; Dependencies = @('Mosaica.Rendering') },
    [pscustomobject]@{ Id = 'Mosaica.Hosting.Skia'; Project = 'src/Mosaica.Hosting.Skia/Mosaica.Hosting.Skia.csproj'; Dependencies = @('Mosaica.Control', 'Mosaica.Control.Http', 'Mosaica.Control.PmTiles', 'Mosaica.Core', 'Mosaica.PmTiles.Http', 'Mosaica.PmTiles.Io', 'Mosaica.Style', 'Mosaica.Rendering', 'Mosaica.Rendering.Skia') },
    [pscustomobject]@{ Id = 'Mosaica.Control'; Project = 'src/Mosaica.Control/Mosaica.Control.csproj'; Dependencies = @('Mosaica.Core', 'Mosaica.Style', 'Mosaica.Rendering') },
    [pscustomobject]@{ Id = 'Mosaica.Control.Http'; Project = 'src/Mosaica.Control.Http/Mosaica.Control.Http.csproj'; Dependencies = @('Mosaica.Control', 'Mosaica.Style.Http', 'Mosaica.Core.Http') },
    [pscustomobject]@{ Id = 'Mosaica.Control.PmTiles'; Project = 'src/Mosaica.Control.PmTiles/Mosaica.Control.PmTiles.csproj'; Dependencies = @('Mosaica.Control', 'Mosaica.PmTiles') },
    [pscustomobject]@{ Id = 'Mosaica.PmTiles'; Project = 'src/Mosaica.PmTiles/Mosaica.PmTiles.csproj'; Dependencies = @('Mosaica.Core') },
    [pscustomobject]@{ Id = 'Mosaica.PmTiles.Io'; Project = 'src/Mosaica.PmTiles.Io/Mosaica.PmTiles.Io.csproj'; Dependencies = @('Mosaica.PmTiles') },
    [pscustomobject]@{ Id = 'Mosaica.PmTiles.Http'; Project = 'src/Mosaica.PmTiles.Http/Mosaica.PmTiles.Http.csproj'; Dependencies = @('Mosaica.PmTiles') },
    [pscustomobject]@{ Id = 'Mosaica.UI.Avalonia'; Project = 'src/Mosaica.UI.Avalonia/Mosaica.UI.Avalonia.csproj'; Dependencies = @('Mosaica.Core', 'Mosaica.Rendering', 'Mosaica.Rendering.Skia', 'Mosaica.Hosting.Skia', 'Mosaica.Style', 'Mosaica.Control') }
)
$packageIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($spec in $packageSpecs) {
    if (-not $packageIds.Add($spec.Id)) { throw "Duplicate package specification: $($spec.Id)" }
}
if ($packageSpecs.Count -ne 14) { throw "Expected exactly fourteen package specifications, observed $($packageSpecs.Count)." }

# This is an independent release-policy manifest.  It deliberately does not
# derive expected values from the evaluated project: evaluation is the thing
# being audited for drift.  Empty strings mean that the metadata is omitted
# from the PackageReference (the NuGet default), while Grpc.Tools is explicitly
# private/build-only and must never reach a consumer nuspec.
$externalManifest = @{
    'Mosaica.Core' = @(
        [pscustomobject]@{ Id = 'Google.Protobuf'; Version = '3.35.1'; PrivateAssets = ''; IncludeAssets = '' },
        [pscustomobject]@{ Id = 'Grpc.Tools'; Version = '2.83.0'; PrivateAssets = 'All'; IncludeAssets = '' }
    )
    'Mosaica.Core.Http' = @()
    'Mosaica.Style' = @()
    'Mosaica.Style.Http' = @()
    'Mosaica.Rendering' = @()
    'Mosaica.Rendering.Skia' = @(
        [pscustomobject]@{ Id = 'SkiaSharp'; Version = '3.119.4'; PrivateAssets = ''; IncludeAssets = '' }
    )
    'Mosaica.Hosting.Skia' = @()
    'Mosaica.Control' = @()
    'Mosaica.Control.Http' = @()
    'Mosaica.Control.PmTiles' = @()
    'Mosaica.PmTiles' = @()
    'Mosaica.PmTiles.Io' = @()
    'Mosaica.PmTiles.Http' = @()
    'Mosaica.UI.Avalonia' = @(
        [pscustomobject]@{ Id = 'Avalonia'; Version = '12.1.1'; PrivateAssets = ''; IncludeAssets = '' },
        [pscustomobject]@{ Id = 'Avalonia.Desktop'; Version = '12.1.1'; PrivateAssets = ''; IncludeAssets = '' },
        [pscustomobject]@{ Id = 'Avalonia.Skia'; Version = '12.1.1'; PrivateAssets = ''; IncludeAssets = '' },
        [pscustomobject]@{ Id = 'SkiaSharp'; Version = '3.119.4'; PrivateAssets = ''; IncludeAssets = '' }
    )
}
if ($externalManifest.Count -ne $packageSpecs.Count) { throw 'External dependency manifest does not cover exactly fourteen packages.' }
$manifestIds = @($externalManifest.Keys | Sort-Object)
$specIds = @($packageSpecs | ForEach-Object { $_.Id } | Sort-Object)
if (($manifestIds -join "`n") -cne ($specIds -join "`n")) {
    throw "External dependency manifest IDs do not exactly match package specifications: expected $($specIds -join ', '), actual $($manifestIds -join ', ')"
}

function Get-FullPath([string] $path) {
    return [IO.Path]::GetFullPath($path)
}

function Normalize-LocalSource([string] $source) {
    if ([String]::IsNullOrWhiteSpace($source)) { throw 'NuGet restore source is empty.' }
    $value = $source.Trim()
    if ($value -match '(?i)^file://') {
        try { $value = ([Uri]$value).LocalPath }
        catch { throw "Invalid local NuGet source URI: $source" }
    }
    if ($value -match '(?i)^[a-z][a-z0-9+.-]*://') {
        throw "Network NuGet source is not allowed: $source"
    }
    return (Get-FullPath $value).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
}

function Test-IsWithin([string] $parent, [string] $candidate) {
    $parentPath = (Get-FullPath $parent).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $candidatePath = Get-FullPath $candidate
    return $candidatePath.StartsWith($parentPath, [StringComparison]::OrdinalIgnoreCase)
}

$output = Get-FullPath $OutputDirectory
if (-not [IO.Path]::IsPathFullyQualified($OutputDirectory)) {
    throw 'OutputDirectory must be an absolute path.'
}
if ([String]::Equals($output, $repositoryRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory cannot be the repository root.'
}
$artifactsRoot = Get-FullPath ([IO.Path]::Combine($repositoryRoot, 'artifacts'))
if (Test-IsWithin $repositoryRoot $output -and -not (
        [String]::Equals($output, $artifactsRoot, [StringComparison]::OrdinalIgnoreCase) -or
        (Test-IsWithin $artifactsRoot $output))) {
    throw 'An in-repository output is allowed only beneath the ignored artifacts directory.'
}
if (-not [IO.Directory]::Exists($output)) {
    [IO.Directory]::CreateDirectory($output) | Out-Null
}
if (@([IO.Directory]::EnumerateFileSystemEntries($output)).Count -ne 0) {
    throw 'OutputDirectory must exist and be empty.'
}

function Invoke-DotNet([string[]] $arguments) {
    if ($arguments.Count -eq 0 -or $arguments[0] -notin @('pack', 'restore', 'build', 'msbuild')) {
        throw 'Only the allowlisted dotnet pack/restore/build/msbuild operations are permitted.'
    }
    Assert-DotNetArguments $arguments
    $captured = @(& dotnet @arguments 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($arguments -join ' ') failed with exit code $LASTEXITCODE.`n$($captured -join [Environment]::NewLine)"
    }
    return $captured
}

function Assert-DotNetArguments([string[]] $arguments) {
    if ($arguments.Count -lt 2) { throw 'dotnet invocation is missing its project.' }
    $verb = $arguments[0]
    $project = Get-FullPath $arguments[1]
    $packageProjects = @($packageSpecs | ForEach-Object { Get-FullPath (Join-Path $repositoryRoot $_.Project) })
    switch ($verb) {
        'msbuild' {
            $ok = $arguments.Count -eq 4
            $ok = $ok -and $arguments[2] -ceq '-nologo'
            $ok = $ok -and $arguments[3] -ceq '-getItem:PackageReference'
            $ok = $ok -and ($packageProjects -contains $project)
            if (-not $ok) {
                throw 'msbuild PackageReference evaluation arguments are not canonical.'
            }
        }
        'pack' {
            $ok = $arguments.Count -eq 15
            $ok = $ok -and ($packageProjects -contains $project)
            $ok = $ok -and $arguments[2] -ceq '--configuration'
            $ok = $ok -and $arguments[3] -ceq 'Release'
            $ok = $ok -and $arguments[4] -ceq '--no-restore'
            $ok = $ok -and $arguments[5] -ceq '--output'
            $ok = $ok -and (Get-FullPath $arguments[6]) -ceq $output
            $ok = $ok -and $arguments[7] -ceq '--nologo'
            $ok = $ok -and $arguments[8] -ceq "-p:PackageVersion=$version"
            $ok = $ok -and $arguments[9] -ceq "-p:RepositoryCommit=$head"
            $ok = $ok -and $arguments[10] -ceq '-p:IncludeSymbols=true'
            $ok = $ok -and $arguments[11] -ceq '-p:SymbolPackageFormat=snupkg'
            $ok = $ok -and $arguments[12] -ceq "-p:PackageReleaseNotes=$releaseNotesUrl"
            $ok = $ok -and $arguments[13] -ceq '-p:PublishRepositoryUrl=true'
            $ok = $ok -and $arguments[14] -ceq '-p:EmbedUntrackedSources=true'
            if (-not $ok) {
                throw 'dotnet pack arguments are not canonical.'
            }
        }
        'restore' {
            $ok = $arguments.Count -eq 9
            $ok = $ok -and $project -ceq (Get-FullPath $consumerProject)
            $ok = $ok -and $arguments[2] -ceq '--configfile'
            $ok = $ok -and (Get-FullPath $arguments[3]) -ceq (Get-FullPath $configPath)
            $ok = $ok -and $arguments[4] -ceq '--packages'
            $ok = $ok -and (Get-FullPath $arguments[5]) -ceq (Get-FullPath $globalPackages)
            $ok = $ok -and $arguments[6] -ceq '--no-cache'
            $ok = $ok -and $arguments[7] -ceq '-p:NuGetAudit=false'
            $ok = $ok -and $arguments[8] -ceq '--nologo'
            if (-not $ok) {
                throw 'dotnet restore arguments are not canonical.'
            }
        }
        'build' {
            $ok = $arguments.Count -eq 4
            $ok = $ok -and $project -ceq (Get-FullPath $consumerProject)
            $ok = $ok -and $arguments[2] -ceq '--no-restore'
            $ok = $ok -and $arguments[3] -ceq '--nologo'
            if (-not $ok) {
                throw 'dotnet build arguments are not canonical.'
            }
        }
        default { throw "Unsupported dotnet verb: $verb" }
    }
}

function Get-EvaluatedPackageReferences([string] $projectPath) {
    # MSBuild's evaluated item output is the source of truth for direct package
    # inputs.  In particular, do not infer the consumer graph from a generated
    # nuspec: PrivateAssets/IncludeAssets can intentionally remove a build-only
    # package from that nuspec.
    $captured = @(Invoke-DotNet @('msbuild', $projectPath, '-nologo', '-getItem:PackageReference'))
    $jsonText = ($captured -join [Environment]::NewLine)
    $jsonStart = $jsonText.IndexOf('{')
    $jsonEnd = $jsonText.LastIndexOf('}')
    if ($jsonStart -lt 0 -or $jsonEnd -le $jsonStart) {
        throw "Evaluated PackageReference output is missing JSON for $projectPath"
    }
    try { $document = $jsonText.Substring($jsonStart, $jsonEnd - $jsonStart + 1) | ConvertFrom-Json }
    catch { throw "Evaluated PackageReference output is not valid JSON for $projectPath" }
    $items = if ($null -ne $document.Items -and $null -ne $document.Items.PackageReference) {
        @($document.Items.PackageReference)
    }
    else { @() }
    return @($items | ForEach-Object {
        if ([String]::IsNullOrWhiteSpace([string]$_.Identity)) {
            throw "Evaluated PackageReference has no identity for $projectPath"
        }
        if ([String]::IsNullOrWhiteSpace([string]$_.Version)) {
            throw "Evaluated PackageReference has no version for $($_.Identity) in $projectPath"
        }
        [pscustomobject]@{
            Id = [string]$_.Identity
            Version = [string]$_.Version
            PrivateAssets = if ($null -ne $_.PSObject.Properties['PrivateAssets']) { [string]$_.PrivateAssets } else { '' }
            IncludeAssets = if ($null -ne $_.PSObject.Properties['IncludeAssets']) { [string]$_.IncludeAssets } else { '' }
        }
    })
}

function Read-XmlText([string] $path) {
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create($path, $settings)
    try { return [Xml.Linq.XDocument]::Load($reader, [Xml.Linq.LoadOptions]::PreserveWhitespace) }
    finally { $reader.Dispose() }
}

function Read-Nuspec([string] $archivePath) {
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $entry = @($archive.Entries | Where-Object { $_.FullName -match '(?i)\.nuspec$' })
        if ($entry.Count -ne 1) { throw "Archive must contain exactly one nuspec: ${archivePath}" }
        $reader = [IO.StreamReader]::new($entry[0].Open(), [Text.UTF8Encoding]::new($false, $true), $true)
        try { return [Xml.Linq.XDocument]::Parse($reader.ReadToEnd(), [Xml.Linq.LoadOptions]::PreserveWhitespace) }
        finally { $reader.Dispose() }
    }
    finally { $archive.Dispose() }
}

function Get-NuspecMetadata([Xml.Linq.XDocument] $document) {
    $metadata = $document.Descendants() | Where-Object { $_.Name.LocalName -eq 'metadata' } | Select-Object -First 1
    if ($null -eq $metadata) { throw 'nuspec metadata is missing.' }
    return $metadata
}

function Get-NuspecDependencies([Xml.Linq.XDocument] $document) {
    $metadata = Get-NuspecMetadata $document
    $dependencies = $metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'dependencies' } | Select-Object -First 1
    if ($null -eq $dependencies) { return @() }
    $groups = @($dependencies.Elements() | Where-Object { $_.Name.LocalName -eq 'group' })
    $selectedGroups = @()
    if ($groups.Count -gt 0) {
        $exact = @($groups | Where-Object {
            $attribute = $_.Attribute('targetFramework')
            $null -ne $attribute -and [String]::Equals($attribute.Value, 'net10.0', [StringComparison]::OrdinalIgnoreCase)
        })
        if ($exact.Count -gt 0) {
            $selectedGroups = $exact
        }
        else {
            # NuGet resolves a net10 consumer against the nearest generic
            # framework group when a package predates net10.  Select only
            # generic netX.Y groups (not platform-specific groups) so the
            # offline seed remains the same dependency graph as the consumer.
            $generic = @($groups | ForEach-Object {
                $attribute = $_.Attribute('targetFramework')
                if ($null -eq $attribute) { return }
                $match = [Regex]::Match($attribute.Value, '^net(?<major>\d+)(?:\.(?<minor>\d+))?$', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
                if (-not $match.Success) { return }
                $major = [int]$match.Groups['major'].Value
                $minor = if ($match.Groups['minor'].Success) { [int]$match.Groups['minor'].Value } else { 0 }
                if ($major -gt 10) { return }
                [pscustomobject]@{ Group = $_; Version = [Version]::new($major, $minor) }
            } | Where-Object { $null -ne $_ })
            if ($generic.Count -gt 0) {
                $selectedGroups = @($generic | Sort-Object Version -Descending | Select-Object -First 1 | ForEach-Object { $_.Group })
            }
            else {
                $standard = @($groups | ForEach-Object {
                    $attribute = $_.Attribute('targetFramework')
                    if ($null -eq $attribute) { return }
                    $match = [Regex]::Match($attribute.Value, '^\.NETStandard(?<major>\d+)\.(?<minor>\d+)$', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
                    if (-not $match.Success) { return }
                    [pscustomobject]@{ Group = $_; Version = [Version]::new([int]$match.Groups['major'].Value, [int]$match.Groups['minor'].Value) }
                } | Where-Object { $null -ne $_ })
                if ($standard.Count -gt 0) {
                    $selectedGroups = @($standard | Sort-Object Version -Descending | Select-Object -First 1 | ForEach-Object { $_.Group })
                }
            }
        }
    }
    if ($selectedGroups.Count -eq 0) {
        $selectedGroups = @($dependencies.Elements() | Where-Object {
            $_.Name.LocalName -eq 'group' -and $null -eq $_.Attribute('targetFramework')
        })
    }
    $nodes = if ($selectedGroups.Count -eq 0) {
        @($dependencies.Elements() | Where-Object { $_.Name.LocalName -eq 'dependency' })
    }
    else {
        @($selectedGroups | ForEach-Object { $_.Elements() | Where-Object { $_.Name.LocalName -eq 'dependency' } })
    }
    return @($nodes | ForEach-Object {
        $idAttribute = $_.Attribute('id')
        $versionAttribute = $_.Attribute('version')
        if ($null -eq $idAttribute -or [String]::IsNullOrWhiteSpace($idAttribute.Value)) { throw 'nuspec dependency id is missing.' }
        if ($null -eq $versionAttribute -or [String]::IsNullOrWhiteSpace($versionAttribute.Value)) { throw "nuspec dependency version is missing for $($idAttribute.Value)." }
        [pscustomobject]@{ Id = $idAttribute.Value; Version = $versionAttribute.Value }
    })
}

function Get-ArchiveEntryBytes([IO.Compression.ZipArchiveEntry] $entry) {
    $stream = $entry.Open()
    try {
        $memory = [IO.MemoryStream]::new()
        try { $stream.CopyTo($memory); return $memory.ToArray() }
        finally { $memory.Dispose() }
    }
    finally { $stream.Dispose() }
}

function Test-PdbDocumentPath([string] $path) {
    if ([String]::IsNullOrWhiteSpace($path)) { return $false }
    $normalized = $path.Replace('\', '/')
    # Deterministic builds use /_/ as the PathMap root.  A producer may also
    # emit a plain repository-relative document name.  Every other rooted form
    # (drive, UNC, /home, /Users, /tmp, etc.) would disclose the build host.
    if ($normalized.StartsWith('/_/', [StringComparison]::Ordinal)) {
        $normalized = $normalized.Substring(3)
    }
    if ($normalized -match '^[A-Za-z][A-Za-z0-9+.-]*://') { return $false }
    $rooted = $normalized.StartsWith('/', [StringComparison]::Ordinal)
    $rooted = $rooted -or ($normalized -match '^[A-Za-z]:/')
    $rooted = $rooted -or $normalized.StartsWith('//', [StringComparison]::Ordinal)
    if ($rooted) {
        return $false
    }
    $segments = @($normalized.Split('/') | Where-Object { $_ -eq '..' -or $_ -eq '.' })
    if ([String]::IsNullOrWhiteSpace($normalized) -or $segments.Count -ne 0) { return $false }
    return $true
}

function Assert-PortablePdbDocuments([string] $archivePath, [IO.Compression.ZipArchiveEntry] $entry, [string] $expectedCommit) {
    $bytes = Get-ArchiveEntryBytes $entry
    $memory = [IO.MemoryStream]::new([byte[]]$bytes)
    $provider = $null
    try {
        try { $provider = [System.Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($memory) }
        catch { throw "Portable PDB is invalid in ${archivePath}: $($entry.FullName)" }
        $reader = $provider.GetMetadataReader()
        foreach ($documentHandle in $reader.Documents) {
            $documentPath = $reader.GetString($reader.GetDocument($documentHandle).Name)
            if (-not (Test-PdbDocumentPath $documentPath)) {
                throw "Portable PDB contains a local/rooted document path in ${archivePath}: $documentPath"
            }
        }

        # Source Link is a portable-PDB custom debug record.  Inspect the
        # record itself instead of trusting a sidecar file so every symbol
        # archive is tied to the exact commit used by pack.  The SDK emits
        # raw.githubusercontent.com URLs; branch-only and machine-local URLs
        # are rejected by the commit-prefix check below.
        $sourceLinkKind = [Guid]::Parse('cc110556-a091-4d38-9fec-25ab9a351a6a')
        $sourceLinkRecords = @($reader.CustomDebugInformation | ForEach-Object {
            $custom = $reader.GetCustomDebugInformation($_)
            if ($reader.GetGuid($custom.Kind) -eq $sourceLinkKind) { $custom }
        })
        if ($sourceLinkRecords.Count -ne 1) {
            throw "Portable PDB must contain exactly one Source Link record in ${archivePath}: $($entry.FullName)"
        }
        $sourceLinkText = [Text.UTF8Encoding]::new($false, $true).GetString(
            $reader.GetBlobBytes($sourceLinkRecords[0].Value))
        try { $sourceLink = $sourceLinkText | ConvertFrom-Json }
        catch { throw "Source Link record is not valid JSON in ${archivePath}: $($entry.FullName)" }
        $documentsProperty = $sourceLink.PSObject.Properties['documents']
        if ($null -eq $documentsProperty -or $null -eq $documentsProperty.Value) {
            throw "Source Link documents map is missing in ${archivePath}: $($entry.FullName)"
        }
        $sourceDocuments = @($documentsProperty.Value.PSObject.Properties)
        if ($sourceDocuments.Count -ne 1) {
            throw "Source Link documents map must contain exactly one canonical mapping in ${archivePath}: $($entry.FullName)"
        }
        $sourceDocument = $sourceDocuments[0]
        $expectedSourceLinkKey = '/_/*'
        $expectedSourceLinkValue = "https://raw.githubusercontent.com/kuga00/Mosaica/$expectedCommit/*"
        if ([string]$sourceDocument.Name -cne $expectedSourceLinkKey -or
            [string]$sourceDocument.Value -cne $expectedSourceLinkValue -or
            ([string]$sourceDocument.Name -match '(?i)(?:^[A-Za-z]:|^\\|//|/Users/|/home/|/tmp/|(?:user|machine|credential|secret|token))')) {
            throw "Source Link documents map is not the canonical commit mapping in ${archivePath}: $($sourceDocument.Name)"
        }
        if ([string]$sourceDocument.Name -cne $expectedSourceLinkKey) { throw 'Source Link key does not match the canonical PathMap root.' }
        foreach ($documentHandle in $reader.Documents) {
            $documentPath = $reader.GetString($reader.GetDocument($documentHandle).Name)
            if (-not $documentPath.StartsWith('/_/', [StringComparison]::Ordinal)) {
                throw "Portable PDB document does not resolve through the canonical Source Link key in ${archivePath}: $documentPath"
            }
        }
    }
    finally {
        if ($null -ne $provider) { $provider.Dispose() }
        $memory.Dispose()
    }
}

function Get-MetadataText([IO.Compression.ZipArchiveEntry] $entry, [string] $archivePath) {
    try { return [Text.UTF8Encoding]::new($false, $true).GetString((Get-ArchiveEntryBytes $entry)) }
    catch { throw "Text metadata is not valid UTF-8 in ${archivePath}: $($entry.FullName)" }
}

function Assert-TextMetadataSafe([string] $archivePath, [IO.Compression.ZipArchiveEntry] $entry) {
    $text = Get-MetadataText $entry $archivePath
    $normalized = $text.Replace('\', '/')
    # The README's command example deliberately uses one explicit placeholder
    # path.  Everything else that looks like a Windows drive root, UNC root,
    # or POSIX root is local build-host metadata and is rejected.  The boundary
    # assertions keep normal https:// links (and XML closing tags) out of the
    # path detector.
    $safeText = [Regex]::Replace($normalized, '(?i)(?<![A-Za-z0-9])C:/absolute/empty/directory(?![A-Za-z0-9])', 'canonical-empty-output-directory')
    $safeText = [Regex]::Replace($safeText, '(?i)(?<![A-Za-z0-9:/<])/(?:LICENSE|[A-Za-z0-9_.-]+\.nuspec|package/services/metadata/core-properties/[0-9a-f-]+\.psmdcp)(?![A-Za-z0-9])', 'archive-internal-part')
    $localPath = $safeText -match '(?i)(?<![A-Za-z0-9:/])[A-Za-z]:/' `
        -or $safeText -match '(?i)(?<![A-Za-z0-9:])//[^/\s]+/[^/\s]+' `
        -or $safeText -match '(?i)(?<![A-Za-z0-9:/<])/(?!/)[^\s<>"'']+' `
        -or $safeText -match '(?i)(?:^|[\s"''=])(?:\./|\.\./)'
    $secretLike = $normalized -match '(?i)(?:AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|npm_[A-Za-z0-9]{20,}|sk-[A-Za-z0-9]{20,}|BEGIN\s+(?:RSA|OPENSSH|EC|PRIVATE)\s+KEY|(?:api[_-]?key|secret|password|token)\s*[:=]\s*[^\s<]{8,})'
    if ($localPath -or $secretLike) {
        throw "Text metadata contains a local path or secret-like value in ${archivePath}: $($entry.FullName)"
    }
}

function Test-ZipEntryNameSafe([string] $rawName) {
    if ([String]::IsNullOrWhiteSpace($rawName) -or $rawName.Contains([char]0)) { return $false }
    # ZIP entry names are slash-separated archive paths.  Never normalize a
    # hostile name before checking it: a leading slash, backslash separator,
    # drive/URI root, duplicate separator, or dot segment must fail closed.
    if ($rawName.Contains('\') -or $rawName.StartsWith('/', [StringComparison]::Ordinal)) { return $false }
    if ($rawName -match '^[A-Za-z]:') { return $false }
    if ($rawName -match '^[A-Za-z][A-Za-z0-9+.-]*://') { return $false }
    $segments = $rawName.Split('/')
    for ($index = 0; $index -lt $segments.Count; $index++) {
        if ($segments[$index] -eq '.' -or $segments[$index] -eq '..') { return $false }
        if ($segments[$index].Length -eq 0 -and $index -lt ($segments.Count - 1)) { return $false }
    }
    return $true
}

function Assert-Archive([string] $archivePath, [pscustomobject] $spec, [bool] $symbols) {
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $rawName = [string]$entry.FullName
            if (-not (Test-ZipEntryNameSafe $rawName)) { throw "Unsafe ZIP entry name: $rawName" }
            $name = $rawName
            if (-not $names.Add($name)) { throw "Duplicate ZIP entry: $name" }
            if ($name -match '(?i)(^|/)(samples|tests|docs/plans)(/|$)|Mosaica\.UI\.Wpf|RuntimeHarness|japan-|\.pmtiles$|screenshot|progress') {
                throw "Forbidden release-candidate content in $($spec.Id): $name"
            }
            if ($name -match '^[A-Za-z]:|^/') { throw "Absolute ZIP path: $name" }
            if ($name -match '(?i)\.(?:nuspec|md|txt|html?|xml|json|props|targets|config)$') {
                Assert-TextMetadataSafe $archivePath $entry
            }
            if ($name -match '(?i)\.pdb$') {
                Assert-PortablePdbDocuments $archivePath $entry $head
            }
        }
        $nuspec = @($archive.Entries | Where-Object { $_.FullName -match '(?i)\.nuspec$' })
        if ($nuspec.Count -ne 1) { throw "Expected one nuspec in $archivePath" }
        $document = Read-Nuspec $archivePath
        $metadata = Get-NuspecMetadata $document
        $actualId = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'id' } | Select-Object -First 1).Value)
        $actualVersion = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'version' } | Select-Object -First 1).Value)
        if ($actualId -ne $spec.Id -or $actualVersion -ne $version) { throw "Package identity mismatch in ${archivePath}: $actualId/$actualVersion" }
        if (-not $symbols) {
            $authors = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'authors' } | Select-Object -First 1).Value)
            $description = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'description' } | Select-Object -First 1).Value)
            $tags = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'tags' } | Select-Object -First 1).Value)
            $license = $metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'license' } | Select-Object -First 1
            $readme = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'readme' } | Select-Object -First 1).Value)
            $releaseNotes = [string](($metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'releaseNotes' } | Select-Object -First 1).Value)
            $repository = $metadata.Elements() | Where-Object { $_.Name.LocalName -eq 'repository' } | Select-Object -First 1
            if ($authors -ne 'kuga00' -or [String]::IsNullOrWhiteSpace($description) -or [String]::IsNullOrWhiteSpace($tags) -or $null -eq $license -or [string]$license.Attribute('type').Value -ne 'expression' -or [string]$license.Value -ne 'MIT' -or $readme -ne 'README.md' -or $releaseNotes -ne $releaseNotesUrl -or $null -eq $repository -or [string]$repository.Attribute('url').Value -ne 'https://github.com/kuga00/Mosaica' -or [string]$repository.Attribute('commit').Value -ne $head) {
                throw "Common metadata mismatch in $archivePath"
            }
            $readmeEntries = @($archive.Entries | Where-Object { $_.FullName -eq 'README.md' })
            if ($readmeEntries.Count -ne 1) { throw "README.md is missing or duplicated in $archivePath" }
            try {
                $readmeText = [Text.UTF8Encoding]::new($false, $true).GetString((Get-ArchiveEntryBytes $readmeEntries[0]))
            }
            catch { throw "README.md is not valid UTF-8 in $archivePath" }
            foreach ($phrase in @('local release candidate', 'not an external release', 'Mosaica.UI.Avalonia', 'samples/Mosaica.Demo.Avalonia/README.md', 'Style JSON', 'PMTiles', 'glyph', 'sprite', 'attribution', 'minimal AI prompt', 'WPF', 'mobile', 'WASM', 'Hybrid', 'Unity', 'Kitty')) {
                if (-not $readmeText.Contains($phrase, [StringComparison]::OrdinalIgnoreCase)) { throw "README.md is missing required phrase '$phrase' in $archivePath" }
            }
            if ($readmeText -match '(?i)japan-20260806|C:\\Users\\|C:/Users/|(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])') { throw "README.md contains a fixture, absolute path, or digest in $archivePath" }
            if ($null -eq ($archive.Entries | Where-Object { $_.FullName -eq 'LICENSE' })) { throw "LICENSE is missing in $archivePath" }
            $assemblyEntry = @($archive.Entries | Where-Object { $_.FullName -eq "lib/net10.0/$($spec.Id).dll" })
            if ($assemblyEntry.Count -ne 1) { throw "Expected exactly one net10.0 assembly for $($spec.Id) in $archivePath" }
            $actualInternal = @(Get-NuspecDependencies $document | Where-Object { $_.Id -like 'Mosaica.*' } | ForEach-Object { $_.Id } | Sort-Object -Unique)
            $expectedInternal = @($spec.Dependencies | Sort-Object -Unique)
            if (($actualInternal -join "`n") -cne ($expectedInternal -join "`n")) { throw "Internal dependency edge mismatch for $($spec.Id): expected $($expectedInternal -join ', '), actual $($actualInternal -join ', ')" }
            foreach ($dependency in Get-NuspecDependencies $document) {
                if ($dependency.Id -like 'Mosaica.*' -and $dependency.Version -cne $version) { throw "Non-fixed internal dependency version in ${archivePath}: $($dependency.Id)=$($dependency.Version)" }
                if ($dependency.Id -eq 'Grpc.Tools') { throw "Grpc.Tools leaked into consumer dependencies: ${archivePath}" }
            }
        }
        else {
            $symbolPdbEntries = @($archive.Entries | Where-Object { $_.FullName -match '(?i)\.pdb$' })
            if ($symbolPdbEntries.Count -ne 1) { throw "Symbol archive must contain exactly one portable PDB in $archivePath" }
        }
    }
    finally { $archive.Dispose() }
}

foreach ($spec in $packageSpecs) {
    $projectPath = Get-FullPath ([IO.Path]::Combine($repositoryRoot, $spec.Project))
    if (-not [IO.File]::Exists($projectPath)) { throw "Missing package project: $($spec.Project)" }
    $projectText = [IO.File]::ReadAllText($projectPath)
    if ($projectText -notmatch '<IsPackable>\s*true\s*</IsPackable>') { throw "Package project is not explicitly packable: $($spec.Project)" }
    if ($projectText -match '<IsPublishable>\s*false\s*</IsPublishable>') { throw "Package project is marked non-publishable: $($spec.Project)" }
}

# Evaluate PackageReference items before packing and retain their policy
# metadata.  The generated nuspec is checked against this map below; it is
# never used to invent additional external roots.
$evaluatedPackageReferencesById = @{}
foreach ($spec in $packageSpecs) {
    $projectPath = Get-FullPath ([IO.Path]::Combine($repositoryRoot, $spec.Project))
    $evaluatedPackageReferencesById[$spec.Id] = @(Get-EvaluatedPackageReferences $projectPath)
}

$head = ((& git -c ("safe.directory=" + $repositoryRoot.Replace('\', '/')) -C $repositoryRoot rev-parse --verify HEAD 2>&1) -join '').Trim()
if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') { throw 'Unable to read the repository commit for deterministic package metadata.' }
$tree = ((& git -c ("safe.directory=" + $repositoryRoot.Replace('\', '/')) -C $repositoryRoot rev-parse --verify "$head^{tree}" 2>&1) -join '').Trim()
if ($LASTEXITCODE -ne 0 -or $tree -notmatch '^[0-9a-f]{40}$') { throw 'Unable to read the repository tree for deterministic package metadata.' }
$diffCheck = ((& git -c ("safe.directory=" + $repositoryRoot.Replace('\', '/')) -C $repositoryRoot diff --check 2>&1) -join [Environment]::NewLine)
if ($LASTEXITCODE -ne 0) { throw "git diff --check failed before packaging.`n$diffCheck" }
$worktreeStatus = ((& git -c ("safe.directory=" + $repositoryRoot.Replace('\', '/')) -C $repositoryRoot status --porcelain --untracked-files=all 2>&1) -join [Environment]::NewLine).Trim()
$worktreeClean = [String]::IsNullOrWhiteSpace($worktreeStatus)
$changelogPath = Join-Path $repositoryRoot 'CHANGELOG.md'
if (-not [IO.File]::Exists($changelogPath)) { throw 'CHANGELOG.md is required for commit-addressed release notes.' }
$headChangelogSpec = $head + ':CHANGELOG.md'
$headChangelogProbe = @(& git -c ("safe.directory=" + $repositoryRoot.Replace('\', '/')) -C $repositoryRoot cat-file -e $headChangelogSpec 2>&1)
$changelogTrackedInHead = $LASTEXITCODE -eq 0
$changelogText = [IO.File]::ReadAllText($changelogPath)
if ($changelogText -notmatch '(?m)^##\s+0\.1\.0-preview\.1\s*$') {
    throw 'CHANGELOG.md is missing the 0.1.0-preview.1 version anchor.'
}
if ($changelogText -match '(?i)japan-20260806|C:\\Users\\|C:/Users/|(?:api[_-]?key|secret|password|token)\s*[:=]') {
    throw 'CHANGELOG.md contains a fixture, machine path, or secret-like value.'
}
$releaseNotesUrl = "https://github.com/kuga00/Mosaica/blob/$head/CHANGELOG.md#010-preview1"
$sourceTreeMatchesHead = $worktreeClean
$candidateEligible = $worktreeClean -and $changelogTrackedInHead -and $sourceTreeMatchesHead
$provenanceStatus = if ($candidateEligible) { 'passed' } else { 'audit-only' }
$candidateWord = if ($candidateEligible) { 'candidate' } else { 'audit-only' }
$generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O', [Globalization.CultureInfo]::InvariantCulture)

# Avalonia's build-service telemetry is not part of a package artifact.  The
# local candidate must be reproducible in a locked-down host, so opt it out
# for the child build process rather than writing to a user profile location.
$originalAvaloniaTelemetryOptOut = $env:AVALONIA_TELEMETRY_OPTOUT
$originalAppData = $env:APPDATA
$originalUserProfile = $env:USERPROFILE
$originalDotNetHome = $env:DOTNET_CLI_HOME
$originalAddGlobalToolsToPath = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
$env:AVALONIA_TELEMETRY_OPTOUT = '1'

foreach ($spec in $packageSpecs) {
    $projectPath = Get-FullPath ([IO.Path]::Combine($repositoryRoot, $spec.Project))
    Invoke-DotNet @('pack', $projectPath, '--configuration', 'Release', '--no-restore', '--output', $output, '--nologo', "-p:PackageVersion=$version", "-p:RepositoryCommit=$head", '-p:IncludeSymbols=true', '-p:SymbolPackageFormat=snupkg', "-p:PackageReleaseNotes=$releaseNotesUrl", '-p:PublishRepositoryUrl=true', '-p:EmbedUntrackedSources=true') | Out-Null
}

$nupkgs = @(Get-ChildItem -LiteralPath $output -File -Filter '*.nupkg' | Where-Object { $_.Name -notlike '*.snupkg' })
$snupkgs = @(Get-ChildItem -LiteralPath $output -File -Filter '*.snupkg')
if ($nupkgs.Count -ne 14 -or $snupkgs.Count -ne 14) { throw "Expected fourteen nupkg and fourteen snupkg files, observed $($nupkgs.Count)/$($snupkgs.Count)." }
$specById = @{}; foreach ($spec in $packageSpecs) { $specById[$spec.Id] = $spec }
foreach ($archive in $nupkgs) {
    $id = $archive.BaseName -replace '\.0\.1\.0-preview\.1$',''
    if (-not $specById.ContainsKey($id)) { throw "Unexpected package archive: $($archive.Name)" }
    Assert-Archive $archive.FullName $specById[$id] $false
}
foreach ($archive in $snupkgs) {
    $id = $archive.BaseName -replace '\.0\.1\.0-preview\.1$',''
    if (-not $specById.ContainsKey($id)) { throw "Unexpected symbol archive: $($archive.Name)" }
    Assert-Archive $archive.FullName $specById[$id] $true
}

function Normalize-DependencyVersion([string] $value) {
    return $value.Trim('[', ']', '>', '<', '=')
}

function Test-ConsumerVisibleReference([pscustomobject] $reference) {
    if ($reference.PrivateAssets -match '(?i)(^|;)all(;|$)') { return $false }
    if ((-not [String]::IsNullOrWhiteSpace($reference.IncludeAssets)) -and $reference.IncludeAssets -notmatch '(?i)(^|;)(compile|runtime)(;|$)') { return $false }
    return $true
}

function Get-ReferenceManifestKey([pscustomobject] $reference) {
    return "$($reference.Id)|$($reference.Version)|$($reference.PrivateAssets)|$($reference.IncludeAssets)"
}

function Assert-ExternalManifest([string] $packageId, [object[]] $evaluated, [object[]] $expected) {
    $actualExternal = @($evaluated | Where-Object { $_.Id -notlike 'Mosaica.*' })
    $actualKeys = @($actualExternal | ForEach-Object { Get-ReferenceManifestKey $_ } | Sort-Object)
    $expectedKeys = @($expected | ForEach-Object { Get-ReferenceManifestKey $_ } | Sort-Object)
    if (($actualKeys -join "`n") -cne ($expectedKeys -join "`n")) {
        throw "External PackageReference manifest mismatch for ${packageId}: expected $($expectedKeys -join ', '), actual $($actualKeys -join ', ')"
    }
    if (@($actualExternal | Group-Object Id | Where-Object Count -gt 1).Count -ne 0) {
        throw "Duplicate external PackageReference identity for ${packageId}."
    }
}

foreach ($archive in $nupkgs) {
    $id = $archive.BaseName -replace '\.0\.1\.0-preview\.1$',''
    $document = Read-Nuspec $archive.FullName
    $actualExternal = @(Get-NuspecDependencies $document | Where-Object { $_.Id -notlike 'Mosaica.*' })
    $references = @($evaluatedPackageReferencesById[$id])
    $expectedManifest = @($externalManifest[$id])
    Assert-ExternalManifest $id $references $expectedManifest
    $expectedExternal = @($expectedManifest | Where-Object { Test-ConsumerVisibleReference $_ })
    $expectedKeys = @($expectedExternal | ForEach-Object { "$($_.Id)/$(Normalize-DependencyVersion $_.Version)" } | Sort-Object)
    $actualKeys = @($actualExternal | ForEach-Object { "$($_.Id)/$(Normalize-DependencyVersion $_.Version)" } | Sort-Object)
    if (($actualKeys -join "`n") -cne ($expectedKeys -join "`n")) {
        throw "External dependency closure mismatch for ${id}: expected $($expectedKeys -join ', '), actual $($actualKeys -join ', ')"
    }
    foreach ($privateReference in @($references | Where-Object { -not (Test-ConsumerVisibleReference $_) })) {
        if ($actualExternal.Id -contains $privateReference.Id) {
            throw "Private/build-only PackageReference leaked into consumer dependencies for ${id}: $($privateReference.Id)"
        }
    }
}

function Get-CacheRoot {
    $configured = [Environment]::GetEnvironmentVariable('NUGET_PACKAGES')
    if (-not [String]::IsNullOrWhiteSpace($configured)) { return Get-FullPath $configured }
    $userProfile = [Environment]::GetEnvironmentVariable('USERPROFILE')
    if (-not [String]::IsNullOrWhiteSpace($userProfile)) {
        $userCache = [IO.Path]::Combine($userProfile, '.nuget', 'packages')
        if ([IO.Directory]::Exists($userCache)) { return Get-FullPath $userCache }
    }
    return Get-FullPath ([IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile), '.nuget', 'packages'))
}

function Find-ExternalArchive([string] $id, [string] $requestedVersion, [string] $cacheRoot) {
    $packageDirectory = [IO.Path]::Combine($cacheRoot, $id.ToLowerInvariant())
    if (-not [IO.Directory]::Exists($packageDirectory)) { throw "External dependency is not available in the offline cache: $id $requestedVersion" }
    $candidateVersions = @(Get-ChildItem -LiteralPath $packageDirectory -Directory | Where-Object { Test-Path (Join-Path $_.FullName "$($id.ToLowerInvariant()).$($_.Name).nupkg") } | Select-Object -ExpandProperty Name)
    if ($candidateVersions.Count -eq 0) { throw "External dependency has no cached nupkg: $id" }
    $clean = $requestedVersion.Trim('[', ']', '>', '<', '=')
    $selected = $candidateVersions | Where-Object { $_ -eq $clean } | Select-Object -First 1
    if ($null -eq $selected) {
        throw "External dependency exact version is not available in the offline cache: $id $requestedVersion"
    }
    $archive = Join-Path (Join-Path $packageDirectory $selected) "$($id.ToLowerInvariant()).$selected.nupkg"
    return [pscustomobject]@{ Id = $id; Version = $selected; Path = $archive }
}

$probeRoot = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'mosaica-package-probe-' + [Guid]::NewGuid().ToString('N'))
$probeRootCreated = $false

try {
    # The script owns exactly this directory.  Every feed copy, generated
    # NuGet.Config, restore/build, and inspection is inside this scope so the
    # finally block can remove it on success and on every failure path.
    [IO.Directory]::CreateDirectory($probeRoot) | Out-Null
    $probeRootCreated = $true
    $localFeed = Join-Path $probeRoot 'mosaica-local'
    $externalFeed = Join-Path $probeRoot 'external-seed'
    $consumerRoot = Join-Path $probeRoot 'consumer'
    $globalPackages = Join-Path $probeRoot 'global-packages'
    [IO.Directory]::CreateDirectory($localFeed) | Out-Null
    [IO.Directory]::CreateDirectory($externalFeed) | Out-Null
    [IO.Directory]::CreateDirectory($consumerRoot) | Out-Null
    [IO.Directory]::CreateDirectory($globalPackages) | Out-Null
    $externalSeen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $externalQueue = [Collections.Generic.Queue[object]]::new()
    foreach ($archive in $nupkgs) {
        Copy-Item -LiteralPath $archive.FullName -Destination $localFeed
        foreach ($dependency in Get-NuspecDependencies (Read-Nuspec $archive.FullName) | Where-Object { $_.Id -notlike 'Mosaica.*' }) { $externalQueue.Enqueue($dependency) }
    }
    $cacheRoot = Get-CacheRoot
    while ($externalQueue.Count -gt 0) {
        $dependency = $externalQueue.Dequeue()
        $cached = Find-ExternalArchive $dependency.Id $dependency.Version $cacheRoot
        $key = "$($cached.Id)/$($cached.Version)"
        if (-not $externalSeen.Add($key)) { continue }
        Copy-Item -LiteralPath $cached.Path -Destination $externalFeed
        foreach ($child in Get-NuspecDependencies (Read-Nuspec $cached.Path)) {
            if ($child.Id -notlike 'Mosaica.*') { $externalQueue.Enqueue($child) }
        }
    }

    function Escape-Xml([string] $value) { return [Security.SecurityElement]::Escape($value) }
    $localFeedXml = Escape-Xml $localFeed
    $externalFeedXml = Escape-Xml $externalFeed
    $nugetConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="mosaica-local" value="$localFeedXml" />
  <add key="external-seed" value="$externalFeedXml" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="mosaica-local"><package pattern="Mosaica.*" /></packageSource>
    <packageSource key="external-seed"><package pattern="*" /></packageSource>
  </packageSourceMapping>
  <auditSources><clear /></auditSources>
</configuration>
"@
$configPath = Join-Path $consumerRoot 'NuGet.Config'
[IO.File]::WriteAllText($configPath, $nugetConfig, [Text.UTF8Encoding]::new($false))
$consumerProject = Join-Path $consumerRoot 'PackageOnlyConsumer.csproj'
$consumerSource = Join-Path $consumerRoot 'Program.cs'
$globalXml = Escape-Xml $globalPackages
$projectXml = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <IsPackable>false</IsPackable>
    <RestorePackagesPath>$globalXml</RestorePackagesPath>
    <BaseOutputPath>$(Escape-Xml (Join-Path $consumerRoot 'bin'))\</BaseOutputPath>
    <BaseIntermediateOutputPath>$(Escape-Xml (Join-Path $consumerRoot 'obj'))\</BaseIntermediateOutputPath>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Mosaica.UI.Avalonia" Version="$version" />
    <PackageReference Include="Mosaica.Control.Http" Version="$version" />
    <PackageReference Include="Mosaica.Control.PmTiles" Version="$version" />
    <PackageReference Include="Mosaica.PmTiles.Http" Version="$version" />
    <PackageReference Include="Mosaica.PmTiles.Io" Version="$version" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText($consumerProject, $projectXml, [Text.UTF8Encoding]::new($false))
if ($projectXml -match '(?i)<\s*ProjectReference\b') {
    throw 'Package-only consumer must not contain a repository ProjectReference.'
}
$consumerCode = @'
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
  using Mosaica.Control;
  using Mosaica.Control.Http;
  using Mosaica.Control.PmTiles;
  using Mosaica.Core;
  using Mosaica.Core.Http;
  using Mosaica.Core.Sources;
  using Mosaica.PmTiles;
  using Mosaica.PmTiles.Http;
using Mosaica.PmTiles.Io;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Style.Http;
using Mosaica.UI.Avalonia;

public static class PublicPackageComposition
{
    public static void Main() { }

    public static async Task RunAsync(
        MapControl control,
        IMvtTileSource source,
        IStyleAssetResolver assetResolver,
        IReadOnlyList<MapAssetBinding> assetBindings,
        byte[] styleJson,
        string sourceId,
        Uri attributionUri)
    {
        var context = StyleDocumentContext.Load(styleJson, new StyleBaseLocation("caller-style"));
        var runtime = new StyleRuntimeBinding(context, assetResolver);
        var attribution = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared(new[]
            {
                new AttributionEntry(
                    "caller-declared",
                    "Caller-declared data and style",
                    new[] { new AttributionLink(AttributionLinkKind.License, "Caller license", attributionUri) }),
            }));
        var sourceBinding = MapSourceBinding.CreateCaller(
            source, context.Style, sourceId, "caller-data", AttributionResourceOriginKind.Caller,
            new[] { attribution });
        var styleBinding = MapStyleBinding.Create(context.Style, new[] { attribution });
        var content = new MapContent(new[] { sourceBinding }, styleBinding, runtime, assetBindings,
            AttributionPolicy.RequireResolved);
        var adapter = control.CreatePresentationAdapter();
        var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(800, 600, 1));
        try
        {
            model.SetContent(content);
            model.ReplaceOverlays(new MapOverlay[]
            {
                new MapMarker("marker", new LngLat(0, 0), new MapOverlayColor(220, 50, 50, 255)),
                new MapPolyline("route", new[] { new LngLat(-1, 0), new LngLat(1, 0) },
                    new MapOverlayColor(40, 90, 220, 255), 4),
                new MapPolygon("area", new[] { new LngLat(-1, -1), new LngLat(1, -1), new LngLat(0, 1) },
                    Array.Empty<IReadOnlyList<LngLat>>(), new MapOverlayColor(40, 180, 100, 180)),
            });
            await model.StartAsync();
            _ = model.Snapshot.HitTest(new ScreenPoint(400, 300));
        }
        finally
        {
            await model.DisposeAsync();
            await control.DisposeAsync();
        }
    }

    private static void PublicRootTypes(
        HttpClient client,
        Uri uri,
        TileJsonDocument tileJson,
        CompiledStyle style,
        PmTilesTileSource pmTiles,
        IReadOnlyList<AttributionDeclarationInput> callerInputs)
    {
        TileJsonBoundSource tileJsonBinding = TileJsonMapSourceBinding.Create(client, tileJson, style, "source", null, callerInputs);
        MapSourceBinding pmTilesBinding = PmTilesMapSourceBinding.Create(pmTiles, style, "source", callerInputs);
        MapSourceBinding replacedPmTilesBinding = PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            pmTiles, style, "source", callerInputs, "attribution");
        _ = tileJsonBinding;
        _ = pmTilesBinding;
        _ = replacedPmTilesBinding;
        _ = new HttpStyleAssetResolver(client, new HttpStyleAssetResolverOptions());
        _ = new HttpRangeReader(client, uri);
        _ = typeof(FileRandomAccessReader);
        _ = typeof(HttpMvtTileSource);
        _ = typeof(HttpTileEndpoint);
        _ = typeof(HttpMvtTileSourceOptions);
    }
}
'@
[IO.File]::WriteAllText($consumerSource, $consumerCode, [Text.UTF8Encoding]::new($false))

$configDocument = Read-XmlText $configPath
$packageSourcesElement = $configDocument.Descendants() | Where-Object { $_.Name.LocalName -eq 'packageSources' } | Select-Object -First 1
$auditSourcesElement = $configDocument.Descendants() | Where-Object { $_.Name.LocalName -eq 'auditSources' } | Select-Object -First 1
$packageClearCount = @($packageSourcesElement.Elements() | Where-Object { $_.Name.LocalName -eq 'clear' }).Count
$auditClearCount = @($auditSourcesElement.Elements() | Where-Object { $_.Name.LocalName -eq 'clear' }).Count
$configSourcesCleared = $null -ne $packageSourcesElement -and $null -ne $auditSourcesElement -and $packageClearCount -eq 1 -and $auditClearCount -eq 1
if (-not $configSourcesCleared) {
    throw 'Package-only NuGet.Config must clear package and audit sources.'
}
$sourceElements = @($configDocument.Descendants() | Where-Object { $_.Name.LocalName -eq 'add' -and $null -ne $_.Attribute('key') })
$sourceNames = @($sourceElements | ForEach-Object { [string]$_.Attribute('key').Value })
if (($sourceNames -join '|') -cne 'mosaica-local|external-seed') {
    throw "Package-only NuGet.Config source keys are not exact: $($sourceNames -join ', ')"
}
$localSourceElement = $sourceElements | Where-Object { $_.Attribute('key').Value -eq 'mosaica-local' } | Select-Object -First 1
$externalSourceElement = $sourceElements | Where-Object { $_.Attribute('key').Value -eq 'external-seed' } | Select-Object -First 1
$sourcePathsMatch = $null -ne $localSourceElement -and $null -ne $externalSourceElement -and
    (Normalize-LocalSource ([string]$localSourceElement.Attribute('value').Value) -eq (Normalize-LocalSource $localFeed)) -and
    (Normalize-LocalSource ([string]$externalSourceElement.Attribute('value').Value) -eq (Normalize-LocalSource $externalFeed))
if (-not $sourcePathsMatch) {
    throw 'Package-only NuGet.Config source paths are not the generated local feeds.'
}
$mappingElements = @($configDocument.Descendants() | Where-Object { $_.Name.LocalName -eq 'packageSource' })
$localMapping = $mappingElements | Where-Object { $_.Attribute('key').Value -eq 'mosaica-local' } | Select-Object -First 1
$externalMapping = $mappingElements | Where-Object { $_.Attribute('key').Value -eq 'external-seed' } | Select-Object -First 1
$localPatterns = if ($null -eq $localMapping) { @() } else { @($localMapping.Elements() | Where-Object { $_.Name.LocalName -eq 'package' } | ForEach-Object { [string]$_.Attribute('pattern').Value }) }
$externalPatterns = if ($null -eq $externalMapping) { @() } else { @($externalMapping.Elements() | Where-Object { $_.Name.LocalName -eq 'package' } | ForEach-Object { [string]$_.Attribute('pattern').Value }) }
$mappingIsExact = $null -ne $localMapping -and $null -ne $externalMapping -and
    ($localPatterns -join '|') -ceq 'Mosaica.*' -and
    ($externalPatterns -join '|') -ceq '*'
if ($mappingElements.Count -ne 2 -or -not $mappingIsExact) {
    throw 'Package-only NuGet.Config source mapping is not exact.'
}

    # Keep the consumer restore independent from user and machine NuGet
    # configuration.  The only readable configuration is the one above.
    $isolatedAppData = Join-Path $probeRoot 'appdata'
    $isolatedUserProfile = Join-Path $probeRoot 'user-profile'
    $isolatedDotNetHome = Join-Path $probeRoot 'dotnet-home'
    [IO.Directory]::CreateDirectory($isolatedAppData) | Out-Null
    [IO.Directory]::CreateDirectory($isolatedUserProfile) | Out-Null
    [IO.Directory]::CreateDirectory($isolatedDotNetHome) | Out-Null
    $env:APPDATA = $isolatedAppData
    $env:USERPROFILE = $isolatedUserProfile
    $env:DOTNET_CLI_HOME = $isolatedDotNetHome
    # A fresh CLI home must not put its temporary tools directory on the user's PATH.
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    Invoke-DotNet @('restore', $consumerProject, '--configfile', $configPath, '--packages', $globalPackages, '--no-cache', '-p:NuGetAudit=false', '--nologo') | Out-Null
    Invoke-DotNet @('build', $consumerProject, '--no-restore', '--nologo') | Out-Null
    $assetsPath = Join-Path (Join-Path $consumerRoot 'obj') 'project.assets.json'
    if (-not [IO.File]::Exists($assetsPath)) { throw 'Package-only consumer did not produce project.assets.json.' }
    $assets = Get-Content -Raw $assetsPath | ConvertFrom-Json
    $framework = $assets.project.frameworks.'net10.0'
    $direct = @($framework.dependencies.PSObject.Properties.Name | Sort-Object)
    $expectedDirect = @('Mosaica.Control.Http', 'Mosaica.Control.PmTiles', 'Mosaica.PmTiles.Http', 'Mosaica.PmTiles.Io', 'Mosaica.UI.Avalonia') | Sort-Object
    if (($direct -join "`n") -cne ($expectedDirect -join "`n")) { throw "Package-only direct roots mismatch: $($direct -join ', ')" }
    $libraries = @($assets.libraries.PSObject.Properties.Name)
    $mosaicaLibraries = @($libraries | Where-Object { $_ -like 'Mosaica.*/*' })
    if ($mosaicaLibraries.Count -ne 14) { throw "Package-only Mosaica closure mismatch: $($mosaicaLibraries.Count)" }
    foreach ($library in $mosaicaLibraries) {
        if ($library -notmatch '/0\.1\.0-preview\.1$') { throw "Package-only closure has version drift: $library" }
        $libraryName = $library.Split('/')[0]
        if (-not $packageIds.Contains($libraryName)) { throw "Unexpected Mosaica library in package-only closure: $library" }
    }
    $restoreSources = @($assets.project.restore.sources.PSObject.Properties.Name)
    $normalizedLocalFeed = Normalize-LocalSource $localFeed
    if (-not ($restoreSources | Where-Object { (Normalize-LocalSource $_) -eq $normalizedLocalFeed })) { throw 'Restore did not use the generated local package feed.' }
    if ($restoreSources | Where-Object { $_ -match '(?i)nuget\.org|https?://' }) { throw 'Package-only restore used a network source.' }
    foreach ($library in $mosaicaLibraries) {
        $parts = $library.Split('/')
        $packageDirectory = Join-Path (Join-Path $globalPackages $parts[0].ToLowerInvariant()) $parts[1]
        $metadataPath = Join-Path $packageDirectory '.nupkg.metadata'
        if (-not [IO.File]::Exists($metadataPath)) { throw "Missing package metadata source: $library" }
        $metadata = Get-Content -Raw $metadataPath | ConvertFrom-Json
        $source = [string]$metadata.source
        if ((Normalize-LocalSource $source) -ne $normalizedLocalFeed) { throw "Package metadata source mismatch for ${library}: $source" }
        $archivePath = Join-Path $localFeed ("$($parts[0]).$($parts[1]).nupkg")
        if (-not [IO.File]::Exists($archivePath)) { throw "Generated archive missing for $library" }
        $archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $cachedArchive = Join-Path $packageDirectory ("$($parts[0].ToLowerInvariant()).$($parts[1]).nupkg")
        if ([IO.File]::Exists($cachedArchive)) {
            $cachedHash = (Get-FileHash -LiteralPath $cachedArchive -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($cachedHash -ne $archiveHash) { throw "Global package archive hash mismatch for $library" }
        }
        elseif ($archiveHash.Length -ne 64) { throw "Unable to establish archive hash for $library" }
        else { throw "Generated archive is missing from the dedicated global packages folder for $library" }
    }

    # Keep the provenance record beside the candidate archives, never inside
    # the repository or in package metadata.  Only stable identifiers and
    # digests are recorded; machine paths, fixtures, providers, and secrets
    # are deliberately excluded.  Runtime/native/trimming/AOT fields remain
    # not-tested until the P8-5c-2 desktop evidence checkpoint.
    $manifestPackages = @($packageSpecs | Sort-Object Id | ForEach-Object {
        $packageId = $_.Id
        $package = $nupkgs | Where-Object { $_.BaseName -eq "$packageId.$version" } | Select-Object -First 1
        $symbols = $snupkgs | Where-Object { $_.BaseName -eq "$packageId.$version" } | Select-Object -First 1
        if ($null -eq $package -or $null -eq $symbols) { throw "Manifest package pair is missing for $packageId." }
        [ordered]@{
            id = $packageId
            version = $version
            nupkg = [ordered]@{
                file = $package.Name
                sha256 = (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
            snupkg = [ordered]@{
                file = $symbols.Name
                sha256 = (Get-FileHash -LiteralPath $symbols.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
    })
    if ($manifestPackages.Count -ne $packageSpecs.Count) { throw 'Release manifest package count is not canonical.' }
    $manifestIds = @($manifestPackages | ForEach-Object { $_.id })
    if (($manifestIds | Select-Object -Unique).Count -ne $manifestIds.Count -or
        ($manifestIds -join "`n") -cne (($packageSpecs | Sort-Object Id | ForEach-Object { $_.Id }) -join "`n")) {
        throw 'Release manifest package identity/order is not canonical.'
    }
    foreach ($manifestPackage in $manifestPackages) {
        foreach ($kind in @('nupkg', 'snupkg')) {
            $artifact = $manifestPackage.$kind
            $expectedFile = "$($manifestPackage.id).$version.$kind"
            if ([string]$artifact.file -cne $expectedFile -or
                [string]$artifact.sha256 -notmatch '^[0-9a-f]{64}$') {
                throw "Release manifest artifact identity is invalid for $($manifestPackage.id)."
            }
            $artifactPath = Join-Path $output $artifact.file
            if (-not [IO.File]::Exists($artifactPath)) { throw "Release manifest artifact is missing: $($artifact.file)" }
            $actualDigest = (Get-FileHash -LiteralPath $artifactPath -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actualDigest -cne [string]$artifact.sha256) { throw "Release manifest digest mismatch: $($artifact.file)" }
        }
    }
    $sourceLinkManifestStatus = $provenanceStatus
    $releaseNotesManifestStatus = $provenanceStatus
    $decisionReason = if ($candidateEligible) {
        'Desktop evidence is not yet complete; no publish candidate is produced by P8-5c-1.'
    }
    else {
        'Worktree is dirty or CHANGELOG.md is not tracked in HEAD; audit-only noncandidate. Desktop evidence is not yet complete.'
    }
    $releaseManifest = [ordered]@{
        schemaVersion = 1
        version = $version
        repository = 'https://github.com/kuga00/Mosaica'
        head = $head
        tree = $tree
        generatedAtUtc = $generatedAtUtc
        sourceState = [ordered]@{ head = $head; tree = $tree; worktreeClean = $worktreeClean; changelogTrackedInHead = $changelogTrackedInHead; sourceTreeMatchesHead = $sourceTreeMatchesHead }
        signature = [ordered]@{ status = 'unsigned-preview'; certificate = 'not-used' }
        sourceLink = [ordered]@{ status = $sourceLinkManifestStatus; repository = 'https://github.com/kuga00/Mosaica'; commit = $head; symbolPdbCount = $snupkgs.Count }
        releaseNotes = [ordered]@{ status = $releaseNotesManifestStatus; url = $releaseNotesUrl }
        nativeRuntime = [ordered]@{ status = 'not-tested'; limitation = 'P8-5c-2 desktop runtime evidence is pending.' }
        trimming = [ordered]@{ status = 'not-tested'; limitation = 'Trimmed publish compatibility is not claimed.' }
        nativeAot = [ordered]@{ status = 'not-tested'; limitation = 'NativeAOT compatibility is not claimed.' }
        packages = $manifestPackages
        decision = [ordered]@{ outcome = 'hold'; reason = $decisionReason }
    }
    $manifestPath = Join-Path $output 'release-manifest.json'
    $manifestJson = ($releaseManifest | ConvertTo-Json -Depth 10) -replace "`r`n", "`n" -replace "`r", "`n"
    [IO.File]::WriteAllText($manifestPath, $manifestJson + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output "local release $candidateWord verified: packages=14 symbols=14 consumerRoots=5 mosaicaClosure=14 provenance=$provenanceStatus decision=hold"
    Write-Output "release manifest generated: release-manifest.json sourceLink=$sourceLinkManifestStatus releaseNotes=$releaseNotesManifestStatus decision=hold"
}
finally {
    try {
        if ($probeRootCreated -and [IO.Directory]::Exists($probeRoot)) {
            Remove-Item -LiteralPath $probeRoot -Recurse -Force
        }
    }
    finally {
        if ($null -eq $originalAvaloniaTelemetryOptOut) { Remove-Item Env:AVALONIA_TELEMETRY_OPTOUT -ErrorAction SilentlyContinue } else { $env:AVALONIA_TELEMETRY_OPTOUT = $originalAvaloniaTelemetryOptOut }
        if ($null -eq $originalAppData) { Remove-Item Env:APPDATA -ErrorAction SilentlyContinue } else { $env:APPDATA = $originalAppData }
        if ($null -eq $originalUserProfile) { Remove-Item Env:USERPROFILE -ErrorAction SilentlyContinue } else { $env:USERPROFILE = $originalUserProfile }
        if ($null -eq $originalDotNetHome) { Remove-Item Env:DOTNET_CLI_HOME -ErrorAction SilentlyContinue } else { $env:DOTNET_CLI_HOME = $originalDotNetHome }
        if ($null -eq $originalAddGlobalToolsToPath) { Remove-Item Env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ErrorAction SilentlyContinue } else { $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $originalAddGlobalToolsToPath }
    }
}
