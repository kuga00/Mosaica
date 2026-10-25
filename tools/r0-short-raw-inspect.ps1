[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$InputPath
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$script:MaxFileBytes = 4202496L
$script:MaxEvents = 4096
$script:InvalidReason = $null
$script:FileSha256 = 'unavailable'
$script:FileSize = 'unknown'
$script:RecordCount = 'unknown'
$script:InvariantCulture = [System.Globalization.CultureInfo]::InvariantCulture

function Stop-InvalidRun {
    param([string]$Reason)

    $script:InvalidReason = $Reason
    throw 'R0RAW_INVALID'
}

function Get-ExactField {
    param(
        [object]$Object,
        [string]$Name
    )

    if ($null -eq $Object -or $Object -isnot [System.Management.Automation.PSCustomObject]) {
        Stop-InvalidRun 'record-not-object'
    }

    $matches = @($Object.PSObject.Properties | Where-Object {
        [string]::Equals($_.Name, $Name, [System.StringComparison]::Ordinal)
    })
    if ($matches.Count -ne 1) {
        Stop-InvalidRun 'field-missing-or-duplicate'
    }
    return ,$matches[0].Value
}

function Assert-ExactFieldSet {
    param(
        [object]$Object,
        [string[]]$ExpectedNames
    )

    if ($null -eq $Object -or $Object -isnot [System.Management.Automation.PSCustomObject]) {
        Stop-InvalidRun 'record-not-object'
    }

    $actual = @($Object.PSObject.Properties)
    if ($actual.Count -ne $ExpectedNames.Length) {
        Stop-InvalidRun 'field-set-mismatch'
    }
    foreach ($property in $actual) {
        if ($ExpectedNames -cnotcontains $property.Name) {
            Stop-InvalidRun 'field-set-mismatch'
        }
    }
}

function Read-String {
    param(
        [object]$Object,
        [string]$Name,
        [switch]$AllowNull
    )

    $value = Get-ExactField -Object $Object -Name $Name
    if ($null -eq $value) {
        if ($AllowNull) { return $null }
        Stop-InvalidRun 'field-type-mismatch'
    }
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value)) {
        Stop-InvalidRun 'field-type-mismatch'
    }
    return $value
}

function Read-Boolean {
    param(
        [object]$Object,
        [string]$Name
    )

    $value = Get-ExactField -Object $Object -Name $Name
    if ($value -isnot [bool]) { Stop-InvalidRun 'field-type-mismatch' }
    return [bool]$value
}

function Read-Int64 {
    param(
        [object]$Object,
        [string]$Name,
        [switch]$AllowNull
    )

    $value = Get-ExactField -Object $Object -Name $Name
    if ($null -eq $value) {
        if ($AllowNull) { return $null }
        Stop-InvalidRun 'field-type-mismatch'
    }

    if ($value -is [bool]) { Stop-InvalidRun 'field-type-mismatch' }
    $typeName = $value.GetType().FullName
    if ($typeName -notin @(
        'System.SByte', 'System.Byte', 'System.Int16', 'System.UInt16',
        'System.Int32', 'System.UInt32', 'System.Int64', 'System.UInt64'
    )) {
        Stop-InvalidRun 'field-type-mismatch'
    }

    try { return [long]$value }
    catch { Stop-InvalidRun 'field-type-mismatch' }
}

function Read-FiniteNumber {
    param(
        [object]$Object,
        [string]$Name
    )

    $value = Get-ExactField -Object $Object -Name $Name
    if ($null -eq $value -or $value -is [bool] -or $value -is [string] -or $value -is [System.Array]) {
        Stop-InvalidRun 'field-type-mismatch'
    }

    try { $number = [double]$value }
    catch { Stop-InvalidRun 'field-type-mismatch' }
    if ([double]::IsNaN($number) -or [double]::IsInfinity($number)) {
        Stop-InvalidRun 'field-not-finite'
    }
    return $number
}

function Format-Int64 {
    param([long]$Value)
    return $Value.ToString($script:InvariantCulture)
}

function Format-Number {
    param([double]$Value)
    if ($Value -eq 0.0) { return '0' }
    return $Value.ToString('R', $script:InvariantCulture)
}

function Join-KeyParts {
    param([string[]]$Parts)

    $builder = New-Object System.Text.StringBuilder
    foreach ($part in $Parts) {
        [void]$builder.Append($part.Length).Append(':').Append($part)
    }
    return $builder.ToString()
}

