<#
.SYNOPSIS
    Reports which approved CI runners can supply each declared proof pool at a PR head.

.DESCRIPTION
    Read-only. Matches every pool requiredCapabilities entry against runner
    verifiedCapabilities in .github/proof-runners.json and requires a maintainer
    approvedPools entry for the same pool. runsOn labels and unverifiedClaims are
    never capabilities. Only inventory-bound evidence-summary.json files that pass
    Test-ProofEvidence at the same head count as execution evidence. The report
    never dispatches, leases, or authorizes a run, and never claims complete pool proof.

.EXAMPLE
    .\scripts\Get-ProofPoolRouting.ps1 -HeadSha (git rev-parse HEAD) -PoolId windows-wsl-mxc `
      -MissingScenario 'windows-wsl-mxc=No E2E asserts the new denied-path message.'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HeadSha,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string[]]$PoolId,
    [string[]]$EvidenceSummaryPath = @(),
    [string[]]$MissingScenario = @(),
    [string]$RunnerProfilePath,
    [string]$RepoRoot
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not $RunnerProfilePath) { $RunnerProfilePath = Join-Path $RepoRoot '.github\proof-runners.json' }
. (Join-Path $PSScriptRoot 'ProofEvidence.ps1')

if ($HeadSha -cnotmatch '^[a-f0-9]{40}$') { throw 'HeadSha must be a full lowercase 40-character commit SHA.' }
$inventory = Get-Content -LiteralPath (Join-Path $RepoRoot '.github\proof-pools.json') -Raw | ConvertFrom-Json
$poolsById = @{}
foreach ($pool in $inventory.pools) { $poolsById[$pool.id] = $pool }
$knownCapabilities = @($inventory.pools | ForEach-Object { $_.requiredCapabilities } | Sort-Object -Unique)

function Get-Property($Object, [string]$Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    $property.Value
}

function Assert-HttpsReference([string]$Value, [string]$Context) {
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value -cnotmatch '^https://\S+$') {
        throw "$Context requires an https evidence reference."
    }
}

function Read-RunnerProfiles([string]$Path) {
    $registry = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    if ((Get-Property $registry 'schemaVersion') -ne 1) { throw 'Unsupported runner profile schemaVersion.' }
    $ids = @{}
    foreach ($runner in @(Get-Property $registry 'runners')) {
        $id = [string](Get-Property $runner 'id')
        if ($id -cnotmatch '^[a-z0-9][a-z0-9-]*$' -or $ids.ContainsKey($id)) { throw "Runner id '$id' is invalid or duplicated." }
        $ids[$id] = $true
        $labels = @(Get-Property $runner 'runsOn')
        if ($labels.Count -eq 0 -or @($labels | Where-Object { [string]::IsNullOrWhiteSpace($_) }).Count) {
            throw "Runner '$id' requires runsOn labels."
        }
        $seen = @{}
        foreach ($capability in @(Get-Property $runner 'verifiedCapabilities')) {
            $capabilityId = [string](Get-Property $capability 'id')
            if ($capabilityId -cnotin $knownCapabilities) { throw "Runner '$id' verifies unknown capability '$capabilityId'." }
            if ($seen.ContainsKey($capabilityId)) { throw "Runner '$id' repeats capability '$capabilityId'." }
            $seen[$capabilityId] = $true
            Assert-HttpsReference (Get-Property $capability 'evidence') "Runner '$id' capability '$capabilityId'"
            $verified = [DateTimeOffset]::MinValue
            if (-not [DateTimeOffset]::TryParse([string](Get-Property $capability 'verifiedUtc'), [ref]$verified) -or
                $verified -gt [DateTimeOffset]::UtcNow.AddMinutes(5)) {
                throw "Runner '$id' capability '$capabilityId' requires a past verifiedUtc."
            }
        }
        $approvedIds = @{}
        foreach ($approval in @(Get-Property $runner 'approvedPools')) {
            $approvedPool = [string](Get-Property $approval 'poolId')
            if (-not $poolsById.ContainsKey($approvedPool) -or $approvedIds.ContainsKey($approvedPool)) {
                throw "Runner '$id' approval names an unknown or repeated pool '$approvedPool'."
            }
            $approvedIds[$approvedPool] = $true
            if ([string]::IsNullOrWhiteSpace([string](Get-Property $approval 'approvedBy'))) { throw "Runner '$id' approval for '$approvedPool' requires approvedBy." }
            Assert-HttpsReference (Get-Property $approval 'approval') "Runner '$id' approval for '$approvedPool'"
            $manualIds = @($poolsById[$approvedPool].authoritativeCommands | Where-Object { $_.kind -ceq 'manual' } | ForEach-Object { $_.id })
            foreach ($commandId in @(Get-Property $approval 'automatedCommands')) {
                if ($commandId -cnotin $manualIds) { throw "Runner '$id' can only automate manual commands of '$approvedPool'; '$commandId' is not one." }
            }
        }
    }
    @(Get-Property $registry 'runners')
}

function Get-RunnerEligibility($Runner, $Pool) {
    $verified = @(@(Get-Property $Runner 'verifiedCapabilities') | ForEach-Object { $_.id })
    $missing = @($Pool.requiredCapabilities | Where-Object { $_ -cnotin $verified })
    $approval = @(@(Get-Property $Runner 'approvedPools') | Where-Object { $_.poolId -ceq $Pool.id })
    $reasons = @()
    if ($missing.Count) { $reasons += "unverified-capabilities: $($missing -join ', ')" }
    if (-not $approval.Count) { $reasons += "not-maintainer-approved-for-pool" }
    [pscustomobject]@{
        runnerId = $Runner.id
        eligible = $reasons.Count -eq 0
        reasons = $reasons
        automatedCommands = if ($approval.Count) { @(Get-Property $approval[0] 'automatedCommands') } else { @() }
        runsOn = @($Runner.runsOn)
    }
}

$runners = Read-RunnerProfiles $RunnerProfilePath
foreach ($id in $PoolId) { if (-not $poolsById.ContainsKey($id)) { throw "Unknown proof pool '$id'." } }

$scenarios = @{}
foreach ($entry in $MissingScenario) {
    if ($entry -notmatch '^(?<pool>[a-z0-9-]+)=(?<text>\S.*)$' -or -not $poolsById.ContainsKey($Matches['pool'])) {
        throw "MissingScenario must be '<pool-id>=<description>' for a known pool."
    }
    if (-not $scenarios.ContainsKey($Matches['pool'])) { $scenarios[$Matches['pool']] = @() }
    $scenarios[$Matches['pool']] += $Matches['text'].Trim()
}

$validEvidence = @{}
$rejectedEvidence = @()
$localHead = (& git -C $RepoRoot rev-parse HEAD).Trim()
foreach ($path in $EvidenceSummaryPath) {
    $reason = $null
    $summary = $null
    try {
        if ([IO.Path]::GetFileName($path) -cne 'evidence-summary.json') { throw 'Expected an evidence-summary.json, not a dispatch record or arbitrary JSON.' }
        $summary = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        if ([string](Get-Property $summary 'poolId') -cnotin $PoolId) { throw 'unrelated-pool: evidence does not belong to a requested pool.' }
        if ($localHead -cne $HeadSha) { throw 'local-checkout-not-at-head: validate evidence from a checkout of the requested PR head.' }
        if ([string](Get-Property (Get-Property $summary 'source') 'head') -cne $HeadSha) { throw 'stale-head: evidence was produced for a different commit.' }
        [void](Test-ProofEvidence -RepoRoot $RepoRoot -SummaryPath @($path) -RequiredPoolId @($summary.poolId) -RequiredCommandId @("$($summary.poolId)/$($summary.commandId)"))
    } catch { $reason = $_.Exception.Message }
    if ($reason) {
        $rejectedEvidence += [pscustomobject][ordered]@{ path = $path; reason = $reason }
    } else {
        $validEvidence["$($summary.poolId)/$($summary.commandId)"] = $path
    }
}

$reports = foreach ($id in $PoolId) {
    $pool = $poolsById[$id]
    $eligibility = @($runners | ForEach-Object { Get-RunnerEligibility $_ $pool })
    $eligible = @($eligibility | Where-Object { $_.eligible } | Sort-Object runnerId)
    $selected = if ($eligible.Count) { $eligible[0] } else { $null }
    $blockedReasons = @()
    if (-not $eligible.Count) {
        $blockedReasons += "no-eligible-runner: no approved runner profile verifies every required capability ($($pool.requiredCapabilities -join ', '))."
    }
    $commands = foreach ($command in $pool.authoritativeCommands) {
        $key = "$id/$($command.id)"
        $automated = $null -ne $selected -and $command.id -cin $selected.automatedCommands
        if ($command.kind -ceq 'proof-test' -and $validEvidence.ContainsKey($key)) {
            $status = 'execution-evidence-valid'
            $reason = 'Selected-test execution evidence matches this head; host capability and visual or runtime acceptance remain reviewer checks.'
        } elseif ($command.kind -ceq 'manual' -and -not $automated) {
            $status = 'manual-required'
            $reason = 'No approved runner supplies this manual evidence; a reviewer-authorized person must collect it.'
            $blockedReasons += "manual-proof-required: $($command.id)"
        } elseif ($command.kind -ceq 'proof-test') {
            $status = 'existing-test-not-run'
            $reason = if ($selected) { 'Existing test has no valid evidence at this head; request a run.' } else { 'Existing test has no valid evidence and no eligible runner.' }
        } else {
            $status = 'runner-command-not-run'
            $reason = 'The router cannot validate this command evidence; a reviewer must check it against the pool evidence policy.'
        }
        [pscustomobject][ordered]@{ id = $command.id; kind = $command.kind; status = $status; reason = $reason }
    }
    $missing = @(if ($scenarios.ContainsKey($id)) { $scenarios[$id] })
    foreach ($text in $missing) { $blockedReasons += "missing-regression-scenario: $text" }
    $runnerWork = @($commands | Where-Object { $_.status -in @('existing-test-not-run', 'runner-command-not-run') })
    $state = if ($missing.Count) { 'author-follow-up' }
        elseif ($runnerWork.Count -and $selected) { 'ready-to-request' }
        elseif ($runnerWork.Count) { 'blocked' }
        elseif (@($commands | Where-Object { $_.status -eq 'manual-required' }).Count) { 'manual-required' }
        else { 'execution-evidence-recorded' }
    $request = $null
    if ($selected -and $runnerWork.Count) {
        $request = [pscustomobject][ordered]@{
            poolId = $id
            headSha = $HeadSha
            reuseKey = "$id@$HeadSha"
            runnerId = $selected.runnerId
            runsOn = $selected.runsOn
            commands = @($runnerWork | ForEach-Object { $_.id })
            authorization = 'explicit-maintainer-approval-required-before-dispatch'
        }
    }
    [pscustomobject][ordered]@{
        poolId = $id
        state = $state
        eligibleRunners = @($eligible | ForEach-Object { $_.runnerId })
        ineligibleRunners = @($eligibility | Where-Object { -not $_.eligible } | ForEach-Object {
            [pscustomobject][ordered]@{ runnerId = $_.runnerId; reasons = $_.reasons }
        })
        commands = @($commands)
        missingRegressionScenarios = $missing
        blockedReasons = $blockedReasons
        request = $request
        doesNotProve = @($pool.selection.doesNotProve)
        completePoolProof = $false
    }
}

[pscustomobject][ordered]@{
    schemaVersion = 1
    headSha = $HeadSha
    pools = @($reports)
    rejectedEvidence = $rejectedEvidence
    boundary = 'Read-only routing report. Labels and unverified claims are not capabilities. Dispatch, skipped, stale, or unrelated results are not proof. No run is dispatched or authorized, and no pool is complete proof.'
} | ConvertTo-Json -Depth 8
