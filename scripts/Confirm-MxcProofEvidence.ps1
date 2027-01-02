<#
.SYNOPSIS
    Confirms uploaded windows-wsl-mxc evidence is complete and bound to the requested run.

.DESCRIPTION
    Runs on a GitHub-hosted runner from the trusted workflow ref after the managed
    host uploads its redacted evidence. Fails unless mxc-proof-summary.json names
    the requested PR, exact head SHA, run and attempt, the canonical command ran
    without -AllowSkip and exited 0, all three named proofs passed in both the
    summary and the redacted TRX, the evidence is exactly the summary, TRX and
    console log, and every file matches its recorded SHA-256. Writes a Markdown
    verdict when StepSummary is supplied.

.EXAMPLE
    ./scripts/Confirm-MxcProofEvidence.ps1 -EvidenceDirectory evidence -PrNumber 123 `
        -HeadSha <sha> -RunId $env:GITHUB_RUN_ID -RunAttempt $env:GITHUB_RUN_ATTEMPT `
        -StepSummary $env:GITHUB_STEP_SUMMARY
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [Parameter(Mandatory)][string]$PrNumber,
    [Parameter(Mandatory)][string]$HeadSha,
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$RunAttempt,
    [string]$StepSummary
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$expectedProofs = @(
    "MirroredWslSafeGatewayPort_IsListeningAndRecorded",
    "RealGateway_SystemRun_ExecutesThroughWindowsNodeMxcSandbox",
    "RealGateway_SystemRun_BlocksWritesToTrayDataDirectoryInMxcSandbox"
)

$summaryPath = Join-Path $EvidenceDirectory "mxc-proof-summary.json"
if (-not (Test-Path -LiteralPath $summaryPath)) {
    throw "MXC proof summary is missing."
}
$summary = Get-Content -LiteralPath $summaryPath -Raw | ConvertFrom-Json

if ($StepSummary) {
    $lines = @(
        "### windows-wsl-mxc proof",
        "",
        "PR #$($summary.pullRequest) at ``$($summary.headSha)``, run $($summary.run.id) attempt $($summary.run.attempt), runner ``$($summary.runner)``.",
        "",
        "| Proof | Outcome |",
        "|---|---|"
    )
    foreach ($proof in @($summary.proofs)) { $lines += "| $($proof.name) | $($proof.outcome) |" }
    $lines += ""
    $lines += "Tests: total=$($summary.counts.total), passed=$($summary.counts.passed), failed=$($summary.counts.failed), notExecuted=$($summary.counts.notExecuted); exit code $($summary.validationExitCode)."
    $lines | Add-Content -LiteralPath $StepSummary -Encoding utf8
}

$errors = New-Object System.Collections.Generic.List[string]
if ($summary.poolId -ne "windows-wsl-mxc" -or $summary.commandId -ne "windows-wsl-mxc/run-mxc-e2e") { $errors.Add("Summary is not windows-wsl-mxc/run-mxc-e2e evidence.") }
if ($summary.allowSkip -ne $false) { $errors.Add("AllowSkip evidence is not merge proof.") }
if ([string]$summary.pullRequest -ne $PrNumber) { $errors.Add("Summary PR $($summary.pullRequest) does not match #$PrNumber.") }
if ($summary.headSha -ne $HeadSha.ToLowerInvariant()) { $errors.Add("Summary head $($summary.headSha) does not match $HeadSha.") }
if ([string]$summary.run.id -ne $RunId -or [string]$summary.run.attempt -ne $RunAttempt) { $errors.Add("Summary belongs to another run or attempt.") }
if ($summary.validationExitCode -ne 0) { $errors.Add("validate-mxc-e2e.ps1 exited $($summary.validationExitCode).") }

foreach ($name in $expectedProofs) {
    $proof = @($summary.proofs | Where-Object { $_.name -eq $name }) | Select-Object -First 1
    $outcome = if ($null -eq $proof) { "Missing" } else { $proof.outcome }
    if ($outcome -ne "Passed") { $errors.Add("Proof $name was $outcome.") }
}
if ($summary.proofComplete -ne $true) { $errors.Add("Summary does not claim complete proof.") }

foreach ($artifact in @($summary.artifacts)) {
    $path = Join-Path $EvidenceDirectory ([System.IO.Path]::GetFileName([string]$artifact.name))
    if (-not (Test-Path -LiteralPath $path)) {
        $errors.Add("Evidence file $($artifact.name) is missing.")
        continue
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $artifact.sha256) {
        $errors.Add("Evidence file $($artifact.name) does not match its recorded hash.")
    }
}
$expectedFiles = @("mxc-proof-summary.json", "OpenClaw.E2ETests.Mxc.trx", "validate-mxc-e2e.console.log")
$actualFiles = @(Get-ChildItem -LiteralPath $EvidenceDirectory -Recurse -Force | ForEach-Object { $_.Name } | Sort-Object)
if (($actualFiles -join "|") -ne (($expectedFiles | Sort-Object) -join "|")) {
    $errors.Add("Evidence must contain exactly: $($expectedFiles -join ', ').")
}

$trxPath = Join-Path $EvidenceDirectory "OpenClaw.E2ETests.Mxc.trx"
if (Test-Path -LiteralPath $trxPath) {
    $trx = $null
    try { $trx = [xml](Get-Content -LiteralPath $trxPath -Raw) } catch { $errors.Add("Redacted TRX is not valid XML.") }
    if ($null -ne $trx) {
        $results = @($trx.SelectNodes("//*[local-name()='UnitTestResult']"))
        foreach ($name in $expectedProofs) {
            $result = @($results | Where-Object { $_.GetAttribute("testName") -like "*$name*" }) | Select-Object -First 1
            $outcome = if ($null -eq $result) { "Missing" } else { $result.GetAttribute("outcome") }
            if ($outcome -ne "Passed") { $errors.Add("TRX reports $name as $outcome.") }
        }
    }
}

if ($errors.Count -gt 0) {
    throw [string]::Join("`n", $errors)
}
Write-Host "windows-wsl-mxc proof confirmed for PR #$PrNumber at $HeadSha."