function Get-GroupedIntervalSummary {
    param(
        [object[]]$Groups,
        [string]$LeftKind,
        [string]$RightKind,
        [long]$Frequency,
        [switch]$IncludeDrawFaults,
        [switch]$CountUnfinishedSubmission
    )

    $values = New-Object 'System.Collections.Generic.List[double]'
    $missing = 0
    $ambiguous = 0
    $reversed = 0
    $drawFaultGroups = 0
    $repeatedDrawGroups = 0
    $unfinishedSubmissionGroups = 0

    foreach ($group in $Groups) {
        $left = @($group.Group | Where-Object { $_.Kind -ceq $LeftKind })
        $right = @($group.Group | Where-Object { $_.Kind -ceq $RightKind })
        $faults = @()
        if ($IncludeDrawFaults) {
            $faults = @($group.Group | Where-Object { $_.Kind -ceq 'DrawFault' })
            if ($left.Count -gt 1 -or $right.Count -gt 1) { $repeatedDrawGroups++ }
            if ($faults.Count -gt 0) {
                $drawFaultGroups++
                continue
            }
        }

        if ($CountUnfinishedSubmission -and $left.Count -gt 0 -and $right.Count -eq 0) {
            $unfinishedSubmissionGroups++
        }
        if ($left.Count -gt 1 -or $right.Count -gt 1) {
            $ambiguous++
            continue
        }
        if ($left.Count -eq 0 -or $right.Count -eq 0) {
            $missing++
            continue
        }
        if ($left[0].Tick -gt $right[0].Tick) {
            $reversed++
            continue
        }

        $deltaTicks = $right[0].Tick - $left[0].Tick
        $values.Add(([double]$deltaTicks * 1000.0) / [double]$Frequency)
    }

    $medianText = 'not-computable'
    $maximumText = 'not-computable'
    if ($values.Count -gt 0) {
        $sorted = @($values.ToArray() | Sort-Object)
        $middle = [int][math]::Floor($sorted.Count / 2.0)
        if ($sorted.Count % 2 -eq 1) {
            $median = [double]$sorted[$middle]
        }
        else {
            $median = ([double]$sorted[$middle - 1] + [double]$sorted[$middle]) / 2.0
        }
        $maximum = [double]$sorted[$sorted.Count - 1]
        $medianText = [string]::Format($script:InvariantCulture, '{0:0.###}', $median)
        $maximumText = [string]::Format($script:InvariantCulture, '{0:0.###}', $maximum)
    }

    return [pscustomobject]@{
        Count = $values.Count
        Missing = $missing
        Ambiguous = $ambiguous
        Reversed = $reversed
        DrawFaultGroups = $drawFaultGroups
        RepeatedDrawGroups = $repeatedDrawGroups
        UnfinishedSubmissionGroups = $unfinishedSubmissionGroups
        MedianMs = $medianText
        MaximumMs = $maximumText
    }
}

function Format-IntervalSummary {
    param(
        [string]$Name,
        [object]$Summary
    )

    return [string]::Format(
        $script:InvariantCulture,
        '{0} n={1} missing={2} ambiguous={3} reversed={4} median_ms={5} max_ms={6}',
        $Name,
        $Summary.Count,
        $Summary.Missing,
        $Summary.Ambiguous,
        $Summary.Reversed,
        $Summary.MedianMs,
        $Summary.MaximumMs)
}

