param(
    [string]$DotNet = "dotnet",
    [string]$DecisionFixturePath,
    [string]$PreflightFixturePath,
    [string]$WarningCaptureFixturePath,
    [string]$WorkloadInventoryFixturePath,
    [string]$PublishPhaseFixturePath,
    [switch]$ResolveDotNetOnly
)

$ErrorActionPreference = "Stop"
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:NUGET_XMLDOC_MODE = "skip"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Set-Location $root
$baseline = "33b19e415a1070a489b4daa7e42d7bc5d1d736b7"
$offline = "tests/PlatformProbes/NuGet.offline.config"
$publicProject = "tests/PlatformProbes/Mosaica.Control.PublicProbe/Mosaica.Control.PublicProbe.csproj"
$wpfProject = "tests/PlatformProbes/Mosaica.Control.WpfProbe/Mosaica.Control.WpfProbe.csproj"
$browserProject = "tests/PlatformProbes/Mosaica.Control.BrowserProbe/Mosaica.Control.BrowserProbe.csproj"
$emptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"

function Get-Digest([byte[]]$bytes) {
    $hash = [Security.Cryptography.SHA256]::HashData($bytes)
    return [Convert]::ToHexString($hash).ToLowerInvariant()
}

function Convert-StrictUtf8([byte[]]$bytes) {
    return [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
}

function Get-LinkerWarnings([string]$stdout, [string]$stderr) {
    $warnings = @()
    foreach ($line in (($stdout + $stderr) -split "`r?`n")) {
        if ($line -match '(?i)\bwarning\s+(IL\d{4}|trim\w*|AOT\w*)\b') { $warnings += $line }
        elseif ($line -match '(?i)\bwarning\s+(IL|trim|AOT)\S*') { throw "linker-warning-parse-failed" }
    }
    return $warnings
}

function New-DotNetPhaseRecord([string]$id, [string]$planned, [int]$processExitCode,
    [byte[]]$stdoutBytes, [byte[]]$stderrBytes, [bool]$captureSucceeded,
    [string]$captureFailure, [scriptblock]$gate = $null, [switch]$CaptureLinkerWarnings) {
    $gateCode = 0
    $reason = if ($processExitCode -eq 0) { "passed" } else { "process-failed" }
    $warnings = @()
    $stdout = $null
    $stderr = $null
    if (-not $captureSucceeded) {
        $gateCode = 86
        $reason = "post-process-gate-failed"
    } else {
        try {
            $stdout = Convert-StrictUtf8 $stdoutBytes
            $stderr = Convert-StrictUtf8 $stderrBytes
            if ($processExitCode -eq 0 -and $gate) {
                $gateCode = & $gate $stdout $stderr
                if ($gateCode -ne 0) { $reason = "post-process-gate-failed" }
            }
            if ($CaptureLinkerWarnings) { $warnings = @(Get-LinkerWarnings $stdout $stderr) }
        } catch {
            $gateCode = 86
            $warnings = @()
            $reason = "post-process-gate-failed"
        }
    }
    [ordered]@{
        id=$id; plannedCommand=$planned; command=$planned
        status=if ($processExitCode -eq 0 -and $gateCode -eq 0) { "passed" } else { "failed" }
        processExitCode=$processExitCode; gateCode=$gateCode
        stdoutSha256=Get-Digest $stdoutBytes; stderrSha256=Get-Digest $stderrBytes
        warnings=$warnings; reason=$reason
    }
}

function Invoke-DotNetPhase([string]$id, [string]$planned, [string[]]$arguments,
    [scriptblock]$gate = $null, [switch]$CaptureLinkerWarnings) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $script:DotNetExecutable
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $arguments) { [void]$info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    $stdoutBuffer = [IO.MemoryStream]::new()
    $stderrBuffer = [IO.MemoryStream]::new()
    $captureSucceeded = $true
    $captureFailure = ""
    try {
        $stdoutCopy = $process.StandardOutput.BaseStream.CopyToAsync($stdoutBuffer)
        $stderrCopy = $process.StandardError.BaseStream.CopyToAsync($stderrBuffer)
        $process.WaitForExit()
        [void]$stdoutCopy.GetAwaiter().GetResult()
        [void]$stderrCopy.GetAwaiter().GetResult()
    } catch {
        $captureSucceeded = $false
        $captureFailure = $_.Exception.GetType().FullName
        if (-not $process.HasExited) { $process.WaitForExit() }
    } finally {
        $stdoutBytes = $stdoutBuffer.ToArray()
        $stderrBytes = $stderrBuffer.ToArray()
        $stdoutBuffer.Dispose()
        $stderrBuffer.Dispose()
    }
    New-DotNetPhaseRecord $id $planned $process.ExitCode $stdoutBytes $stderrBytes `
        $captureSucceeded $captureFailure $gate -CaptureLinkerWarnings:$CaptureLinkerWarnings
}

function Convert-WorkloadInventory([int]$processExitCode, [string]$stdout, [string]$stderr) {
    if ($processExitCode -ne 0) {
        return [ordered]@{ valid=$false; processExitCode=$processExitCode; installed=@(); reason="workload-inventory-process-failed:$processExitCode" }
    }
    try {
        if ([string]::IsNullOrWhiteSpace($stdout)) { throw "empty" }
        $document = [Text.Json.JsonDocument]::Parse($stdout)
        $rootElement = $document.RootElement
        if ($rootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw "root-kind" }
        $installedElement = $rootElement.GetProperty("installed")
        $updateElement = $rootElement.GetProperty("updateAvailable")
        if ($installedElement.ValueKind -ne [Text.Json.JsonValueKind]::Array) { throw "installed-kind" }
        if ($updateElement.ValueKind -ne [Text.Json.JsonValueKind]::Array) { throw "update-kind" }
        $installed = @()
        foreach ($item in $installedElement.EnumerateArray()) {
            if ($item.ValueKind -ne [Text.Json.JsonValueKind]::String -or
                [string]::IsNullOrWhiteSpace($item.GetString())) { throw "installed-item" }
            $installed += $item.GetString()
        }
        foreach ($item in $updateElement.EnumerateArray()) {
            if ($item.ValueKind -ne [Text.Json.JsonValueKind]::String -or
                [string]::IsNullOrWhiteSpace($item.GetString())) { throw "update-item" }
        }
        return [ordered]@{ valid=$true; processExitCode=0; installed=$installed; reason="parsed" }
    } catch {
        return [ordered]@{ valid=$false; processExitCode=0; installed=@(); reason="workload-inventory-unparseable" }
    }
}

function Invoke-WorkloadInventory {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $script:DotNetExecutable
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    [void]$info.ArgumentList.Add("workload")
    [void]$info.ArgumentList.Add("list")
    [void]$info.ArgumentList.Add("--machine-readable")
    $process = [Diagnostics.Process]::Start($info)
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    Convert-WorkloadInventory $process.ExitCode $stdoutTask.GetAwaiter().GetResult() $stderrTask.GetAwaiter().GetResult()
}

function Test-LocalProjectGraph {
    try {
        [xml]$control = Get-Content -Raw (Join-Path $root "src/Mosaica.Control/Mosaica.Control.csproj")
        [xml]$core = Get-Content -Raw (Join-Path $root "src/Mosaica.Core/Mosaica.Core.csproj")
        [xml]$style = Get-Content -Raw (Join-Path $root "src/Mosaica.Style/Mosaica.Style.csproj")
        [xml]$rendering = Get-Content -Raw (Join-Path $root "src/Mosaica.Rendering/Mosaica.Rendering.csproj")
        $controlRefs = @($control.Project.ItemGroup.ProjectReference | Where-Object Include | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Include) } | Sort-Object)
        $styleRefs = @($style.Project.ItemGroup.ProjectReference | Where-Object Include | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Include) })
        $renderingRefs = @($rendering.Project.ItemGroup.ProjectReference | Where-Object Include | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Include) } | Sort-Object)
        $packages = @($core.Project.ItemGroup.PackageReference | Where-Object Include | ForEach-Object { "$($_.Include)=$($_.Version)" } | Sort-Object)
        return -not (Compare-Object $controlRefs @("Mosaica.Core","Mosaica.Rendering","Mosaica.Style") -SyncWindow 0) -and
            -not (Compare-Object $styleRefs @("Mosaica.Core") -SyncWindow 0) -and
            -not (Compare-Object $renderingRefs @("Mosaica.Core","Mosaica.Style") -SyncWindow 0) -and
            -not (Compare-Object $packages @("Google.Protobuf=3.35.1","Grpc.Tools=2.83.0") -SyncWindow 0)
    } catch { return $false }
}

function Get-PreflightSnapshot([string[]]$required, $inventory) {
    $present = @()
    $missing = @()
    foreach ($id in $required) {
        $property = $inventory.PSObject.Properties[$id]
        if ($null -ne $property -and $property.Value -eq $true) { $present += $id } else { $missing += $id }
    }
    [ordered]@{
        required=$required; present=$present; missing=$missing
        summary=if($missing.Count -eq 0){"All exact prerequisites are present."}else{"Missing exact prerequisites: $($missing -join ', ')."}
    }
}

function New-NotStarted([string]$id, [string]$planned, [string]$reason) {
    [ordered]@{ id=$id; plannedCommand=$planned; command=$null; status="not-started"
        processExitCode=$null; gateCode=$null; stdoutSha256=$null; stderrSha256=$null
        warnings=@(); reason=$reason }
}

function Invoke-CleanupPhase([string]$planned, [string]$path) {
    $gateCode = 0
    $reason = "passed"
    try { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { }
    catch { $gateCode = 86; $reason = "post-process-gate-failed" }
    [ordered]@{ id="cleanup"; plannedCommand=$planned; command=$planned
        status=if($gateCode -eq 0){"passed"}else{"failed"}; processExitCode=0; gateCode=$gateCode
        stdoutSha256=$emptyHash; stderrSha256=$emptyHash; warnings=@(); reason=$reason }
}

function Test-Prerequisite($probe) {
    $required = @($probe.prerequisite.required)
    $present = @($probe.prerequisite.present)
    $missing = @($probe.prerequisite.missing)
    if ($required.Count -eq 0 -or [string]::IsNullOrWhiteSpace($probe.prerequisite.summary)) { return $false }
    $expectedPresent = @($required | Where-Object { $present -ccontains $_ })
    $expectedMissing = @($required | Where-Object { $missing -ccontains $_ })
    if ((Compare-Object $present $expectedPresent -SyncWindow 0) -or
        (Compare-Object $missing $expectedMissing -SyncWindow 0) -or
        ($present.Count + $missing.Count -ne $required.Count)) { return $false }
    if ($probe.availability -ceq "available") { return $missing.Count -eq 0 }
    if ($probe.availability -ceq "unavailable") { return $missing.Count -gt 0 }
    return $false
}

function Test-StartedPhase($phase) {
    if ($null -eq $phase.command -or $phase.command -cne $phase.plannedCommand -or
        $null -eq $phase.processExitCode -or $null -eq $phase.gateCode -or
        $phase.stdoutSha256 -notmatch '^[0-9a-f]{64}$' -or $phase.stderrSha256 -notmatch '^[0-9a-f]{64}$' -or
        $null -eq $phase.warnings -or [string]::IsNullOrWhiteSpace($phase.reason)) { return $false }
    if ($phase.status -ceq "passed") { return $phase.processExitCode -eq 0 -and $phase.gateCode -eq 0 }
    if ($phase.status -ceq "failed") { return $phase.processExitCode -ne 0 -or $phase.gateCode -ne 0 }
    return $false
}

function Test-PassedPhases($probe, [string[]]$ids) {
    $phases = @($probe.phases)
    if ($phases.Count -ne $ids.Count) { return $false }
    for ($index = 0; $index -lt $ids.Count; $index++) {
        $phase = $phases[$index]
        if ($phase.id -cne $ids[$index] -or $phase.status -cne "passed" -or -not (Test-StartedPhase $phase)) { return $false }
    }
    return $true
}

function Test-NotStartedPhases($probe, [string[]]$ids, [string]$reason) {
    $phases = @($probe.phases)
    if ($phases.Count -ne $ids.Count) { return $false }
    for ($index = 0; $index -lt $ids.Count; $index++) {
        $phase = $phases[$index]
        if ($phase.id -cne $ids[$index] -or $phase.status -cne "not-started" -or
            $null -ne $phase.command -or $null -ne $phase.processExitCode -or $null -ne $phase.gateCode -or
            $null -ne $phase.stdoutSha256 -or $null -ne $phase.stderrSha256 -or
            @($phase.warnings).Count -ne 0 -or $phase.reason -cne $reason) { return $false }
    }
    return $true
}

function Test-FailedChain($probe, [string[]]$ids) {
    $phases = @($probe.phases)
    if ($phases.Count -ne $ids.Count) { return $false }
    $failed = -1
    for ($index = 0; $index -lt $ids.Count; $index++) {
        if ($phases[$index].id -cne $ids[$index]) { return $false }
        if ($phases[$index].status -ceq "failed") {
            if ($failed -ge 0 -or -not (Test-StartedPhase $phases[$index])) { return $false }
            $failed = $index
        } elseif ($failed -ge 0) {
            if ($phases[$index].status -cne "not-started" -or
                $phases[$index].reason -cne "blocked-by:$($probe.id)/$($phases[$failed].id)") { return $false }
        } elseif ($phases[$index].status -cne "passed" -or -not (Test-StartedPhase $phases[$index])) { return $false }
    }
    return $failed -ge 0
}

function Get-Decision($probeArray) {
    $probes = @($probeArray)
    $expectedIds = @("public-control-runtime","wpf-control-build","browser-control-compile","browser-control-trimmed-publish")
    if ($probes.Count -ne 4) { throw "invalid-probe-count" }
    for ($index=0; $index -lt 4; $index++) { if ($probes[$index].id -cne $expectedIds[$index]) { throw "invalid-probe-order" } }
    foreach ($probe in $probes) { if (-not (Test-Prerequisite $probe)) { throw "invalid-prerequisite:$($probe.id)" } }
    if ($probes[0].availability -cne "available" -or $probes[0].status -cne "passed" -or
        -not (Test-PassedPhases $probes[0] @("restore","build","run"))) {
        throw "invalid-public-probe: $($probes[0] | ConvertTo-Json -Depth 8 -Compress)"
    }

    $wpfStatus = $null
    $wpfComplete = $false
    if ($probes[1].availability -ceq "available" -and $probes[1].status -ceq "passed" -and
        (Test-PassedPhases $probes[1] @("restore","build"))) { $wpfStatus="compile-only"; $wpfComplete=$true }
    elseif ($probes[1].availability -ceq "unavailable" -and $probes[1].status -ceq "unavailable" -and
        (Test-NotStartedPhases $probes[1] @("restore","build") $probes[1].phases[0].reason) -and
        $probes[1].phases[0].reason.StartsWith("prerequisite-unavailable:",[StringComparison]::Ordinal)) { $wpfStatus="not-tested"; $wpfComplete=$true }
    elseif ($probes[1].availability -ceq "available" -and $probes[1].status -ceq "failed" -and
        (Test-FailedChain $probes[1] @("restore","build"))) { $wpfStatus="not-tested" }
    else { throw "invalid-wpf-combination" }

    $browserStatus = $null
    $browserComplete = $false
    $compile = $probes[2]
    $publish = $probes[3]
    if ($compile.availability -ceq "unavailable" -and $compile.status -ceq "unavailable" -and
        $publish.availability -ceq "unavailable" -and $publish.status -ceq "unavailable" -and
        $compile.phases[0].reason -ceq $publish.phases[0].reason -and
        (Test-NotStartedPhases $compile @("restore","build") $compile.phases[0].reason) -and
        (Test-NotStartedPhases $publish @("publish","cleanup") $compile.phases[0].reason) -and
        $compile.phases[0].reason.StartsWith("prerequisite-unavailable:",[StringComparison]::Ordinal)) {
        $browserStatus="not-tested"; $browserComplete=$true
    } elseif ($compile.availability -ceq "available" -and $compile.status -ceq "passed" -and
        $publish.availability -ceq "available" -and $publish.status -ceq "passed" -and
        (Test-PassedPhases $compile @("restore","build")) -and (Test-PassedPhases $publish @("publish","cleanup"))) {
        $browserStatus="compile-only"; $browserComplete=$true
    } elseif ($compile.availability -ceq "available" -and $compile.status -ceq "failed" -and
        $publish.availability -ceq "available" -and $publish.status -ceq "blocked" -and
        (Test-FailedChain $compile @("restore","build")) -and
        (Test-NotStartedPhases $publish @("publish","cleanup") "blocked-by:browser-control-compile")) {
        $browserStatus="not-tested"
    } elseif ($compile.availability -ceq "available" -and $compile.status -ceq "passed" -and
        $publish.availability -ceq "available" -and $publish.status -ceq "failed" -and
        (Test-PassedPhases $compile @("restore","build")) -and @($publish.phases).Count -eq 2 -and
        $publish.phases[0].id -ceq "publish" -and $publish.phases[0].status -in @("passed","failed") -and
        $publish.phases[1].id -ceq "cleanup" -and $publish.phases[1].status -in @("passed","failed") -and
        (Test-StartedPhase $publish.phases[0]) -and (Test-StartedPhase $publish.phases[1]) -and
        ($publish.phases[0].status -ceq "failed" -or $publish.phases[1].status -ceq "failed")) {
        $browserStatus="not-tested"
    } else { throw "invalid-browser-combination" }
    [ordered]@{ wpfStatus=$wpfStatus; browserStatus=$browserStatus; unitComplete=($wpfComplete -and $browserComplete) }
}

if ($DecisionFixturePath) {
    $fixture = Get-Content -Raw $DecisionFixturePath | ConvertFrom-Json
    Get-Decision $fixture.probes | ConvertTo-Json -Compress
    exit 0
}

if ($PreflightFixturePath) {
    $fixture = Get-Content -Raw $PreflightFixturePath | ConvertFrom-Json
    Get-PreflightSnapshot @($fixture.required) $fixture.inventory | ConvertTo-Json -Compress
    exit 0
}

if ($WarningCaptureFixturePath) {
    $fixture = Get-Content -Raw $WarningCaptureFixturePath | ConvertFrom-Json
    try {
        if (-not $fixture.captureAvailable) { throw "linker-warning-capture-unavailable" }
        $warnings = @(Get-LinkerWarnings $fixture.stdout $fixture.stderr)
        [ordered]@{gateCode=0;warnings=$warnings;reason="passed"} | ConvertTo-Json -Compress
    } catch {
        [ordered]@{gateCode=86;warnings=@();reason="post-process-gate-failed"} | ConvertTo-Json -Compress
    }
    exit 0
}

if ($WorkloadInventoryFixturePath) {
    $fixture = Get-Content -Raw $WorkloadInventoryFixturePath | ConvertFrom-Json
    Convert-WorkloadInventory $fixture.processExitCode $fixture.stdout $fixture.stderr | ConvertTo-Json -Compress
    exit 0
}

if ($PublishPhaseFixturePath) {
    $fixture = Get-Content -Raw $PublishPhaseFixturePath | ConvertFrom-Json
    $stdoutBytes = [Convert]::FromBase64String($fixture.stdoutBase64)
    $stderrBytes = [Convert]::FromBase64String($fixture.stderrBase64)
    New-DotNetPhaseRecord "publish" "fixture-publish" $fixture.processExitCode $stdoutBytes $stderrBytes `
        $fixture.captureSucceeded "fixture-capture-failure" $null -CaptureLinkerWarnings | ConvertTo-Json -Compress
    exit 0
}

