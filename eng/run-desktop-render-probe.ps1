[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][ValidateSet('win-x64', 'osx-arm64', 'linux-x64')][string] $RuntimeIdentifier,
    [switch] $UseXvfb
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-RuntimeIdentifierCompatible([string] $requested, [string] $observed) {
    $expected = $requested -split '-'
    $actual = $observed -split '-'
    return $actual.Length -ge 2 -and ($actual[0] -replace '\d+$', '') -eq $expected[0] -and $actual[-1] -eq $expected[-1]
}
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not [IO.Path]::IsPathFullyQualified($OutputDirectory)) { throw 'OutputDirectory must be absolute.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory must be new.' }
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$recordPath = Join-Path $OutputDirectory 'semantic-record.json'
$project = Join-Path $root 'tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Mosaica.UI.Avalonia.RuntimeHarness.csproj'
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$command = @('run', '--project', $project, '-c', 'Release', '--runtime', $RuntimeIdentifier, '--no-build', '--no-restore')
$originalRecord = $env:MOSAICA_DESKTOP_PROBE_RECORD
try {
    & $dotnet restore $project --runtime $RuntimeIdentifier --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Source runtime harness restore failed.' }
    & $dotnet build $project -c Release --runtime $RuntimeIdentifier --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Source runtime harness build failed.' }
    $env:MOSAICA_DESKTOP_PROBE_RECORD = $recordPath
    if ($UseXvfb) {
        $runOutput = @(& xvfb-run --auto-servernum --server-args '-screen 0 1280x1024x24' $dotnet @command 2>&1)
    }
    else { $runOutput = @(& $dotnet @command 2>&1) }
    $runExitCode = $LASTEXITCODE
    if (-not (Test-Path -LiteralPath $recordPath -PathType Leaf)) {
        throw "The source runtime harness did not emit a semantic record (exit=$runExitCode). $runOutput"
    }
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
    Write-Output "source runtime harness verified: rid=$RuntimeIdentifier semantic=passed"
}
finally { $env:MOSAICA_DESKTOP_PROBE_RECORD = $originalRecord }
