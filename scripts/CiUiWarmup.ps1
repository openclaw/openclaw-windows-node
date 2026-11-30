<#
.SYNOPSIS
    Starts the WinUI test fixture once, outside the measured run, before a native UI lane.
.DESCRIPTION
    The first load of the Windows App Runtime, WinUI and the UI test assemblies in a CI job reads
    those files cold. On a runner with contended storage that first load can take longer than the
    UIThreadFixture's 90 s startup budget, failing every fixture test in the lane, while later
    loads are fast. Invoke-CiUiWarmup runs only UIStartupWarmupTests in a separate testhost with a
    longer fixture budget, so that cold load happens before the measured run. The measured run
    keeps the 90 s budget.

    The warm-up is diagnostics-grade: it never throws and never changes the lane's result. It is
    configured only through environment variables, because alpha promotion runs the current
    workflow against older runner scripts, which ignore unknown variables but reject unknown
    parameters:
    - OPENCLAW_CI_UI_WARMUP: 0 disables the warm-up (default enabled).
    - OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS: the warm-up's fixture startup budget, 1 to 1800
      (default 300). The warm-up testhost is ended 60 s after that budget.
    With a step budget, the warm-up and its hang grace take at most 40% of the step, leaving the
    rest to the measured run; below a 30 s fixture budget it is skipped. On a CI runner, a passed
    warm-up writes a marker under RUNNER_TEMP, so later lanes in the job with the same
    configuration and runtime skip it.
    Dot-sourcing this file does not change the caller's strict mode.
.EXAMPLE
    . (Join-Path $PSScriptRoot 'CiUiWarmup.ps1')
    Invoke-CiUiWarmup -Project tests/OpenClaw.Tray.UITests -Configuration Debug -Runtime win-x64
#>

$script:CiUiWarmupFilter = 'FullyQualifiedName=OpenClaw.Tray.UITests.UIStartupWarmupTests.FixtureStarts'
$script:CiUiWarmupDefaultTimeoutSeconds = 300
$script:CiUiWarmupHangGraceSeconds = 60
$script:CiUiWarmupStepShare = 0.4
$script:CiUiWarmupMinimumSeconds = 30