if ($ResolveDotNetOnly) {
    (Get-Command -Name $DotNet -CommandType Application -ErrorAction Stop).Source
    exit 0
}

$restoreFlags = @("--configfile", $offline, "-p:NuGetAudit=false", "-p:RestoreIgnoreFailedSources=false", "--nologo")
$publicRestore = "dotnet restore $publicProject --configfile $offline -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=false --nologo"
$publicBuild = "dotnet build $publicProject --no-restore --nologo"
$publicRun = "dotnet run --project $publicProject --no-build --no-restore"
$wpfRestore = "dotnet restore $wpfProject --configfile $offline -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=false --nologo"
$wpfBuild = "dotnet build $wpfProject --no-restore --nologo"
$browserRestore = "dotnet restore $browserProject --configfile $offline -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=false --nologo"
$browserBuild = "dotnet build $browserProject --no-restore --nologo -c Release"
$browserPublish = "dotnet publish $browserProject --no-restore --nologo -c Release -o artifacts/unit-f/browser-publish"
$browserCleanup = "Remove-Item -LiteralPath artifacts/unit-f/browser-publish -Recurse -Force -ErrorAction SilentlyContinue"

$dotnetCommand = Get-Command -Name $DotNet -CommandType Application -ErrorAction Stop
$script:DotNetExecutable = $dotnetCommand.Source
$sdkOutput = & $script:DotNetExecutable --version
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace(($sdkOutput | Out-String))) {
    throw "The selected dotnet executable does not provide the repository SDK: $script:DotNetExecutable"
}
$sdk = (($sdkOutput | Out-String).Trim())
$dotnetRoot = Split-Path -Parent $script:DotNetExecutable
$workloadInventory = Invoke-WorkloadInventory
if (-not $workloadInventory.valid) {
    [Console]::Error.WriteLine(($workloadInventory | ConvertTo-Json -Compress))
    exit 86
}
$nugetPackages = if ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
    Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)) ".nuget/packages"
} else { $env:NUGET_PACKAGES }
$sdkFeatureBand = "10.0.100"
$runtimeVersion = "10.0.10"
$manifestVersion = "10.0.110"
$publicRequired = @(
    "dotnet-sdk-10.0.302", "microsoft.netcore.app.ref-10.0.10",
    "google.protobuf-3.35.1", "grpc.tools-2.83.0", "local-project-graph")
