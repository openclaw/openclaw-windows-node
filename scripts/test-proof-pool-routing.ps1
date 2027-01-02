[CmdletBinding()]
param([string]$RepoRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
. (Join-Path $PSScriptRoot 'ProofEvidence.ps1')
$router = Join-Path $PSScriptRoot 'Get-ProofPoolRouting.ps1'
$root = Join-Path $RepoRoot ('TestResults\proof-routing-' + [guid]::NewGuid().ToString('N'))
$head = (& git -C $RepoRoot rev-parse HEAD).Trim()
$otherHead = if ($head -ceq ('a' * 40)) { 'b' * 40 } else { 'a' * 40 }
$checks = 0
$inventory = Get-Content (Join-Path $RepoRoot '.github\proof-pools.json') -Raw | ConvertFrom-Json
function Get-Pool([string]$Id) { @($inventory.pools | Where-Object id -ceq $Id)[0] }
$mxc = Get-Pool 'windows-wsl-mxc'
$gpu = Get-Pool 'windows-wsl-dgx-blackwell'
$ui = Get-Pool 'windows-winui-interactive'

function New-Capabilities([string[]]$Ids) {
    @($Ids | ForEach-Object { [ordered]@{ id = $_; evidence = 'https://github.com/openclaw/openclaw-windows-node/actions/runs/1'; verifiedUtc = '2026-12-01T00:00:00Z' } })
}
function New-Approval([string]$Pool, [string[]]$Automated = @()) {
    [ordered]@{ poolId = $Pool; approvedBy = 'maintainer'; approval = 'https://github.com/openclaw/openclaw-windows-node/issues/1'; automatedCommands = $Automated }
}
function Write-Profiles([string]$Name, [object[]]$Runners) {
    $path = Join-Path $root "$Name.json"
    [ordered]@{ schemaVersion = 1; runners = $Runners } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding UTF8
    $path
}
function Invoke-Router([hashtable]$Arguments) {
    $Arguments.RepoRoot = $RepoRoot
    if (-not $Arguments.ContainsKey('HeadSha')) { $Arguments.HeadSha = $head }
    & $router @Arguments | ConvertFrom-Json
}
function Get-PoolReport($Report, [string]$Id) { @($Report.pools | Where-Object poolId -ceq $Id)[0] }
function Get-CommandReport($Pool, [string]$Id) { @($Pool.commands | Where-Object id -ceq $Id)[0] }
function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}
function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $Reason) { throw "Unexpected rejection (wanted $Reason): $($_.Exception.Message)" }
        $script:checks++
        return
    }
    throw "Expected rejection: $Reason"
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    # Checked-in registry: no runner has verified capabilities or approvals, so nothing routes.
    $registry = Invoke-Router @{ PoolId = @($inventory.pools | ForEach-Object id) }
    foreach ($pool in $registry.pools) {
        Assert-True ($pool.state -eq 'blocked' -and -not $pool.eligibleRunners.Count -and $null -eq $pool.request -and
            @($pool.blockedReasons | Where-Object { $_ -like 'no-eligible-runner:*' }).Count) "Registry unexpectedly routes $($pool.poolId)."
        Assert-True (-not $pool.completePoolProof) 'Routing must never claim complete pool proof.'
    }

    # An RTX/MXC runner labelled with every capability name qualifies only for the pool it verified and was approved for.
    $labelled = @('rtx', 'mxc') + @($mxc.requiredCapabilities) + @($gpu.requiredCapabilities)
    $profiles = Write-Profiles 'rtx-mxc' @([ordered]@{
        id = 'rtx-mxc'; runsOn = $labelled
        verifiedCapabilities = New-Capabilities $mxc.requiredCapabilities
        approvedPools = @(New-Approval 'windows-wsl-mxc')
    })
    $report = Invoke-Router @{ PoolId = @('windows-wsl-mxc', 'windows-wsl-dgx-blackwell'); RunnerProfilePath = $profiles }
    $mxcReport = Get-PoolReport $report 'windows-wsl-mxc'
    Assert-True ($mxcReport.state -eq 'ready-to-request' -and $mxcReport.eligibleRunners -ceq 'rtx-mxc') 'Verified, approved runner did not route.'
    Assert-True ($mxcReport.request.headSha -ceq $head -and $mxcReport.request.poolId -ceq 'windows-wsl-mxc' -and
        $mxcReport.request.reuseKey -ceq "windows-wsl-mxc@$head" -and $mxcReport.request.commands -ceq 'run-mxc-e2e' -and
        $mxcReport.request.authorization -match 'maintainer-approval') 'Request does not carry pool, head, and approval boundary.'
    $gpuReport = Get-PoolReport $report 'windows-wsl-dgx-blackwell'
    $gpuReasons = @($gpuReport.ineligibleRunners[0].reasons) -join ' '
    Assert-True ($gpuReport.state -eq 'blocked' -and $null -eq $gpuReport.request) 'RTX/MXC labels qualified a different pool.'
    Assert-True ($gpuReasons -match 'nvidia-dgx-or-blackwell' -and $gpuReasons -match 'wsl-gpu-paravirtualization' -and
        $gpuReasons -match 'not-maintainer-approved') 'Blocked reason omits missing capabilities or approval.'

    # Verified capabilities without pool approval do not route.
    $profiles = Write-Profiles 'unapproved' @([ordered]@{
        id = 'gpu'; runsOn = @('gpu'); verifiedCapabilities = New-Capabilities $gpu.requiredCapabilities; approvedPools = @()
    })
    $report = Get-PoolReport (Invoke-Router @{ PoolId = @('windows-wsl-dgx-blackwell'); RunnerProfilePath = $profiles }) 'windows-wsl-dgx-blackwell'
    Assert-True ($report.state -eq 'blocked' -and ($report.ineligibleRunners[0].reasons -join ' ') -ceq 'not-maintainer-approved-for-pool') 'Unapproved runner routed.'

    # Manual proof stays manual unless the approved runner is declared to supply it.
    $profiles = Write-Profiles 'gpu-manual' @([ordered]@{
        id = 'gpu'; runsOn = @('gpu'); verifiedCapabilities = New-Capabilities $gpu.requiredCapabilities
        approvedPools = @(New-Approval 'windows-wsl-dgx-blackwell')
    })
    $report = Get-PoolReport (Invoke-Router @{ PoolId = @('windows-wsl-dgx-blackwell'); RunnerProfilePath = $profiles }) 'windows-wsl-dgx-blackwell'
    Assert-True ((Get-CommandReport $report 'exercise-local-ai').status -eq 'manual-required' -and
        (Get-CommandReport $report 'run-local-ai-gpu-tests').status -eq 'existing-test-not-run' -and
        $report.request.commands -cnotcontains 'exercise-local-ai' -and
        $report.blockedReasons -ccontains 'manual-proof-required: exercise-local-ai') 'Manual proof was routed to a runner.'
    $profiles = Write-Profiles 'gpu-automated' @([ordered]@{
        id = 'gpu'; runsOn = @('gpu'); verifiedCapabilities = New-Capabilities $gpu.requiredCapabilities
        approvedPools = @(New-Approval 'windows-wsl-dgx-blackwell' @('exercise-local-ai'))
    })
    $report = Get-PoolReport (Invoke-Router @{ PoolId = @('windows-wsl-dgx-blackwell'); RunnerProfilePath = $profiles }) 'windows-wsl-dgx-blackwell'
    Assert-True ((Get-CommandReport $report 'exercise-local-ai').status -eq 'runner-command-not-run' -and
        $report.request.commands -ccontains 'exercise-local-ai') 'Approved automation of manual evidence was not routed.'

    # A missing scenario is author follow-up, distinct from an existing test that has not run.
    $report = Get-PoolReport (Invoke-Router @{ PoolId = @('windows-wsl-dgx-blackwell'); RunnerProfilePath = $profiles
        MissingScenario = @('windows-wsl-dgx-blackwell=No test covers restart after driver reset.') }) 'windows-wsl-dgx-blackwell'
    Assert-True ($report.state -eq 'author-follow-up' -and $report.missingRegressionScenarios -ceq 'No test covers restart after driver reset.' -and
        (Get-CommandReport $report 'run-local-ai-gpu-tests').status -eq 'existing-test-not-run') 'Missing scenario was conflated with a test not yet run.'

    # Evidence: only valid summaries for a requested pool at the same head count.
    $binding = Get-ProofCommandBinding $RepoRoot 'tests\OpenClaw.Tray.UITests\OpenClaw.Tray.UITests.csproj' 'Category=Accessibility' 'winui-accessibility' 'win-x64'
    $invocation = New-TestInvocation -ResultsDirectory $root -TrxFileName 'winui-accessibility.trx'
    $stamp = [DateTime]::UtcNow.ToString('o')
    $trx = "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Times start='$stamp' finish='$stamp'/><Results><UnitTestResult executionId='$([guid]::NewGuid())' outcome='Passed' /></Results><ResultSummary outcome='Completed'><Counters total='1' executed='1' passed='1' failed='0' notExecuted='0' error='0'/></ResultSummary></TestRun>"
    Set-Content -LiteralPath $invocation.report -Value $trx -Encoding UTF8
    $result = Read-TestResultContract $invocation.report ([DateTime]::Parse($invocation.startedUtc).ToUniversalTime()) 0
    Write-ProofEvidence $RepoRoot $binding $invocation (Get-ProofSourceIdentity $RepoRoot) 0 $result '' | Out-Null
    $summary = Join-Path $invocation.directory 'evidence-summary.json'
    $dispatch = Join-Path $root 'dispatch.json'
    Set-Content -LiteralPath $dispatch -Value '{"poolId":"windows-winui-interactive","status":"queued"}'
    $report = Invoke-Router @{ PoolId = @('windows-winui-interactive'); EvidenceSummaryPath = @($summary, $dispatch) }
    $uiReport = Get-PoolReport $report 'windows-winui-interactive'
    Assert-True ((Get-CommandReport $uiReport 'run-accessibility-scan').status -eq 'execution-evidence-valid' -and
        (Get-CommandReport $uiReport 'exercise-changed-ui').status -eq 'manual-required' -and
        (Get-CommandReport $uiReport 'launch-isolated-tray').status -eq 'runner-command-not-run' -and
        $uiReport.state -eq 'blocked' -and -not $uiReport.completePoolProof) 'Valid evidence was not recorded without overclaiming.'
    Assert-True (@($report.rejectedEvidence | Where-Object { $_.path -ceq $dispatch -and $_.reason -match 'dispatch record' }).Count -eq 1) 'Dispatch record counted as proof.'
    $report = Invoke-Router @{ PoolId = @('windows-wsl-mxc'); EvidenceSummaryPath = @($summary) }
    Assert-True ($report.rejectedEvidence[0].reason -match 'unrelated-pool') 'Unrelated evidence was not rejected.'
    $report = Invoke-Router @{ PoolId = @('windows-winui-interactive'); EvidenceSummaryPath = @($summary); HeadSha = $otherHead }
    Assert-True ($report.rejectedEvidence[0].reason -match 'local-checkout-not-at-head') 'Evidence for another head was accepted.'
    Set-Content -LiteralPath $invocation.report -Value ($trx.Replace("outcome='Passed'", "outcome='NotExecuted'").Replace("executed='1' passed='1'", "executed='0' passed='0'").Replace("notExecuted='0'", "notExecuted='1'")) -Encoding UTF8
    $report = Invoke-Router @{ PoolId = @('windows-winui-interactive'); EvidenceSummaryPath = @($summary) }
    Assert-True ($report.rejectedEvidence.Count -eq 1 -and
        (Get-CommandReport (Get-PoolReport $report 'windows-winui-interactive') 'run-accessibility-scan').status -eq 'existing-test-not-run') 'Skipped evidence counted as proof.'

    # Profiles cannot assert capabilities or automation without verifiable records.
    $invalid = @(
        @{ Reason = 'https evidence'; Runner = [ordered]@{ id = 'x'; runsOn = @('x'); verifiedCapabilities = @([ordered]@{ id = 'wsl2'; evidence = ''; verifiedUtc = '2026-12-01T00:00:00Z' }); approvedPools = @() } }
        @{ Reason = 'unknown capability'; Runner = [ordered]@{ id = 'x'; runsOn = @('x'); verifiedCapabilities = New-Capabilities @('rtx'); approvedPools = @() } }
        @{ Reason = 'only automate manual'; Runner = [ordered]@{ id = 'x'; runsOn = @('x'); verifiedCapabilities = @(); approvedPools = @(New-Approval 'windows-wsl-mxc' @('run-mxc-e2e')) } }
        @{ Reason = 'unknown or repeated pool'; Runner = [ordered]@{ id = 'x'; runsOn = @('x'); verifiedCapabilities = @(); approvedPools = @(New-Approval 'invented-pool') } }
    )
    foreach ($case in $invalid) {
        $path = Write-Profiles 'invalid' @($case.Runner)
        Assert-Rejected { Invoke-Router @{ PoolId = @('windows-wsl-mxc'); RunnerProfilePath = $path } } $case.Reason
    }
    Assert-Rejected { Invoke-Router @{ PoolId = @('windows-wsl-mxc'); HeadSha = 'main' } } 'HeadSha'
    Assert-Rejected { Invoke-Router @{ PoolId = @('invented-pool') } } 'Unknown proof pool'
    Assert-Rejected { Invoke-Router @{ PoolId = @('windows-wsl-mxc'); MissingScenario = @('no separator') } } 'MissingScenario'
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
Write-Output "Proof-pool routing contract checks passed: $checks"