# The warm-up fixture budget from OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS, or the default.
function Get-CiUiWarmupTimeoutSeconds {
    [CmdletBinding()] param()
    $configured = [Environment]::GetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS')
    if ([string]::IsNullOrWhiteSpace($configured)) { return $script:CiUiWarmupDefaultTimeoutSeconds }
    $seconds = 0
    if ([int]::TryParse($configured.Trim(), [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$seconds) -and
        $seconds -ge 1 -and $seconds -le 1800) { return $seconds }
    Write-Warning "OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS must be a whole number of seconds from 1 to 1800; using $($script:CiUiWarmupDefaultTimeoutSeconds)."
    return $script:CiUiWarmupDefaultTimeoutSeconds
}

# The dotnet arguments for the warm-up run.
function Get-CiUiWarmupArguments([string]$Project, [string]$Configuration, [string]$Runtime, [string]$ResultsDirectory, [int]$TimeoutSeconds) {
    $arguments = [Collections.Generic.List[string]]::new()
    foreach ($argument in @('test', $Project, '--no-build', '-c', $Configuration)) { $arguments.Add($argument) }
    if (-not [string]::IsNullOrWhiteSpace($Runtime)) { $arguments.Add('-r'); $arguments.Add($Runtime) }
    foreach ($argument in @('--filter', $script:CiUiWarmupFilter, '--results-directory', $ResultsDirectory,
            '--blame-hang', '--blame-hang-timeout', "$($TimeoutSeconds + $script:CiUiWarmupHangGraceSeconds)s",
            '--blame-hang-dump-type', 'none')) { $arguments.Add($argument) }
    return , $arguments.ToArray()
}

# The fixture budget that fits the step: the warm-up and its hang grace use at most 40% of it.
# Returns 0 when that leaves less than the minimum; a step budget of 0 means no cap.
function Get-CiUiWarmupBudgetSeconds([int]$ConfiguredSeconds, [int]$StepTimeoutMinutes) {
    if ($StepTimeoutMinutes -le 0) { return $ConfiguredSeconds }
    $fits = [int][Math]::Floor($StepTimeoutMinutes * 60 * $script:CiUiWarmupStepShare) - $script:CiUiWarmupHangGraceSeconds
    $budget = [Math]::Min($ConfiguredSeconds, $fits)
    if ($budget -lt $script:CiUiWarmupMinimumSeconds) { return 0 }
    return $budget
}

# The per-job marker of a passed warm-up, or $null outside a CI runner.
function Get-CiUiWarmupMarker([string]$Configuration, [string]$Runtime) {
    $temp = [Environment]::GetEnvironmentVariable('RUNNER_TEMP')
    if ([string]::IsNullOrWhiteSpace($temp)) { return $null }
    $runtimeName = if ([string]::IsNullOrWhiteSpace($Runtime)) { 'any' } else { $Runtime }
    return Join-Path $temp "openclaw-ui-warmup-$Configuration-$runtimeName.ok"
}

# Runs the warm-up unless OPENCLAW_CI_UI_WARMUP is 0, the job already warmed this build, or the
# step budget is too short. Writes a start and a summary line; never throws.
# -DotNet replaces the dotnet command, for the script test.
function Invoke-CiUiWarmup {
    param(
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$Configuration,
        [string]$Runtime,
        [int]$StepTimeoutMinutes = 0,
        [scriptblock]$DotNet = { & dotnet @args }
    )
    if ([Environment]::GetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP') -eq '0') {
        Write-Host 'CI UI warm-up: disabled (OPENCLAW_CI_UI_WARMUP=0).'
        return
    }
    $marker = Get-CiUiWarmupMarker -Configuration $Configuration -Runtime $Runtime
    if ($marker -and (Test-Path -LiteralPath $marker)) {
        Write-Host "CI UI warm-up: skipped (this job already warmed $Configuration $Runtime)."
        return
    }
    $timeoutSeconds = Get-CiUiWarmupBudgetSeconds -ConfiguredSeconds (Get-CiUiWarmupTimeoutSeconds) -StepTimeoutMinutes $StepTimeoutMinutes
    if ($timeoutSeconds -eq 0) {
        Write-Host "CI UI warm-up: skipped (the $StepTimeoutMinutes-minute step budget is too short)."
        return
    }
    # Start and end times let crash-metadata collection tell the warm-up testhost from the measured one.
    Write-Host "CI UI warm-up: starting utc=$([DateTime]::UtcNow.ToString('o')) fixtureBudgetSeconds=$timeoutSeconds hangSeconds=$($timeoutSeconds + $script:CiUiWarmupHangGraceSeconds)"
    $root = Join-Path ([IO.Path]::GetTempPath()) ('openclaw-ui-warmup-' + [Guid]::NewGuid().ToString('N'))
    # The warm-up writes only under its own folder, never the measured run's profile or results.
    $variables = [ordered]@{
        OPENCLAW_UI_FIXTURE_TIMEOUT_SECONDS = [string]$timeoutSeconds
        OPENCLAW_TRAY_DATA_DIR = Join-Path $root 'data'
        OPENCLAW_TRAY_APPDATA_DIR = Join-Path $root 'appdata'
        OPENCLAW_TRAY_LOCALAPPDATA_DIR = Join-Path $root 'localappdata'
        OPENCLAW_TRAY_LOCAL_DATA_DIR = Join-Path $root 'localappdata\OpenClawTray'
    }
    $previous = @{}
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $exitCode = $null
    $output = @()
    try {
        foreach ($name in $variables.Keys) {
            $previous[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $variables[$name])
        }
        $arguments = Get-CiUiWarmupArguments -Project $Project -Configuration $Configuration -Runtime $Runtime `
            -ResultsDirectory (Join-Path $root 'results') -TimeoutSeconds $timeoutSeconds
        $global:LASTEXITCODE = 0
        $output = @(& $DotNet @arguments 2>&1 | ForEach-Object { "$_" })
        $exitCode = $global:LASTEXITCODE
    } catch {
        $output += "warm-up error: $($_.Exception.GetType().Name)"
    } finally {
        foreach ($name in $variables.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
        $global:LASTEXITCODE = 0
        # slopwatch-ignore: SW003 Cleanup of the warm-up's own temp folder must never fail the lane.
        try { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction Stop } catch { }
    }
    $seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1)
    Write-Host "CI UI warm-up: exit=$exitCode seconds=$seconds fixtureBudgetSeconds=$timeoutSeconds endUtc=$([DateTime]::UtcNow.ToString('o'))"
    if ($exitCode -eq 0 -and $marker) {
        # slopwatch-ignore: SW003 A missing marker only repeats the warm-up in a later lane.
        try { Set-Content -LiteralPath $marker -Value 'ok' -ErrorAction Stop } catch { }
    }
    if ($exitCode -ne 0) {
        # The measured run still runs and reports its own result; show why the warm-up did not pass.
        $output | Select-Object -Last 20 | ForEach-Object { Write-Host "CI UI warm-up: $_" }
    }
}