$wpfRequired = $publicRequired + @("microsoft.windowsdesktop.app.ref-10.0.10")
$browserRequired = $publicRequired + @(
    "workload-install-record-wasm-tools",
    "workload-manifest-mono-toolchain-10.0.110",
    "workload-manifest-emscripten-10.0.110",
    "microsoft.net.runtime.webassembly.sdk.net10-10.0.10",
    "microsoft.net.sdk.webassembly.pack.net10-10.0.10",
    "microsoft.netcore.app.runtime.mono.net10.browser-wasm-10.0.10",
    "microsoft.netcore.app.runtime.aot.cross.net10.browser-wasm-10.0.10",
    "microsoft.net.runtime.emscripten.node.net10-10.0.10",
    "microsoft.net.runtime.emscripten.python.net10-10.0.10",
    "microsoft.net.runtime.emscripten.cache.net10-10.0.10",
    "microsoft.net.runtime.emscripten.sdk.net10-10.0.10")
$inventory = [pscustomobject][ordered]@{
    "dotnet-sdk-10.0.302" = ($sdk -ceq "10.0.302")
    "microsoft.netcore.app.ref-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NETCore.App.Ref/$runtimeVersion")
    "google.protobuf-3.35.1" = Test-Path (Join-Path $nugetPackages "google.protobuf/3.35.1")
    "grpc.tools-2.83.0" = Test-Path (Join-Path $nugetPackages "grpc.tools/2.83.0")
    "local-project-graph" = Test-LocalProjectGraph
    "microsoft.windowsdesktop.app.ref-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.WindowsDesktop.App.Ref/$runtimeVersion")
    "workload-install-record-wasm-tools" = (@($workloadInventory.installed) -ccontains "wasm-tools")
    "workload-manifest-mono-toolchain-10.0.110" = Test-Path (Join-Path $dotnetRoot "sdk-manifests/$sdkFeatureBand/microsoft.net.workload.mono.toolchain.current/$manifestVersion/WorkloadManifest.json")
    "workload-manifest-emscripten-10.0.110" = Test-Path (Join-Path $dotnetRoot "sdk-manifests/$sdkFeatureBand/microsoft.net.workload.emscripten.current/$manifestVersion/WorkloadManifest.json")
    "microsoft.net.runtime.webassembly.sdk.net10-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NET.Runtime.WebAssembly.Sdk.net10/$runtimeVersion")
    "microsoft.net.sdk.webassembly.pack.net10-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NET.Sdk.WebAssembly.Pack.net10/$runtimeVersion")
    "microsoft.netcore.app.runtime.mono.net10.browser-wasm-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NETCore.App.Runtime.Mono.net10.browser-wasm/$runtimeVersion")
    "microsoft.netcore.app.runtime.aot.cross.net10.browser-wasm-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NETCore.App.Runtime.AOT.Cross.net10.browser-wasm/$runtimeVersion")
    "microsoft.net.runtime.emscripten.node.net10-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NET.Runtime.Emscripten.Node.net10/$runtimeVersion")
    "microsoft.net.runtime.emscripten.python.net10-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NET.Runtime.Emscripten.Python.net10/$runtimeVersion")
    "microsoft.net.runtime.emscripten.cache.net10-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NET.Runtime.Emscripten.Cache.net10/$runtimeVersion")
    "microsoft.net.runtime.emscripten.sdk.net10-10.0.10" = Test-Path (Join-Path $dotnetRoot "packs/Microsoft.NET.Runtime.Emscripten.Sdk.net10/$runtimeVersion")
}
$publicSnapshot = Get-PreflightSnapshot $publicRequired $inventory
$wpfSnapshot = Get-PreflightSnapshot $wpfRequired $inventory
$browserSnapshot = Get-PreflightSnapshot $browserRequired $inventory
$publicAvailable = @($publicSnapshot.missing).Count -eq 0
$wpfAvailable = @($wpfSnapshot.missing).Count -eq 0
$browserAvailable = @($browserSnapshot.missing).Count -eq 0

