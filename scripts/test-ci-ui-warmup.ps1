[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CiUiWarmup.ps1')

$saved = @{}
foreach ($name in 'RUNNER_TEMP', 'OPENCLAW_CI_UI_WARMUP', 'OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS', 'OPENCLAW_UI_FIXTURE_TIMEOUT_SECONDS', 'OPENCLAW_TRAY_DATA_DIR') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
function Assert-Equal($Expected, $Actual, [string]$Message) {
    if ("$Expected" -cne "$Actual") { throw "$Message Expected '$Expected', got '$Actual'." }
}

try {
    [Environment]::SetEnvironmentVariable('OPENCLAW_UI_FIXTURE_TIMEOUT_SECONDS', $null)
    [Environment]::SetEnvironmentVariable('OPENCLAW_TRAY_DATA_DIR', 'measured-run-data')
    [Environment]::SetEnvironmentVariable('RUNNER_TEMP', $null)

    # Defaults and the bounded timeout knob.
    [Environment]::SetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS', $null)
    Assert-Equal 300 (Get-CiUiWarmupTimeoutSeconds) 'The default warm-up budget changed.'
    [Environment]::SetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS', '45')
    Assert-Equal 45 (Get-CiUiWarmupTimeoutSeconds) 'A valid warm-up budget was ignored.'
    foreach ($invalid in '0', '1801', 'abc', '-5') {
        [Environment]::SetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS', $invalid)
        Assert-Equal 300 (Get-CiUiWarmupTimeoutSeconds -WarningAction SilentlyContinue) "Invalid budget '$invalid' was accepted."
    }

    # The warm-up selects only its own test, with the runtime and a hang bound past its budget.
    $arguments = Get-CiUiWarmupArguments -Project 'tests/OpenClaw.Tray.UITests' -Configuration 'Debug' -Runtime 'win-x64' -ResultsDirectory 'r' -TimeoutSeconds 45
    Assert-Equal 'test tests/OpenClaw.Tray.UITests --no-build -c Debug -r win-x64 --filter FullyQualifiedName=OpenClaw.Tray.UITests.UIStartupWarmupTests.FixtureStarts --results-directory r --blame-hang --blame-hang-timeout 105s --blame-hang-dump-type none' ($arguments -join ' ') 'Warm-up arguments changed.'
    $noRuntime = Get-CiUiWarmupArguments -Project 'p' -Configuration 'Release' -Runtime '' -ResultsDirectory 'r' -TimeoutSeconds 300
    if ($noRuntime -contains '-r') { throw 'An empty runtime must not add -r.' }

    # The child sees the longer fixture budget and its own data folder; the caller's values return.
    [Environment]::SetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP_TIMEOUT_SECONDS', '45')
    $seen = @{}
    $fake = { $seen.Timeout = $env:OPENCLAW_UI_FIXTURE_TIMEOUT_SECONDS; $seen.Data = $env:OPENCLAW_TRAY_DATA_DIR; $seen.Args = $args -join ' '; $global:LASTEXITCODE = 1; 'fake failure line' }
    $host_ = Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -Runtime 'win-x64' -DotNet $fake 6>&1 | ForEach-Object { "$_" }
    Assert-Equal 45 $seen.Timeout 'The warm-up did not raise its own fixture budget.'
    if ($seen.Data -notlike '*openclaw-ui-warmup-*\data') { throw "The warm-up used the measured run's data folder: $($seen.Data)" }
    if ($seen.Args -notlike '*UIStartupWarmupTests.FixtureStarts*') { throw 'The warm-up did not select its test.' }
    Assert-Equal $null $env:OPENCLAW_UI_FIXTURE_TIMEOUT_SECONDS 'The measured run inherited the warm-up budget.'
    Assert-Equal 'measured-run-data' $env:OPENCLAW_TRAY_DATA_DIR 'The measured run lost its data folder.'
    Assert-Equal 0 $global:LASTEXITCODE 'A failed warm-up leaked its exit code.'
    if (-not ($host_ -match 'CI UI warm-up: exit=1 ')) { throw "A failed warm-up was not reported: $host_" }
    if (-not ($host_ -match 'fake failure line')) { throw 'A failed warm-up hid its output.' }

    # A throwing command is reported, never rethrown.
    Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -DotNet { throw [InvalidOperationException]::new('boom') } 6>&1 | Out-Null

    # Disabled by the knob: the command never runs.
    [Environment]::SetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP', '0')
    $ran = $false
    Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -DotNet { $script:ran = $true } 6>&1 | Out-Null
    if ($ran) { throw 'OPENCLAW_CI_UI_WARMUP=0 did not disable the warm-up.' }
    [Environment]::SetEnvironmentVariable('OPENCLAW_CI_UI_WARMUP', $null)

    # A step budget caps the warm-up at 40% of the step, hang grace included, or skips it.
    Assert-Equal 300 (Get-CiUiWarmupBudgetSeconds -ConfiguredSeconds 300 -StepTimeoutMinutes 0) 'No step budget must not cap the warm-up.'
    Assert-Equal 300 (Get-CiUiWarmupBudgetSeconds -ConfiguredSeconds 300 -StepTimeoutMinutes 25) 'A 25-minute step must keep the default budget.'
    Assert-Equal 60 (Get-CiUiWarmupBudgetSeconds -ConfiguredSeconds 300 -StepTimeoutMinutes 5) 'A 5-minute step must cap the budget at 60 s.'
    Assert-Equal 0 (Get-CiUiWarmupBudgetSeconds -ConfiguredSeconds 300 -StepTimeoutMinutes 3) 'A 3-minute step must skip the warm-up.'
    $capped = @{}
    Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -StepTimeoutMinutes 5 -DotNet { $capped.Timeout = $env:OPENCLAW_UI_FIXTURE_TIMEOUT_SECONDS; $capped.Args = $args -join ' '; $global:LASTEXITCODE = 0 } 6>&1 | Out-Null
    Assert-Equal 45 $capped.Timeout 'The step cap must not raise a smaller configured budget.'
    $ranShort = $false
    $short = Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -StepTimeoutMinutes 3 -DotNet { $script:ranShort = $true } 6>&1 | ForEach-Object { "$_" }
    if ($ranShort -or -not ($short -match 'skipped')) { throw 'A too-short step budget did not skip the warm-up.' }

    # On a runner, a passed warm-up marks the job, and later lanes with the same build skip it.
    $runnerTemp = Join-Path ([IO.Path]::GetTempPath()) ('ui-warmup-test-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $runnerTemp | Out-Null
    $savedRunnerTemp = $env:RUNNER_TEMP
    try {
        $env:RUNNER_TEMP = $runnerTemp
        $count = @{ n = 0 }
        $pass = { $count.n++; $global:LASTEXITCODE = 0 }
        $fail = { $count.n++; $global:LASTEXITCODE = 1 }
        Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -Runtime 'win-x64' -DotNet $fail 6>&1 | Out-Null
        Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -Runtime 'win-x64' -DotNet $pass 6>&1 | Out-Null
        Invoke-CiUiWarmup -Project 'p' -Configuration 'Debug' -Runtime 'win-x64' -DotNet $pass 6>&1 | Out-Null
        Assert-Equal 2 $count.n 'A failed warm-up must not mark the job, and a passed one must.'
        Invoke-CiUiWarmup -Project 'p' -Configuration 'Release' -Runtime 'win-x64' -DotNet $pass 6>&1 | Out-Null
        Assert-Equal 3 $count.n 'Another configuration must still warm up.'
    } finally {
        $env:RUNNER_TEMP = $savedRunnerTemp
        Remove-Item -LiteralPath $runnerTemp -Recurse -Force
    }
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
Write-Host 'CI UI warm-up tests passed: budget knob, step cap, job marker, selection, isolation, non-fatal failure and opt-out.'
