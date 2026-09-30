[CmdletBinding()]
param()

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -ne 1) {
    Write-Output 'FAIL requires-Windows-PowerShell-5.1'
    exit 1
}

$script:TestCount = 0
$script:FailureCount = 0
$script:Utf8NoBom = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList @($false)
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script:InspectorPath = Join-Path $repoRoot 'tools\r0-short-raw-inspect.ps1'
$script:TempDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('r0-raw-inspect-' + [guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($script:TempDirectory)

function Assert-ContainsText {
    param(
        [string]$Text,
        [string]$Expected,
        [string]$Name
    )

    $script:TestCount++
    if ($Text.IndexOf($Expected, [System.StringComparison]::Ordinal) -ge 0) {
        Write-Output ('PASS ' + $Name)
    }
    else {
        $script:FailureCount++
        Write-Output ('FAIL ' + $Name)
    }
}

function Assert-NotContainsText {
    param(
        [string]$Text,
        [string]$Unexpected,
        [string]$Name
    )

    $script:TestCount++
    if ($Text.IndexOf($Unexpected, [System.StringComparison]::Ordinal) -lt 0) {
        Write-Output ('PASS ' + $Name)
    }
    else {
        $script:FailureCount++
        Write-Output ('FAIL ' + $Name)
    }
}

function Assert-EqualText {
    param(
        [string]$Actual,
        [string]$Expected,
        [string]$Name
    )

    $script:TestCount++
    if ([string]::Equals($Actual, $Expected, [System.StringComparison]::Ordinal)) {
        Write-Output ('PASS ' + $Name)
    }
    else {
        $script:FailureCount++
        Write-Output ('FAIL ' + $Name)
    }
}

function New-TestPath {
    param([string]$Name)
    return Join-Path $script:TempDirectory ($Name + '.jsonl')
}

function New-TestEvent {
    param(
        [string]$Kind,
        [long]$Tick,
        [long]$Sequence = 1
    )

    $event = [ordered]@{
        type = 'event'
        version = 1
        kind = $Kind
        tick = $Tick
        requestSequence = $Sequence
        longitude = 135.5
        latitude = 34.7
        zoom = 7.25
        viewportWidth = 1280
        viewportHeight = 720
        deviceScale = 1.5
        generation = $null
        submissionRevision = $null
        presentationRevision = $null
        frameCameraDigest = $null
        frameViewportDigest = $null
    }

    if ($Kind -ceq 'SessionSubmitted') {
        $event['generation'] = 11
        $event['submissionRevision'] = 21
    }
    elseif ($Kind -in @('FrameAcquired', 'SkiaDrawStarted', 'SkiaDrawCompleted', 'AdapterAccepted', 'DrawFault')) {
        $event['generation'] = 11
        $event['submissionRevision'] = 21
        $event['presentationRevision'] = 31
        $event['frameCameraDigest'] = 'camera-digest-a'
        $event['frameViewportDigest'] = 'viewport-digest-a'
    }
    return $event
}

function New-TestHeader {
    return [ordered]@{
        type = 'header'
        version = 1
        runId = '0123456789abcdef0123456789abcdef'
        stopwatchFrequency = 1000
        runStartTick = 100
        collectionStartTick = 150
    }
}

function New-TestFooter {
    param(
        [int]$SavedEventCount,
        [long]$StopTick = 260,
        [long]$ReaderCompletionObservedTick = 300
    )

    return [ordered]@{
        type = 'footer'
        version = 1
        stopTick = $StopTick
        readerCompletionObservedTick = $ReaderCompletionObservedTick
        droppedEventCount = 0
        firstDropReason = $null
        sinkFailureCount = 0
        firstSinkExceptionType = $null
        producerFailureCount = 0
        firstProducerExceptionType = $null
        readerExceptionType = $null
        drainTimedOut = $false
        requestCorrelationLossCount = 0
        savedEventCount = $SavedEventCount
        rejectedEventCount = 0
        valid = $true
        invalidReason = $null
    }
}

function Write-TestRun {
    param(
        [string]$Path,
        [object[]]$Events,
        [hashtable]$FooterOverrides = @{},
        [hashtable]$HeaderOverrides = @{},
        [switch]$OmitFooter
    )

    $header = New-TestHeader
    foreach ($key in $HeaderOverrides.Keys) { $header[$key] = $HeaderOverrides[$key] }
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $lines.Add((ConvertTo-Json -InputObject $header -Depth 6 -Compress))
    foreach ($event in $Events) {
        $lines.Add((ConvertTo-Json -InputObject $event -Depth 6 -Compress))
    }
    if (-not $OmitFooter) {
        $footer = New-TestFooter -SavedEventCount $Events.Count
        foreach ($key in $FooterOverrides.Keys) { $footer[$key] = $FooterOverrides[$key] }
        $lines.Add((ConvertTo-Json -InputObject $footer -Depth 6 -Compress))
    }

    $contents = [string]::Join("`n", $lines.ToArray()) + "`n"
    [System.IO.File]::WriteAllText($Path, $contents, $script:Utf8NoBom)
}

function Write-TestRecords {
    param(
        [string]$Path,
        [object[]]$Records
    )

    $lines = New-Object 'System.Collections.Generic.List[string]'
    foreach ($record in $Records) {
        $lines.Add((ConvertTo-Json -InputObject $record -Depth 6 -Compress))
    }
    $contents = [string]::Join("`n", $lines.ToArray()) + "`n"
    [System.IO.File]::WriteAllText($Path, $contents, $script:Utf8NoBom)
}

function Invoke-InspectorForTest {
    param([string]$Path)
    $output = @(& $script:InspectorPath -InputPath $Path 2>$null)
    return [string]::Join("`n", [string[]]$output)
}

function Assert-RunInvalidWithoutIntervals {
    param(
        [string]$Name,
        [string]$Output,
        [string]$Reason
    )

    Assert-ContainsText -Text $Output -Expected ('status=invalid reason=' + $Reason) -Name ($Name + '-invalid')
    Assert-NotContainsText -Text $Output -Unexpected 'C->S n=' -Name ($Name + '-no-performance-metrics')
}

try {
    $validPath = New-TestPath 'valid-unsorted-lines'
    $validEvents = @(
        (New-TestEvent 'SessionSubmitted' 210),
        (New-TestEvent 'CameraCommitted' 200),
        (New-TestEvent 'FrameAcquired' 230),
        (New-TestEvent 'SkiaDrawStarted' 240),
        (New-TestEvent 'SkiaDrawCompleted' 245),
        (New-TestEvent 'AdapterAccepted' 250),
        (New-TestEvent 'SessionSubmitted' 230 2),
        (New-TestEvent 'CameraCommitted' 210 2),
        (New-TestEvent 'FrameAcquired' 260 2),
        (New-TestEvent 'SkiaDrawStarted' 270 2),
        (New-TestEvent 'SkiaDrawCompleted' 280 2),
        (New-TestEvent 'AdapterAccepted' 290 2)
    )
    Write-TestRun -Path $validPath -Events $validEvents
    $validBytesBefore = [System.IO.File]::ReadAllBytes($validPath)
    $valid = Invoke-InspectorForTest -Path $validPath
    $validBytesAfter = [System.IO.File]::ReadAllBytes($validPath)
    Assert-ContainsText -Text $valid -Expected 'status=valid' -Name 'valid-run-and-null-identity-shapes'
    Assert-ContainsText -Text $valid -Expected 'C->S n=2 missing=0 ambiguous=0 reversed=0 median_ms=15 max_ms=20' -Name 'valid-camera-to-session-even-median'
    Assert-ContainsText -Text $valid -Expected 'S->F n=2 missing=0 ambiguous=0 reversed=0 median_ms=25 max_ms=30' -Name 'valid-session-to-frame-even-median'
    Assert-ContainsText -Text $valid -Expected 'draw n=2 missing=0 ambiguous=0 reversed=0 median_ms=7.5 max_ms=10' -Name 'valid-draw-identity-even-median'
    Assert-NotContainsText -Text $valid -Unexpected $validPath -Name 'summary-hides-input-path'
    Assert-NotContainsText -Text $valid -Unexpected 'camera-digest-a' -Name 'summary-hides-frame-camera-digest'
    Assert-NotContainsText -Text $valid -Unexpected 'viewport-digest-a' -Name 'summary-hides-frame-viewport-digest'
    Assert-ContainsText -Text $valid -Expected 'distinct_requests=2' -Name 'distinct-request-total-is-named'
    Assert-EqualText -Actual ([System.Convert]::ToBase64String($validBytesAfter)) `
        -Expected ([System.Convert]::ToBase64String($validBytesBefore)) -Name 'input-is-read-only'
    $powershellExe = Join-Path $PSHOME 'powershell.exe'
    $cliOutput = @(& $powershellExe -NoProfile -ExecutionPolicy Bypass -File $script:InspectorPath -InputPath $validPath 2>$null)
    Assert-EqualText -Actual ([string]::Join("`n", [string[]]$cliOutput)) `
        -Expected $valid -Name 'documented-powershell-cli-output'

    $requestKindCountsPath = New-TestPath 'per-request-kind-event-counts'
    $requestKindEvents = @(
        (New-TestEvent 'CameraCommitted' 200 10),
        (New-TestEvent 'CameraCommitted' 201 10),
        (New-TestEvent 'SessionSubmitted' 205 10),
        (New-TestEvent 'SkiaDrawStarted' 210 10),
        (New-TestEvent 'SkiaDrawStarted' 211 10),
        (New-TestEvent 'SkiaDrawCompleted' 215 10),
        (New-TestEvent 'DrawFault' 216 10),
        (New-TestEvent 'SessionSubmitted' 205 20),
        (New-TestEvent 'FrameAcquired' 220 20),
        (New-TestEvent 'AdapterAccepted' 230 20)
    )
    foreach ($event in $requestKindEvents | Where-Object { $_['requestSequence'] -eq 10 }) {
        $event['longitude'] = 136.9876543
    }
    Write-TestRun -Path $requestKindCountsPath -Events $requestKindEvents
    $requestKindCounts = Invoke-InspectorForTest -Path $requestKindCountsPath
    Assert-ContainsText -Text $requestKindCounts `
        -Expected 'request_kind_counts sequence=10 CameraCommitted=2 SessionSubmitted=1 FrameAcquired=0 SkiaDrawStarted=2 SkiaDrawCompleted=1 AdapterAccepted=0 DrawFault=1' `
        -Name 'request-10-has-seven-event-kind-counts'
    Assert-ContainsText -Text $requestKindCounts `
        -Expected 'request_kind_counts sequence=20 CameraCommitted=0 SessionSubmitted=1 FrameAcquired=1 SkiaDrawStarted=0 SkiaDrawCompleted=0 AdapterAccepted=1 DrawFault=0' `
        -Name 'request-20-has-seven-event-kind-counts'
    Assert-ContainsText -Text $requestKindCounts -Expected 'distinct_requests=2' -Name 'per-request-counts-keep-distinct-total'
    Assert-NotContainsText -Text $requestKindCounts -Unexpected '136.9876543' -Name 'per-request-summary-hides-camera-scalars'
    Assert-NotContainsText -Text $requestKindCounts -Unexpected 'camera-digest-a' -Name 'per-request-summary-hides-frame-digests'

    $ledgerVariants = @(
        @{ Name = 'drop-count'; Fields = @{ droppedEventCount = 1; firstDropReason = 'QueueFull' } },
        @{ Name = 'sink-failure'; Fields = @{ sinkFailureCount = 1; firstSinkExceptionType = 'TestSinkException' } },
        @{ Name = 'producer-failure'; Fields = @{ producerFailureCount = 1; firstProducerExceptionType = 'TestProducerException' } },
        @{ Name = 'reader-exception'; Fields = @{ readerExceptionType = 'TestReaderException' } },
        @{ Name = 'drain-timeout'; Fields = @{ drainTimedOut = $true } },
        @{ Name = 'correlation-loss'; Fields = @{ requestCorrelationLossCount = 1 } },
        @{ Name = 'rejected-event'; Fields = @{ rejectedEventCount = 1 } },
        @{ Name = 'first-drop-reason-with-zero-count'; Fields = @{ firstDropReason = 'QueueFull' } },
        @{ Name = 'invalid-footer'; Fields = @{ valid = $false; invalidReason = 'startup-failure' } }
    )
    foreach ($variant in $ledgerVariants) {
        $ledgerPath = New-TestPath ('dirty-ledger-' + $variant.Name)
        Write-TestRun -Path $ledgerPath -Events @() -FooterOverrides $variant.Fields
        $ledgerOutput = Invoke-InspectorForTest -Path $ledgerPath
        $expectedReason = 'ledger-not-clean'
        if ($variant.Name -ceq 'invalid-footer') { $expectedReason = 'footer-invalid' }
        Assert-RunInvalidWithoutIntervals -Name ('ledger-' + $variant.Name) -Output $ledgerOutput -Reason $expectedReason
    }

    $emptyRunPath = New-TestPath 'valid-empty-event-run'
    Write-TestRun -Path $emptyRunPath -Events @()
    $emptyRun = Invoke-InspectorForTest -Path $emptyRunPath
    Assert-ContainsText -Text $emptyRun -Expected 'status=valid' -Name 'empty-event-run-can-be-valid'
    Assert-ContainsText -Text $emptyRun -Expected 'C->S n=0 missing=0 ambiguous=0 reversed=0 median_ms=not-computable max_ms=not-computable' -Name 'empty-run-has-no-zero-ms'

    $missingFooterPath = New-TestPath 'missing-footer'
    Write-TestRun -Path $missingFooterPath -Events @((New-TestEvent 'CameraCommitted' 200)) -OmitFooter
    $missingFooter = Invoke-InspectorForTest -Path $missingFooterPath
    Assert-ContainsText -Text $missingFooter -Expected 'status=invalid' -Name 'missing-footer-invalid'
    Assert-NotContainsText -Text $missingFooter -Unexpected 'C->S n=' -Name 'missing-footer-no-metrics'

    $duplicateHeaderPath = New-TestPath 'duplicate-header'
    $duplicateHeader = New-TestHeader
    $emptyFooter = New-TestFooter -SavedEventCount 0
    Write-TestRecords -Path $duplicateHeaderPath -Records @($duplicateHeader, $duplicateHeader, $emptyFooter)
    $duplicateHeaderOutput = Invoke-InspectorForTest -Path $duplicateHeaderPath
    Assert-ContainsText -Text $duplicateHeaderOutput -Expected 'status=invalid' -Name 'duplicate-header-invalid'
    Assert-NotContainsText -Text $duplicateHeaderOutput -Unexpected 'C->S n=' -Name 'duplicate-header-no-metrics'

    $duplicateFooterPath = New-TestPath 'duplicate-footer'
    Write-TestRecords -Path $duplicateFooterPath -Records @($duplicateHeader, $emptyFooter, $emptyFooter)
    $duplicateFooterOutput = Invoke-InspectorForTest -Path $duplicateFooterPath
    Assert-ContainsText -Text $duplicateFooterOutput -Expected 'status=invalid' -Name 'duplicate-footer-invalid'
    Assert-NotContainsText -Text $duplicateFooterOutput -Unexpected 'C->S n=' -Name 'duplicate-footer-no-metrics'

    $tooLargePath = New-TestPath 'too-large'
    $largeStream = [System.IO.File]::Open($tooLargePath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try { $largeStream.SetLength(4202497L) }
    finally { $largeStream.Dispose() }
    $tooLarge = Invoke-InspectorForTest -Path $tooLargePath
    Assert-ContainsText -Text $tooLarge -Expected 'status=invalid reason=file-too-large' -Name 'oversize-rejected-before-parse'
    Assert-NotContainsText -Text $tooLarge -Unexpected $tooLargePath -Name 'oversize-summary-hides-path'

    $cameraConflictPath = New-TestPath 'sequence-camera-conflict'
    $cameraConflictA = New-TestEvent 'CameraCommitted' 200
    $cameraConflictB = New-TestEvent 'SessionSubmitted' 210
    $cameraConflictB['longitude'] = 136.5
    Write-TestRun -Path $cameraConflictPath -Events @($cameraConflictA, $cameraConflictB)
    $cameraConflict = Invoke-InspectorForTest -Path $cameraConflictPath
    Assert-RunInvalidWithoutIntervals -Name 'same-sequence-camera-conflict' -Output $cameraConflict -Reason 'request-identity-conflict'

    $viewportConflictPath = New-TestPath 'sequence-viewport-conflict'
    $viewportConflictA = New-TestEvent 'CameraCommitted' 200
    $viewportConflictB = New-TestEvent 'SessionSubmitted' 210
    $viewportConflictB['viewportWidth'] = 1279
    Write-TestRun -Path $viewportConflictPath -Events @($viewportConflictA, $viewportConflictB)
    $viewportConflict = Invoke-InspectorForTest -Path $viewportConflictPath
    Assert-RunInvalidWithoutIntervals -Name 'same-sequence-viewport-conflict' -Output $viewportConflict -Reason 'request-identity-conflict'

    $signedZeroPath = New-TestPath 'signed-zero-identity'
    $negativeZeroCamera = New-TestEvent 'CameraCommitted' 200
    $positiveZeroSession = New-TestEvent 'SessionSubmitted' 210
    $negativeZeroCamera['longitude'] = -0.0
    $positiveZeroSession['longitude'] = 0.0
    Write-TestRun -Path $signedZeroPath -Events @($negativeZeroCamera, $positiveZeroSession)
    $signedZero = Invoke-InspectorForTest -Path $signedZeroPath
    Assert-ContainsText -Text $signedZero -Expected 'status=valid' -Name 'signed-zero-scalar-equality'
    Assert-ContainsText -Text $signedZero -Expected 'C->S n=1 missing=0 ambiguous=0 reversed=0' -Name 'signed-zero-request-group'

    $multipleSubmissionPath = New-TestPath 'multiple-submission'
    Write-TestRun -Path $multipleSubmissionPath -Events @(
        (New-TestEvent 'CameraCommitted' 200),
        (New-TestEvent 'SessionSubmitted' 210),
        (New-TestEvent 'SessionSubmitted' 215),
        (New-TestEvent 'FrameAcquired' 230)
    )
    $multipleSubmission = Invoke-InspectorForTest -Path $multipleSubmissionPath
    Assert-ContainsText -Text $multipleSubmission -Expected 'C->S n=0 missing=0 ambiguous=1' -Name 'multiple-submission-camera-session-ambiguous'
    Assert-ContainsText -Text $multipleSubmission -Expected 'S->F n=0 missing=0 ambiguous=1' -Name 'multiple-submission-session-frame-ambiguous'
    Assert-ContainsText -Text $multipleSubmission -Expected 'median_ms=not-computable max_ms=not-computable' -Name 'empty-interval-not-zero-ms'

    $missingPairPath = New-TestPath 'missing-pairs'
    $orphanFrame = New-TestEvent 'FrameAcquired' 230
    $orphanFrame['submissionRevision'] = 22
    Write-TestRun -Path $missingPairPath -Events @(
        (New-TestEvent 'SessionSubmitted' 210),
        $orphanFrame
    )
    $missingPair = Invoke-InspectorForTest -Path $missingPairPath
    Assert-ContainsText -Text $missingPair -Expected 'incomplete_submissions=1' -Name 'run-end-incomplete-submission-counted'
    Assert-ContainsText -Text $missingPair -Expected 'S->F n=0 missing=2 ambiguous=0 reversed=0' -Name 'missing-pair-sides-counted'

    $repeatedDrawPath = New-TestPath 'repeated-draw'
    Write-TestRun -Path $repeatedDrawPath -Events @(
        (New-TestEvent 'SkiaDrawStarted' 240),
        (New-TestEvent 'SkiaDrawStarted' 241),
        (New-TestEvent 'SkiaDrawCompleted' 245)
    )
    $repeatedDraw = Invoke-InspectorForTest -Path $repeatedDrawPath
    Assert-ContainsText -Text $repeatedDraw -Expected 'repeated_draw_groups=1' -Name 'repeated-draw-counted-separately'
    Assert-ContainsText -Text $repeatedDraw -Expected 'draw n=0 missing=0 ambiguous=1' -Name 'repeated-draw-excluded'

    $drawFaultPath = New-TestPath 'draw-fault-conflict'
    Write-TestRun -Path $drawFaultPath -Events @(
        (New-TestEvent 'SkiaDrawStarted' 240),
        (New-TestEvent 'SkiaDrawCompleted' 245),
        (New-TestEvent 'DrawFault' 244)
    )
    $drawFault = Invoke-InspectorForTest -Path $drawFaultPath
    Assert-ContainsText -Text $drawFault -Expected 'draw_fault_groups=1' -Name 'draw-fault-group-counted'
    Assert-ContainsText -Text $drawFault -Expected 'draw n=0 missing=0 ambiguous=0 reversed=0' -Name 'draw-fault-excludes-interval'

    $drainPath = New-TestPath 'stop-after-drain-event'
    Write-TestRun -Path $drainPath -Events @(
        (New-TestEvent 'SessionSubmitted' 210),
        (New-TestEvent 'FrameAcquired' 250)
    ) -FooterOverrides @{ stopTick = 220; readerCompletionObservedTick = 300 }
    $drain = Invoke-InspectorForTest -Path $drainPath
    Assert-ContainsText -Text $drain -Expected 'status=valid' -Name 'post-stop-drain-event-valid'
    Assert-ContainsText -Text $drain -Expected 'S->F n=1 missing=0 ambiguous=0 reversed=0 median_ms=40 max_ms=40' -Name 'post-stop-drain-event-is-measured'

    $mixedPath = New-TestPath 'unique-and-ambiguous-groups'
    Write-TestRun -Path $mixedPath -Events @(
        (New-TestEvent 'CameraCommitted' 200 1),
        (New-TestEvent 'SessionSubmitted' 210 1),
        (New-TestEvent 'FrameAcquired' 230 1),
        (New-TestEvent 'CameraCommitted' 202 2),
        (New-TestEvent 'SessionSubmitted' 211 2),
        (New-TestEvent 'SessionSubmitted' 212 2),
        (New-TestEvent 'FrameAcquired' 231 2)
    )
    $mixed = Invoke-InspectorForTest -Path $mixedPath
    Assert-ContainsText -Text $mixed -Expected 'status=valid' -Name 'mixed-group-run-remains-valid'
    Assert-ContainsText -Text $mixed -Expected 'C->S n=1 missing=0 ambiguous=1' -Name 'mixed-group-cs-keeps-unique-pair'
    Assert-ContainsText -Text $mixed -Expected 'S->F n=1 missing=0 ambiguous=1' -Name 'mixed-group-sf-keeps-unique-pair'

    $reversePath = New-TestPath 'reversed-ticks'
    Write-TestRun -Path $reversePath -Events @(
        (New-TestEvent 'CameraCommitted' 210),
        (New-TestEvent 'SessionSubmitted' 200),
        (New-TestEvent 'FrameAcquired' 230)
    )
    $reverse = Invoke-InspectorForTest -Path $reversePath
    Assert-ContainsText -Text $reverse -Expected 'C->S n=0 missing=0 ambiguous=0 reversed=1' -Name 'reversed-pair-excluded'
    Assert-ContainsText -Text $reverse -Expected 'S->F n=1' -Name 'other-interval-survives-reversal'

    $parseErrorPath = New-TestPath 'parse-error-private'
    $privateSentinel = 'private-input-sentinel-93817'
    $malformed = '{"type":"header","private":"' + $privateSentinel + '",}' + "`n" + '{bad-json}' + "`n"
    [System.IO.File]::WriteAllText($parseErrorPath, $malformed, $script:Utf8NoBom)
    $parseError = Invoke-InspectorForTest -Path $parseErrorPath
    Assert-ContainsText -Text $parseError -Expected 'status=invalid reason=malformed-json' -Name 'parse-error-invalid'
    Assert-NotContainsText -Text $parseError -Unexpected $privateSentinel -Name 'parse-error-hides-input-record'
    Assert-NotContainsText -Text $parseError -Unexpected $parseErrorPath -Name 'parse-error-hides-path'

    $incompletePath = Join-Path $script:TempDirectory 'captured.jsonl.run.incomplete'
    Write-TestRun -Path $incompletePath -Events @()
    $incomplete = Invoke-InspectorForTest -Path $incompletePath
    Assert-ContainsText -Text $incomplete -Expected 'status=invalid reason=incomplete-artifact' -Name 'incomplete-artifact-rejected'

    $relativePathOutput = Invoke-InspectorForTest -Path 'relative-input.jsonl'
    Assert-ContainsText -Text $relativePathOutput -Expected 'status=invalid reason=input-path-must-be-absolute' -Name 'relative-input-path-rejected'

    $wrongTypePath = New-TestPath 'array-used-as-string'
    Write-TestRun -Path $wrongTypePath -Events @() -HeaderOverrides @{ runId = @('not-a-scalar') }
    $wrongType = Invoke-InspectorForTest -Path $wrongTypePath
    Assert-RunInvalidWithoutIntervals -Name 'array-field-type-rejected' -Output $wrongType -Reason 'field-type-mismatch'

    $tickWindowPath = New-TestPath 'event-outside-reader-window'
    Write-TestRun -Path $tickWindowPath -Events @((New-TestEvent 'CameraCommitted' 301))
    $tickWindow = Invoke-InspectorForTest -Path $tickWindowPath
    Assert-RunInvalidWithoutIntervals -Name 'event-outside-reader-window' -Output $tickWindow -Reason 'event-outside-run-window'

    $cameraNullShapePath = New-TestPath 'camera-non-null-identifiers'
    $cameraWithGeneration = New-TestEvent 'CameraCommitted' 200
    $cameraWithGeneration['generation'] = 11
    Write-TestRun -Path $cameraNullShapePath -Events @($cameraWithGeneration)
    $cameraNullShape = Invoke-InspectorForTest -Path $cameraNullShapePath
    Assert-RunInvalidWithoutIntervals -Name 'camera-committed-null-shape' -Output $cameraNullShape -Reason 'event-identity-shape-invalid'

    $sessionNullShapePath = New-TestPath 'session-non-null-presentation'
    $sessionWithPresentation = New-TestEvent 'SessionSubmitted' 210
    $sessionWithPresentation['presentationRevision'] = 31
    Write-TestRun -Path $sessionNullShapePath -Events @($sessionWithPresentation)
    $sessionNullShape = Invoke-InspectorForTest -Path $sessionNullShapePath
    Assert-RunInvalidWithoutIntervals -Name 'session-submitted-null-shape' -Output $sessionNullShape -Reason 'event-identity-shape-invalid'

    $frameNullShapePath = New-TestPath 'frame-missing-digest'
    $frameWithoutDigest = New-TestEvent 'FrameAcquired' 230
    $frameWithoutDigest['frameCameraDigest'] = $null
    Write-TestRun -Path $frameNullShapePath -Events @($frameWithoutDigest)
    $frameNullShape = Invoke-InspectorForTest -Path $frameNullShapePath
    Assert-RunInvalidWithoutIntervals -Name 'frame-acquired-required-identity-shape' -Output $frameNullShape -Reason 'event-identity-shape-invalid'

    $unknownKindPath = New-TestPath 'unknown-event-kind'
    Write-TestRun -Path $unknownKindPath -Events @((New-TestEvent 'UnknownKind' 200))
    $unknownKind = Invoke-InspectorForTest -Path $unknownKindPath
    Assert-RunInvalidWithoutIntervals -Name 'unknown-event-kind' -Output $unknownKind -Reason 'event-kind-unsupported'

    $savedCountPath = New-TestPath 'saved-event-count-mismatch'
    Write-TestRun -Path $savedCountPath -Events @() -FooterOverrides @{ savedEventCount = 1 }
    $savedCount = Invoke-InspectorForTest -Path $savedCountPath
    Assert-RunInvalidWithoutIntervals -Name 'saved-event-count-mismatch' -Output $savedCount -Reason 'saved-event-count-mismatch'

    $numericArrayPath = New-TestPath 'array-used-as-number'
    $numericArrayEvent = New-TestEvent 'CameraCommitted' 200
    $numericArrayEvent['viewportWidth'] = @(1280)
    Write-TestRun -Path $numericArrayPath -Events @($numericArrayEvent)
    $numericArray = Invoke-InspectorForTest -Path $numericArrayPath
    Assert-RunInvalidWithoutIntervals -Name 'array-numeric-field-rejected' -Output $numericArray -Reason 'field-type-mismatch'
}
catch {
    $script:FailureCount++
    Write-Output ('FAIL unexpected-test-harness-error-' + $_.Exception.GetType().Name)
}
finally {
    if ([System.IO.Directory]::Exists($script:TempDirectory)) {
        [System.IO.Directory]::Delete($script:TempDirectory, $true)
    }
}

Write-Output ([string]::Format(
    [System.Globalization.CultureInfo]::InvariantCulture,
    'RESULT tests={0} failures={1}',
    $script:TestCount,
    $script:FailureCount))
if ($script:FailureCount -gt 0) { exit 1 }
exit 0