$publicPhases = @()
if ($publicAvailable) {
    $publicPhases += Invoke-DotNetPhase "restore" $publicRestore (@("restore",$publicProject)+$restoreFlags)
    if ($publicPhases[-1].status -eq "passed") { $publicPhases += Invoke-DotNetPhase "build" $publicBuild @("build",$publicProject,"--no-restore","--nologo") }
    else { $publicPhases += New-NotStarted "build" $publicBuild "blocked-by:public-control-runtime/restore" }
    if ($publicPhases[-1].status -eq "passed") {
        $publicPhases += Invoke-DotNetPhase "run" $publicRun @("run","--project",$publicProject,"--no-build","--no-restore") {
            param($stdout,$stderr)
            if ($stdout -ceq "PUBLIC_CONTROL_PROBE_OK schema=1`n" -and $stderr.Length -eq 0) { 0 } else { 86 }
        }
    } else { $publicPhases += New-NotStarted "run" $publicRun "blocked-by:public-control-runtime/build" }
} else {
    $publicReason = "prerequisite-unavailable:$($publicSnapshot.missing -join '+')"
    $publicPhases = @(
        (New-NotStarted "restore" $publicRestore $publicReason),
        (New-NotStarted "build" $publicBuild $publicReason),
        (New-NotStarted "run" $publicRun $publicReason))
}
$publicPassed = $publicAvailable -and @($publicPhases | Where-Object status -ne "passed").Count -eq 0