function Invoke-Inspector {
    $absoluteDrivePath = $InputPath -match '^[A-Za-z]:[\\/]'
    $uncRoot = [System.IO.Path]::GetPathRoot($InputPath)
    $absoluteUncPath = $InputPath.StartsWith('\\') -and $uncRoot.Length -gt 2
    if (-not [System.IO.Path]::IsPathRooted($InputPath) -or (-not $absoluteDrivePath -and -not $absoluteUncPath)) {
        Stop-InvalidRun 'input-path-must-be-absolute'
    }
    if ($InputPath.EndsWith('.incomplete', [System.StringComparison]::OrdinalIgnoreCase)) {
        Stop-InvalidRun 'incomplete-artifact'
    }

    $stream = $null
    try {
        $stream = [System.IO.File]::Open(
            $InputPath,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::Read,
            [System.IO.FileShare]::Read)
        $length = $stream.Length
    }
    catch {
        Stop-InvalidRun 'input-unavailable'
    }

    $script:FileSize = $length.ToString($script:InvariantCulture)
    if ($length -gt $script:MaxFileBytes) {
        $stream.Dispose()
        Stop-InvalidRun 'file-too-large'
    }
    if ($length -lt 0) {
        $stream.Dispose()
        Stop-InvalidRun 'input-size-invalid'
    }

    $readFailed = $false
    $bytes = $null
    try {
        $bytes = New-Object byte[] ([int]$length)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $read = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($read -le 0) { $readFailed = $true; break }
            $offset += $read
        }
        if (-not $readFailed -and $stream.ReadByte() -ne -1) { $readFailed = $true }
    }
    catch { $readFailed = $true }
    finally { $stream.Dispose() }
    if ($readFailed) { Stop-InvalidRun 'input-changed-or-read-failed' }

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $digest = $sha.ComputeHash($bytes) }
    finally { $sha.Dispose() }
    $script:FileSha256 = [System.BitConverter]::ToString($digest).Replace('-', '')

    if ($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191) {
        Stop-InvalidRun 'utf8-bom-not-allowed'
    }

    $encoding = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList @($false, $true)
    try { $text = $encoding.GetString($bytes) }
    catch { Stop-InvalidRun 'utf8-invalid' }

    $lineReader = New-Object System.IO.StringReader($text)
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $script:RecordCount = '0'
    $line = $null
    try {
        while ($null -ne ($line = $lineReader.ReadLine())) {
            $script:RecordCount = ($lines.Count + 1).ToString($script:InvariantCulture)
            if ($line.Length -eq 0) { Stop-InvalidRun 'blank-record' }
            if ($lines.Count -ge ($script:MaxEvents + 2)) { Stop-InvalidRun 'too-many-records' }
            $lines.Add($line)
        }
    }
    finally { $lineReader.Dispose() }

    if ($lines.Count -lt 2) { Stop-InvalidRun 'header-or-footer-missing' }

    $records = New-Object 'System.Collections.Generic.List[object]'
    foreach ($jsonLine in $lines) {
        try { $record = ConvertFrom-Json -InputObject $jsonLine -ErrorAction Stop }
        catch { Stop-InvalidRun 'malformed-json' }
        $records.Add($record)
    }

    $headerFields = @('type', 'version', 'runId', 'stopwatchFrequency', 'runStartTick', 'collectionStartTick')
    $eventFields = @(
        'type', 'version', 'kind', 'tick', 'requestSequence', 'longitude', 'latitude', 'zoom',
        'viewportWidth', 'viewportHeight', 'deviceScale', 'generation', 'submissionRevision',
        'presentationRevision', 'frameCameraDigest', 'frameViewportDigest'
    )
    $footerFields = @(
        'type', 'version', 'stopTick', 'readerCompletionObservedTick', 'droppedEventCount',
        'firstDropReason', 'sinkFailureCount', 'firstSinkExceptionType', 'producerFailureCount',
        'firstProducerExceptionType', 'readerExceptionType', 'drainTimedOut',
        'requestCorrelationLossCount', 'savedEventCount', 'rejectedEventCount', 'valid', 'invalidReason'
    )
    $allowedKinds = @(
        'CameraCommitted', 'SessionSubmitted', 'FrameAcquired', 'SkiaDrawStarted',
        'SkiaDrawCompleted', 'AdapterAccepted', 'DrawFault', 'SkiaDrawAborted'
    )

    $header = $records[0]
    Assert-ExactFieldSet -Object $header -ExpectedNames $headerFields
    if ((Read-String -Object $header -Name 'type') -cne 'header') { Stop-InvalidRun 'record-order-invalid' }
    $version = Read-Int64 -Object $header -Name 'version'
    if ($version -notin @(1, 2, 3)) { Stop-InvalidRun 'version-unsupported' }
    if ($version -ge 2) { $eventFields += 'renderTiming' }
    [void](Read-String -Object $header -Name 'runId')
    $frequency = Read-Int64 -Object $header -Name 'stopwatchFrequency'
    $runStartTick = Read-Int64 -Object $header -Name 'runStartTick'
    $collectionStartTick = Read-Int64 -Object $header -Name 'collectionStartTick'
    if ($frequency -le 0 -or $runStartTick -le 0 -or $collectionStartTick -le 0) {
        Stop-InvalidRun 'header-tick-or-frequency-invalid'
    }

    $footer = $records[$records.Count - 1]
    Assert-ExactFieldSet -Object $footer -ExpectedNames $footerFields
    if ((Read-String -Object $footer -Name 'type') -cne 'footer') { Stop-InvalidRun 'record-order-invalid' }
    if ((Read-Int64 -Object $footer -Name 'version') -ne $version) { Stop-InvalidRun 'version-unsupported' }
    $stopTick = Read-Int64 -Object $footer -Name 'stopTick'
    $readerCompletionObservedTick = Read-Int64 -Object $footer -Name 'readerCompletionObservedTick'
    $droppedCount = Read-Int64 -Object $footer -Name 'droppedEventCount'
    $firstDropReason = Read-String -Object $footer -Name 'firstDropReason' -AllowNull
    $sinkFailureCount = Read-Int64 -Object $footer -Name 'sinkFailureCount'
    $firstSinkExceptionType = Read-String -Object $footer -Name 'firstSinkExceptionType' -AllowNull
    $producerFailureCount = Read-Int64 -Object $footer -Name 'producerFailureCount'
    $firstProducerExceptionType = Read-String -Object $footer -Name 'firstProducerExceptionType' -AllowNull
    $readerExceptionType = Read-String -Object $footer -Name 'readerExceptionType' -AllowNull
    $drainTimedOut = Read-Boolean -Object $footer -Name 'drainTimedOut'
    $correlationLossCount = Read-Int64 -Object $footer -Name 'requestCorrelationLossCount'
    $savedEventCount = Read-Int64 -Object $footer -Name 'savedEventCount'
    $rejectedEventCount = Read-Int64 -Object $footer -Name 'rejectedEventCount'
    $valid = Read-Boolean -Object $footer -Name 'valid'
    $invalidReason = Read-String -Object $footer -Name 'invalidReason' -AllowNull

    if ($stopTick -le 0 -or $readerCompletionObservedTick -le 0 -or
        $runStartTick -gt $collectionStartTick -or
        $collectionStartTick -gt $stopTick -or
        $stopTick -gt $readerCompletionObservedTick) {
        Stop-InvalidRun 'run-tick-window-invalid'
    }

    $eventCount = $records.Count - 2
    if ($eventCount -gt $script:MaxEvents) { Stop-InvalidRun 'too-many-events' }
    if ($savedEventCount -ne $eventCount) { Stop-InvalidRun 'saved-event-count-mismatch' }
    if (-not $valid -or $null -ne $invalidReason) { Stop-InvalidRun 'footer-invalid' }
    if ($droppedCount -lt 0 -or $sinkFailureCount -lt 0 -or $producerFailureCount -lt 0 -or
        $correlationLossCount -lt 0 -or $rejectedEventCount -lt 0) {
        Stop-InvalidRun 'ledger-count-invalid'
    }
    if ($droppedCount -ne 0 -or $null -ne $firstDropReason -or
        $sinkFailureCount -ne 0 -or $null -ne $firstSinkExceptionType -or
        $producerFailureCount -ne 0 -or $null -ne $firstProducerExceptionType -or
        $null -ne $readerExceptionType -or $drainTimedOut -or
        $correlationLossCount -ne 0 -or $rejectedEventCount -ne 0) {
        Stop-InvalidRun 'ledger-not-clean'
    }

    $events = New-Object 'System.Collections.Generic.List[object]'
    for ($index = 1; $index -lt ($records.Count - 1); $index++) {
        $record = $records[$index]
        Assert-ExactFieldSet -Object $record -ExpectedNames $eventFields
        if ((Read-String -Object $record -Name 'type') -cne 'event') { Stop-InvalidRun 'record-order-invalid' }
        if ((Read-Int64 -Object $record -Name 'version') -ne $version) { Stop-InvalidRun 'version-unsupported' }
        $kind = Read-String -Object $record -Name 'kind'
        if ($allowedKinds -cnotcontains $kind) { Stop-InvalidRun 'event-kind-unsupported' }
        $tick = Read-Int64 -Object $record -Name 'tick'
        $sequence = Read-Int64 -Object $record -Name 'requestSequence'
        $longitude = Read-FiniteNumber -Object $record -Name 'longitude'
        $latitude = Read-FiniteNumber -Object $record -Name 'latitude'
        $zoom = Read-FiniteNumber -Object $record -Name 'zoom'
        $viewportWidth = Read-FiniteNumber -Object $record -Name 'viewportWidth'
        $viewportHeight = Read-FiniteNumber -Object $record -Name 'viewportHeight'
        $deviceScale = Read-FiniteNumber -Object $record -Name 'deviceScale'
        $generation = Read-Int64 -Object $record -Name 'generation' -AllowNull
        $submissionRevision = Read-Int64 -Object $record -Name 'submissionRevision' -AllowNull
        $presentationRevision = Read-Int64 -Object $record -Name 'presentationRevision' -AllowNull
        $frameCameraDigest = Read-String -Object $record -Name 'frameCameraDigest' -AllowNull
        $frameViewportDigest = Read-String -Object $record -Name 'frameViewportDigest' -AllowNull
        $timing = $null
        if ($version -ge 2) {
            $timing = Get-ExactField -Object $record -Name 'renderTiming'
            $isTerminal = $kind -cin @('SkiaDrawCompleted', 'DrawFault', 'SkiaDrawAborted')
            # Legacy single-source MapFrame is not instrumented by C1. Keep its events readable,
            # but report missing stage coverage instead of treating them as zero-duration samples.
            if (-not $isTerminal -and $null -ne $timing) { Stop-InvalidRun 'render-timing-event-shape' }
            if ($null -ne $timing) {
                $timingFields = @(
                    'beginFrameTicks', 'geometryTicks', 'labelsTicks', 'terminalTicks', 'totalTicks',
                    'geometrySliceCount', 'labelPlacementCount', 'isComplete', 'noOp', 'fault')
                if ($version -eq 3) { $timingFields += @('geometryTimingValid',
                    'geometryPrepareTicks', 'geometryDrawTicks', 'geometryCleanupTicks',
                    'geometryPrepareCount', 'geometryDrawCount', 'geometryCleanupCount') }
                Assert-ExactFieldSet -Object $timing -ExpectedNames $timingFields
                $total = Read-Int64 -Object $timing -Name 'totalTicks'
                $sum = [decimal]0
                foreach ($field in @('beginFrameTicks', 'geometryTicks', 'labelsTicks', 'terminalTicks')) {
                    $duration = Read-Int64 -Object $timing -Name $field -AllowNull
                    if ($null -ne $duration) {
                        if ($duration -lt 0) { Stop-InvalidRun 'render-timing-negative' }
                        $sum += [decimal]$duration
                    }
                }
                if ($total -lt 0 -or $sum -gt [decimal]$total) { Stop-InvalidRun 'render-timing-total' }
                foreach ($field in @('geometrySliceCount', 'labelPlacementCount')) {
                    $count = Read-Int64 -Object $timing -Name $field
                    if ($count -lt 0 -or $count -gt [int]::MaxValue) { Stop-InvalidRun 'render-timing-count' }
                }
                [void](Read-Boolean -Object $timing -Name 'isComplete')
                $fault = Read-Boolean -Object $timing -Name 'fault'
                $noOp = Get-ExactField -Object $timing -Name 'noOp'
                if ($null -ne $noOp -and $noOp -isnot [bool]) { Stop-InvalidRun 'render-timing-noop' }
                if ($fault -ne ($kind -ceq 'DrawFault')) { Stop-InvalidRun 'render-timing-fault' }
                if ($null -eq $timing.beginFrameTicks -or $null -eq $timing.terminalTicks) {
                    Stop-InvalidRun 'render-timing-reached-shape'
                }
                if ($noOp -eq $true -and ($null -ne $timing.geometryTicks -or $null -ne $timing.labelsTicks)) {
                    Stop-InvalidRun 'render-timing-noop'
                }
                if ($kind -ceq 'SkiaDrawCompleted' -and ($null -eq $noOp -or
                    ($noOp -eq $false -and ($null -eq $timing.geometryTicks -or $null -eq $timing.labelsTicks)))) {
                    Stop-InvalidRun 'render-timing-success-shape'
                }
                if ($null -eq $noOp -and ($null -ne $timing.geometryTicks -or $null -ne $timing.labelsTicks)) {
                    Stop-InvalidRun 'render-timing-reached-shape'
                }
                if ($null -eq $timing.geometryTicks -and $null -ne $timing.labelsTicks) {
                    Stop-InvalidRun 'render-timing-reached-shape'
                }
                if ($version -eq 3) {
                    $geometryValid = Read-Boolean -Object $timing -Name 'geometryTimingValid'
                    $geometrySum = [decimal]0
                    foreach ($stage in @('Prepare', 'Draw', 'Cleanup')) {
                        $stageCount = Read-Int64 -Object $timing -Name ('geometry' + $stage + 'Count')
                        $stageTicks = Read-Int64 -Object $timing -Name ('geometry' + $stage + 'Ticks') -AllowNull
                        if ($stageCount -lt 0 -or $stageCount -gt [int]::MaxValue -or
                            ($null -ne $stageTicks -and $stageTicks -lt 0)) { Stop-InvalidRun 'geometry-timing-range' }
                        if (-not $geometryValid) {
                            if ($stageCount -ne 0 -or $null -ne $stageTicks) { Stop-InvalidRun 'geometry-timing-invalid-shape' }
                        } elseif (($stageCount -eq 0) -ne ($null -eq $stageTicks)) {
                            Stop-InvalidRun 'geometry-timing-count-null'
                        }
                        if ($null -ne $stageTicks) { $geometrySum += [decimal]$stageTicks }
                    }
                    if ($geometryValid) {
                        if ($timing.geometryDrawCount -gt $timing.geometryPrepareCount -or
                            $timing.geometryCleanupCount -ne $timing.geometryPrepareCount -or
                            $timing.geometryPrepareCount -gt $timing.geometrySliceCount) {
                            Stop-InvalidRun 'geometry-timing-count-relation'
                        }
                        if ($geometrySum -gt [long]::MaxValue -or
                            ($timing.geometryPrepareCount -gt 0 -and $null -eq $timing.geometryTicks) -or
                            ($null -ne $timing.geometryTicks -and $geometrySum -gt [decimal]$timing.geometryTicks)) {
                            Stop-InvalidRun 'geometry-timing-outer-or-overflow'
                        }
                    }
                }
            }
        }

        if ($tick -lt $collectionStartTick -or $tick -gt $readerCompletionObservedTick) {
            Stop-InvalidRun 'event-outside-run-window'
        }

        if ($kind -ceq 'CameraCommitted') {
            if ($null -ne $generation -or $null -ne $submissionRevision -or $null -ne $presentationRevision -or
                $null -ne $frameCameraDigest -or $null -ne $frameViewportDigest) {
                Stop-InvalidRun 'event-identity-shape-invalid'
            }
        }
        elseif ($kind -ceq 'SessionSubmitted') {
            if ($null -eq $generation -or $null -eq $submissionRevision -or
                $null -ne $presentationRevision -or $null -ne $frameCameraDigest -or $null -ne $frameViewportDigest) {
                Stop-InvalidRun 'event-identity-shape-invalid'
            }
        }
        else {
            if ($null -eq $generation -or $null -eq $submissionRevision -or $null -eq $presentationRevision -or
                $null -eq $frameCameraDigest -or $null -eq $frameViewportDigest) {
                Stop-InvalidRun 'event-identity-shape-invalid'
            }
        }

        $requestKey = Join-KeyParts -Parts @(
            (Format-Int64 $sequence),
            (Format-Number $longitude),
            (Format-Number $latitude),
            (Format-Number $zoom),
            (Format-Number $viewportWidth),
            (Format-Number $viewportHeight),
            (Format-Number $deviceScale)
        )
        $scalarSignature = Join-KeyParts -Parts @(
            (Format-Number $longitude),
            (Format-Number $latitude),
            (Format-Number $zoom),
            (Format-Number $viewportWidth),
            (Format-Number $viewportHeight),
            (Format-Number $deviceScale)
        )
        $submissionKey = $null
        $drawKey = $null
        if ($null -ne $generation -and $null -ne $submissionRevision) {
            $submissionKey = Join-KeyParts -Parts @(
                $requestKey,
                (Format-Int64 $generation),
                (Format-Int64 $submissionRevision)
            )
        }
        if ($null -ne $submissionKey -and $null -ne $presentationRevision -and
            $null -ne $frameCameraDigest -and $null -ne $frameViewportDigest) {
            $drawKey = Join-KeyParts -Parts @(
                $submissionKey,
                (Format-Int64 $presentationRevision),
                $frameCameraDigest,
                $frameViewportDigest
            )
        }

        $events.Add([pscustomobject]@{
            Kind = $kind
            Tick = $tick
            RequestSequence = (Format-Int64 $sequence)
            RequestKey = $requestKey
            ScalarSignature = $scalarSignature
            SubmissionKey = $submissionKey
            DrawKey = $drawKey
            Timing = $timing
        })
    }

    foreach ($sequenceGroup in @($events | Group-Object -Property RequestSequence -CaseSensitive)) {
        $expectedSignature = $sequenceGroup.Group[0].ScalarSignature
        foreach ($event in $sequenceGroup.Group) {
            if ($event.ScalarSignature -cne $expectedSignature) {
                Stop-InvalidRun 'request-identity-conflict'
            }
        }
    }

    $cameraSubmissionGroups = @($events | Where-Object {
        $_.Kind -ceq 'CameraCommitted' -or $_.Kind -ceq 'SessionSubmitted'
    } | Group-Object -Property RequestKey -CaseSensitive)
    $submissionFrameGroups = @($events | Where-Object {
        $_.Kind -ceq 'SessionSubmitted' -or $_.Kind -ceq 'FrameAcquired'
    } | Group-Object -Property SubmissionKey -CaseSensitive)
    $drawGroups = @($events | Where-Object {
        $_.Kind -cin @('SkiaDrawStarted', 'SkiaDrawCompleted', 'DrawFault', 'SkiaDrawAborted')
    } | Group-Object -Property DrawKey -CaseSensitive)

    $cameraSubmission = Get-GroupedIntervalSummary -Groups $cameraSubmissionGroups `
        -LeftKind 'CameraCommitted' -RightKind 'SessionSubmitted' -Frequency $frequency
    $submissionFrame = Get-GroupedIntervalSummary -Groups $submissionFrameGroups `
        -LeftKind 'SessionSubmitted' -RightKind 'FrameAcquired' -Frequency $frequency -CountUnfinishedSubmission
    $draw = Get-GroupedIntervalSummary -Groups $drawGroups `
        -LeftKind 'SkiaDrawStarted' -RightKind 'SkiaDrawCompleted' -Frequency $frequency -IncludeDrawFaults

    $kindCounts = @{}
    foreach ($kind in $allowedKinds) {
        $matchingEvents = @($events | Where-Object { $_.Kind -ceq $kind })
        $kindCounts[$kind] = $matchingEvents.Count
    }
    $requestGroups = @($events | Group-Object -Property RequestSequence -CaseSensitive | Sort-Object { [long]$_.Name })

    $summary = New-Object 'System.Collections.Generic.List[string]'
    $summary.Add([string]::Format(
        $script:InvariantCulture,
        'status=valid sha256={0} bytes={1} records={2} events={3} distinct_requests={4}',
        $script:FileSha256, $script:FileSize, $script:RecordCount, $events.Count, $requestGroups.Count))
    $summary.Add([string]::Format(
        $script:InvariantCulture,
        'event_counts CameraCommitted={0} SessionSubmitted={1} FrameAcquired={2} SkiaDrawStarted={3} SkiaDrawCompleted={4} AdapterAccepted={5} DrawFault={6}',
        $kindCounts['CameraCommitted'], $kindCounts['SessionSubmitted'], $kindCounts['FrameAcquired'],
        $kindCounts['SkiaDrawStarted'], $kindCounts['SkiaDrawCompleted'], $kindCounts['AdapterAccepted'],
        $kindCounts['DrawFault']))
    foreach ($requestGroup in $requestGroups) {
        $requestKindCounts = @{}
        foreach ($kind in $allowedKinds) {
            $requestKindCounts[$kind] = @($requestGroup.Group | Where-Object { $_.Kind -ceq $kind }).Count
        }
        $summary.Add([string]::Format(
            $script:InvariantCulture,
            'request_kind_counts sequence={0} CameraCommitted={1} SessionSubmitted={2} FrameAcquired={3} SkiaDrawStarted={4} SkiaDrawCompleted={5} AdapterAccepted={6} DrawFault={7}',
            $requestGroup.Name, $requestKindCounts['CameraCommitted'], $requestKindCounts['SessionSubmitted'],
            $requestKindCounts['FrameAcquired'], $requestKindCounts['SkiaDrawStarted'],
            $requestKindCounts['SkiaDrawCompleted'], $requestKindCounts['AdapterAccepted'],
            $requestKindCounts['DrawFault']))
    }
    $summary.Add([string]::Format(
        $script:InvariantCulture,
        'request_anomalies incomplete_submissions={0} repeated_draw_groups={1} draw_fault_groups={2}',
        $submissionFrame.UnfinishedSubmissionGroups,
        $draw.RepeatedDrawGroups, $draw.DrawFaultGroups))
    $summary.Add((Format-IntervalSummary -Name 'C->S' -Summary $cameraSubmission))
    $summary.Add((Format-IntervalSummary -Name 'S->F' -Summary $submissionFrame))
    $summary.Add((Format-IntervalSummary -Name 'draw' -Summary $draw))
    if ($version -ge 2) {
        $terminalEvents = @($events | Where-Object { $null -ne $_.Timing })
        $missingTiming = @($events | Where-Object {
            $_.Kind -cin @('SkiaDrawCompleted', 'DrawFault', 'SkiaDrawAborted') -and $null -eq $_.Timing
        }).Count
        $summary.Add(('render_coverage measured={0} missing={1}' -f $terminalEvents.Count, $missingTiming))
        foreach ($event in $terminalEvents) {
            $summary.Add(('render request={0} frame={1} complete={2} noop={3} fault={4} placements={5} slices={6}' -f
                $event.RequestSequence, $event.DrawKey, $event.Timing.isComplete, $event.Timing.noOp,
                $event.Timing.fault, $event.Timing.labelPlacementCount, $event.Timing.geometrySliceCount))
            if ($version -eq 3) {
                $summary.Add(('geometry_reached request={0} frame={1} valid={2} prepare={3} draw={4} cleanup={5}' -f
                    $event.RequestSequence, $event.DrawKey, $event.Timing.geometryTimingValid,
                    $event.Timing.geometryPrepareCount, $event.Timing.geometryDrawCount, $event.Timing.geometryCleanupCount))
            }
        }
        $summary.Add(('draw_aborted n={0}' -f @($events | Where-Object { $_.Kind -ceq 'SkiaDrawAborted' }).Count))
        # Partial obsolete work is not a successful complete-draw performance sample.
        foreach ($group in @($terminalEvents | Where-Object { $_.Kind -cne 'SkiaDrawAborted' } | Group-Object {
            '{0}/{1}/{2}' -f $_.Timing.isComplete, $_.Timing.noOp, $_.Timing.fault
        })) {
            $metricEvents = @($group.Group)
            $stageFields = @('geometryTicks', 'labelsTicks', 'terminalTicks', 'totalTicks', 'unclassifiedTicks')
            if ($version -eq 3) {
                $metricEvents = @($group.Group | Where-Object { $_.Timing.geometryTimingValid })
                $summary.Add(('geometry_coverage class={0} valid={1} invalid={2}' -f
                    $group.Name, $metricEvents.Count, ($group.Count - $metricEvents.Count)))
                $stageFields += @('geometryPrepareTicks', 'geometryDrawTicks', 'geometryCleanupTicks', 'geometryUnclassifiedTicks')
            }
            foreach ($field in $stageFields) {
                $values = @($metricEvents | ForEach-Object {
                    if ($field -eq 'geometryUnclassifiedTicks') {
                        if ($null -ne $_.Timing.geometryTicks) {
                            $inner = [decimal]0
                            foreach ($stage in @('geometryPrepareTicks', 'geometryDrawTicks', 'geometryCleanupTicks')) {
                                if ($null -ne $_.Timing.$stage) { $inner += [decimal]$_.Timing.$stage }
                            }
                            ([double]([decimal]$_.Timing.geometryTicks - $inner) * 1000.0) / $frequency
                        }
                    }
                    elseif ($field -eq 'unclassifiedTicks') {
                        $known = [decimal]0
                        foreach ($stage in @('beginFrameTicks', 'geometryTicks', 'labelsTicks', 'terminalTicks')) {
                            if ($null -ne $_.Timing.$stage) { $known += [decimal]$_.Timing.$stage }
                        }
                        ([double]([decimal]$_.Timing.totalTicks - $known) * 1000.0) / $frequency
                    } elseif ($null -ne $_.Timing.$field) {
                        ([double]$_.Timing.$field * 1000.0) / $frequency
                    }
                } | Sort-Object)
                $median = 'not-computable'; $maximum = 'not-computable'
                if ($values.Count -gt 0) {
                    $middle = [int][math]::Floor($values.Count / 2.0)
                    $m = [double]$values[$middle]
                    if ($values.Count % 2 -eq 0) { $m = ($m + [double]$values[$middle - 1]) / 2.0 }
                    $median = Format-Number $m
                    $maximum = Format-Number ([double]$values[-1])
                }
                $summary.Add(('render_stage class={0} stage={1} n={2} median_ms={3} max_ms={4}' -f
                    $group.Name, $field, $values.Count, $median, $maximum))
            }
        }
    }
    return [string]::Join("`n", $summary.ToArray())
}

try {
    $output = Invoke-Inspector
    Write-Output $output
}
catch {
    if ([string]::IsNullOrEmpty($script:InvalidReason)) {
        $script:InvalidReason = 'inspection-failed'
    }
    Write-Output ([string]::Format(
        $script:InvariantCulture,
        'status=invalid reason={0} sha256={1} bytes={2} records={3}',
        $script:InvalidReason, $script:FileSha256, $script:FileSize, $script:RecordCount))
}
