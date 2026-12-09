# Shared package preparation for the two release checks. Each caller retains
# its own command validation, output boundaries and post-pack checks.
function Get-MosaicaPackProjects {
    [pscustomobject]@{
        Id = 'Mosaica'
        Project = 'packaging/Mosaica/Mosaica.Package.csproj'
        Assemblies = @('Mosaica.Core', 'Mosaica.Core.Http', 'Mosaica.Style', 'Mosaica.Style.Http', 'Mosaica.Rendering', 'Mosaica.Rendering.Skia', 'Mosaica.Hosting.Skia', 'Mosaica.Control', 'Mosaica.Control.Http', 'Mosaica.Control.PmTiles', 'Mosaica.PmTiles', 'Mosaica.PmTiles.Io', 'Mosaica.PmTiles.Http')
        Dependencies = @()
    }
    [pscustomobject]@{
        Id = 'Mosaica.Avalonia'
        Project = 'packaging/Mosaica.Avalonia/Mosaica.Avalonia.Package.csproj'
        Assemblies = @('Mosaica.UI.Avalonia')
        Dependencies = @('Mosaica')
    }
}

function Invoke-MosaicaPackageBuild([object[]] $specs, [string] $root, [string] $destination,
    [string] $version, [string] $head, [string] $releaseNotesUrl) {
    foreach ($spec in $specs) {
        $project = [IO.Path]::GetFullPath((Join-Path $root $spec.Project))
        Invoke-DotNet @('restore', $project, '-p:Configuration=Release', "-p:PackageVersion=$version", '--nologo') | Out-Null
        Invoke-DotNet @('pack', $project, '--configuration', 'Release', '--no-restore', '--output', $destination, '--nologo',
            "-p:PackageVersion=$version", "-p:RepositoryCommit=$head", '-p:IncludeSymbols=true',
            '-p:SymbolPackageFormat=snupkg', "-p:PackageReleaseNotes=$releaseNotesUrl",
            '-p:PublishRepositoryUrl=true', '-p:EmbedUntrackedSources=true') | Out-Null
    }
}

function Copy-MosaicaPackageConsumer([string] $root, [string] $destination) {
    $fixture = Join-Path $root 'eng/fixtures/s7b-consumer'
    foreach ($file in @('PackageOnlyConsumer.csproj', 'Program.cs', 'ProbeWindow.axaml')) {
        Copy-Item -LiteralPath (Join-Path $fixture $file) -Destination (Join-Path $destination $file)
    }
    $shippingContract = Join-Path $root 'tests/Mosaica.UI.Avalonia.Tests/ShippingPublicApiTests.cs'
    Copy-Item -LiteralPath $shippingContract -Destination (Join-Path $destination 'ShippingPublicApiTests.cs')
}

function Write-MosaicaAssemblyHashes([IO.FileInfo[]] $archives, [object[]] $specs, [string] $path) {
    $rows = foreach ($spec in $specs) {
        $archive = @($archives | Where-Object { $_.Name -eq "$($spec.Id).0.1.0-preview.1.nupkg" })
        if ($archive.Count -ne 1) { throw "Missing assembly hash source for $($spec.Id)." }
        $archiveReader = [IO.Compression.ZipFile]::OpenRead($archive[0].FullName)
        try {
            foreach ($name in $spec.Assemblies) {
                $entry = $archiveReader.GetEntry("lib/net10.0/$name.dll")
                if ($null -eq $entry) { throw "Missing packaged DLL: $name." }
                $bytes = $entry.Open()
                try { "$name" + [char]9 + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) }
                finally { $bytes.Dispose() }
            }
        }
        finally { $archiveReader.Dispose() }
    }
    [IO.File]::WriteAllLines($path, [string[]]$rows)
}