$wpfPhases = @()
if ($wpfAvailable) {
    $wpfPhases += Invoke-DotNetPhase "restore" $wpfRestore (@("restore",$wpfProject)+$restoreFlags)
    if ($wpfPhases[-1].status -eq "passed") { $wpfPhases += Invoke-DotNetPhase "build" $wpfBuild @("build",$wpfProject,"--no-restore","--nologo") }
    else { $wpfPhases += New-NotStarted "build" $wpfBuild "blocked-by:wpf-control-build/restore" }
} else {
    $wpfReason = "prerequisite-unavailable:$($wpfSnapshot.missing -join '+')"
    $wpfPhases += New-NotStarted "restore" $wpfRestore $wpfReason
    $wpfPhases += New-NotStarted "build" $wpfBuild $wpfReason
}
$wpfPassed = $wpfAvailable -and @($wpfPhases | Where-Object status -ne "passed").Count -eq 0

$browserReason = "prerequisite-unavailable:$($browserSnapshot.missing -join '+')"
$browserCompilePhases = @()
$browserPublishPhases = @()
if (-not $browserAvailable) {
    $browserCompilePhases = @(
        (New-NotStarted "restore" $browserRestore $browserReason),
        (New-NotStarted "build" $browserBuild $browserReason))
    $browserPublishPhases = @(
        (New-NotStarted "publish" $browserPublish $browserReason),
        (New-NotStarted "cleanup" $browserCleanup $browserReason))
} else {
    $browserCompilePhases += Invoke-DotNetPhase "restore" $browserRestore (@("restore",$browserProject)+$restoreFlags)
    if ($browserCompilePhases[-1].status -eq "passed") {
        $browserCompilePhases += Invoke-DotNetPhase "build" $browserBuild @("build",$browserProject,"--no-restore","--nologo","-c","Release")
    } else {
        $browserCompilePhases += New-NotStarted "build" $browserBuild "blocked-by:browser-control-compile/restore"
    }
    $browserCompilePassed = @($browserCompilePhases | Where-Object status -ne "passed").Count -eq 0
    if ($browserCompilePassed) {
        $publishStarted = $false
        try {
            $publishStarted = $true
            $browserPublishPhases += Invoke-DotNetPhase "publish" $browserPublish @("publish",$browserProject,"--no-restore","--nologo","-c","Release","-o","artifacts/unit-f/browser-publish") -CaptureLinkerWarnings
        } finally {
            if ($publishStarted) { $browserPublishPhases += Invoke-CleanupPhase $browserCleanup (Join-Path $root "artifacts/unit-f/browser-publish") }
        }
    } else {
        $browserPublishPhases = @(
            (New-NotStarted "publish" $browserPublish "blocked-by:browser-control-compile"),
            (New-NotStarted "cleanup" $browserCleanup "blocked-by:browser-control-compile"))
    }
}
$browserCompilePassed = $browserAvailable -and @($browserCompilePhases | Where-Object status -ne "passed").Count -eq 0
$browserPublishPassed = $browserCompilePassed -and @($browserPublishPhases | Where-Object status -ne "passed").Count -eq 0

$probes = @(
    [ordered]@{ id="public-control-runtime"; kind="runtime"; availability=if($publicAvailable){"available"}else{"unavailable"}; status=if($publicPassed){"passed"}elseif($publicAvailable){"failed"}else{"unavailable"}; prerequisite=$publicSnapshot; phases=$publicPhases },
    [ordered]@{ id="wpf-control-build"; kind="compile"; availability=if($wpfAvailable){"available"}else{"unavailable"}; status=if($wpfPassed){"passed"}elseif($wpfAvailable){"failed"}else{"unavailable"}; prerequisite=$wpfSnapshot; phases=$wpfPhases },
    [ordered]@{ id="browser-control-compile"; kind="compile"; availability=if($browserAvailable){"available"}else{"unavailable"}; status=if($browserCompilePassed){"passed"}elseif($browserAvailable){"failed"}else{"unavailable"}; prerequisite=$browserSnapshot; phases=$browserCompilePhases },
    [ordered]@{ id="browser-control-trimmed-publish"; kind="publish"; availability=if($browserAvailable){"available"}else{"unavailable"}; status=if($browserPublishPassed){"passed"}elseif(-not $browserAvailable){"unavailable"}elseif(-not $browserCompilePassed){"blocked"}else{"failed"}; prerequisite=$browserSnapshot; phases=$browserPublishPhases })

$results = [ordered]@{ schemaVersion=1; baselineCommit=$baseline; hostOs=[Environment]::OSVersion.VersionString; dotnetSdk=$sdk; probes=$probes }
$resultsText = ($results | ConvertTo-Json -Depth 12) -replace "`r`n", "`n"
[IO.File]::WriteAllText((Join-Path $root "tests/PlatformProbes/probe-results.json"), $resultsText + "`n", [Text.UTF8Encoding]::new($false))

$decision = Get-Decision $probes
if (-not $decision.unitComplete) { throw "An available probe failed." }

$generated = [DateTime]::UtcNow.ToString("O")
$capabilities = @(
    @("control-dotnet10-windows","Windows .NET 10","Mosaica.Control model/lifecycle","preview",@("tests/Mosaica.Control.Tests","public-control-runtime"),@("not packable","release pending P8-2..P8-5")),
    @("avalonia-windows","Windows desktop","interactive Avalonia adapter","preview",@("tests/Mosaica.UI.Avalonia.Tests"),@("only Windows runtime verified","current sample non-canonical")),
    @("headless-windows","Windows desktop/server process","in-process Skia PNG result","preview",@("tests/Mosaica.Hosting.Skia.Tests"),@("no CLI/server/Kitty transport")),
    @("wpf-windows","Windows net10.0-windows","public Control consumption",$decision.wpfStatus,@("wpf-control-build"),@("no WPF adapter/render/input runtime")),
    @("avalonia-macos","macOS","interactive adapter","not-tested",@("tests/PlatformProbes/probe-results.json"),@("no macOS execution evidence","next owner P10")),
    @("avalonia-linux","Linux","interactive adapter","not-tested",@("tests/PlatformProbes/probe-results.json"),@("no Linux execution evidence","next owner P10")),
    @("avalonia-ios","iOS","interactive adapter","not-tested",@("platform-support.json#risks"),@("Desktop adapter/package is not a mobile proof","next owner P10")),
    @("avalonia-android","Android","interactive adapter","not-tested",@("platform-support.json#risks"),@("Desktop adapter/package is not a mobile proof","next owner P10")),
    @("blazor-wasm-control","browser WebAssembly","public Control only",$decision.browserStatus,@("browser-control-compile","browser-control-trimmed-publish"),@("does not include Skia rendering or DOM/canvas adapter",$(if($browserAvailable){"browser compile/publish evidence only; next owner P10"}else{"wasm prerequisites unavailable; next owner P10"}))),
    @("unity-managed","Unity desktop/mobile","public Control graph","not-tested",@("platform-support.json#risks"),@("current net10.0 assembly is not claimed consumable by Unity/IL2CPP","next owner P10")),
    @("kitty-terminal","Kitty-capable terminal","headless image transport","not-tested",@("src/Mosaica.Hosting.Skia/Headless"),@("protocol transport, placement/update and throughput unimplemented","later Kitty plan")),
    @("cli-static-image","command line","file-producing map image command","not-tested",@("src/Mosaica.Hosting.Skia/Headless"),@("executable/options/path/exit-code contract unimplemented","later CLI plan"))) | ForEach-Object {
        [ordered]@{id=$_[0];platform=$_[1];surface=$_[2];status=$_[3];evidence=$_[4];limitations=$_[5]}
    }
$risks = @(
    @("R-thread-worker","Control","Control uses Task.Run and a channel-backed worker; browser scheduling needs runtime proof","P10 Blazor/platform adapter"),
    @("R-thread-static","Control","Control uses ThreadStatic plus AsyncLocal; IL2CPP/browser behavior is not inferred","P10 Unity/Blazor probe"),
    @("R-transitive-rendering","Control graph","Rendering must remain Skia/Avalonia-free but is larger than DTO-only state","P8-4 and P10 facade decision"),
    @("R-net10-unity","Unity","net10.0 is not declared Unity/IL2CPP-compatible","P10 Unity facade/source-package decision"),
    @("R-avalonia-desktop","Avalonia","Desktop/Skia adapter has only Windows runtime evidence","P10 Avalonia macOS/Linux/mobile"),
    @("R-native-skia","Rendering","headless and UI rendering depend on Skia native assets outside Control","P10 per-runtime packaging"),
    @("R-trimming-aot","Linker/AOT","reflection/dynamic/public graph scan alone does not prove linker/AOT behavior","browser probe when available, then P10"),
    @("R-no-cli-kitty","Transport","reusable image API exists but process/terminal transports do not","later CLI/P10 Kitty plan")) | ForEach-Object {
        [ordered]@{id=$_[0];scope=$_[1];fact=$_[2];handoff=$_[3]}
    }
$manifest = [ordered]@{schemaVersion=1;baselineCommit=$baseline;generatedAtUtc=$generated;statuses=[ordered]@{
    preview="runtime evidence exists on the named host; public release gates remain"
    "compile-only"="compile/link/publish evidence exists; runtime/rendering support is not claimed"
    "not-tested"="no compatibility claim; the named runtime/toolchain was not executed"
};capabilities=$capabilities;risks=$risks}
$manifestText = ($manifest | ConvertTo-Json -Depth 10) -replace "`r`n", "`n"
[IO.File]::WriteAllText((Join-Path $root "platform-support.json"), $manifestText + "`n", [Text.UTF8Encoding]::new($false))

$lines = [Collections.Generic.List[string]]::new()
$lines.Add("# Platform support (pre-release)")
$lines.Add("")
$lines.Add("> **Pre-release evidence only. No NuGet/package/general sample release is approved.**")
$lines.Add("")
$lines.Add("Baseline: ``$baseline``")
$lines.Add("Last verified UTC: ``$generated``")
$lines.Add("")
foreach ($status in $manifest.statuses.GetEnumerator()) { $lines.Add("- ``$($status.Key)``: $($status.Value).") }
$lines.Add("- Status applies only to the named surface, not the whole platform.")
$lines.Add("- ProGPU is intentionally out of scope.")
$lines.Add("")
$lines.Add("| Id | Platform | Surface | Status | Evidence | Limitations / next owner |")
$lines.Add("|---|---|---|---|---|---|")
foreach($capability in $capabilities) {
    $lines.Add("| $($capability.id) | $($capability.platform) | $($capability.surface) | $($capability.status) | $($capability.evidence -join '; ') | $($capability.limitations -join '; ') |")
}
$lines.Add(""); $lines.Add("## Portability risks"); $lines.Add("")
$lines.Add("| Id | Scope | Current fact | Handoff |")
$lines.Add("|---|---|---|---|")
foreach($risk in $risks) { $lines.Add("| $($risk.id) | $($risk.scope) | $($risk.fact) | $($risk.handoff) |") }
$lines.Add(""); $lines.Add("Package release and general sample publication remain blocked through P8-5.")
[IO.File]::WriteAllText((Join-Path $root "PLATFORM_SUPPORT.md"), ($lines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
