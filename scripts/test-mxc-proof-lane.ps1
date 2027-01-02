[CmdletBinding()]
param([string]$RepoRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }

$resolve = Join-Path $RepoRoot 'scripts\Resolve-MxcProofRequest.ps1'
$newEvidence = Join-Path $RepoRoot 'scripts\New-MxcProofEvidence.ps1'
$confirm = Join-Path $RepoRoot 'scripts\Confirm-MxcProofEvidence.ps1'
$workflow = Get-Content -LiteralPath (Join-Path $RepoRoot '.github\workflows\mxc-proof.yml') -Raw
$validateScript = Get-Content -LiteralPath (Join-Path $RepoRoot 'scripts\validate-mxc-e2e.ps1') -Raw
$pools = Get-Content -LiteralPath (Join-Path $RepoRoot '.github\proof-pools.json') -Raw | ConvertFrom-Json
$root = Join-Path ([System.IO.Path]::GetTempPath()) ('mxc-proof-lane-' + [guid]::NewGuid().ToString('N'))
$checks = 0

$repo = 'openclaw/openclaw-windows-node'
$sha = 'a' * 40
$proofNames = @(
    'MirroredWslSafeGatewayPort_IsListeningAndRecorded',
    'RealGateway_SystemRun_ExecutesThroughWindowsNodeMxcSandbox',
    'RealGateway_SystemRun_BlocksWritesToTrayDataDirectoryInMxcSandbox'
)

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $Reason) { throw "Unexpected rejection (wanted $Reason): $($_.Exception.Message)" }
        $script:checks++
        return
    }
    throw "Expected rejection: $Reason"
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}

function New-PullRequest([string]$State = 'open', [string]$Head = $sha, [string]$HeadRepo = $repo, [int]$Number = 42) {
    $headRepoJson = if ($HeadRepo) { @{ full_name = $HeadRepo } } else { $null }
    @{ number = $Number; state = $State; user = @{ login = 'author' }; base = @{ repo = @{ full_name = $repo } }; head = @{ sha = $Head; repo = $headRepoJson } } |
        ConvertTo-Json -Depth 5
}

function New-Review([string]$Login, [string]$State, [string]$Commit = $sha) {
    @{ user = @{ login = $Login }; state = $State; commit_id = $Commit }
}

$defaultReviews = @(New-Review 'reviewer' 'APPROVED')
$defaultRoles = @{ reviewer = 'maintain'; author = 'maintain'; writer = 'write' }

function Invoke-Resolve([string]$Pr = (New-PullRequest), [string]$Role = 'maintain', [string]$HeadSha = $sha, [string]$Runner = 'rtx-isv-n1x-3', [string]$Number = '42',
    [object[]]$Reviews = $defaultReviews) {
    $roles = $defaultRoles.Clone()
    $roles['maintainer'] = $Role
    & $resolve -Repository $repo -PrNumber $Number -HeadSha $HeadSha -Runner $Runner -Actor 'maintainer' `
        -PullRequestJson $Pr -ReviewsJson (ConvertTo-Json -InputObject @($Reviews) -Depth 5) -RoleJson ($roles | ConvertTo-Json)
}

function Write-MxcTrx([string]$Directory, [string[]]$Outcomes, [string]$Extra = '') {
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    $results = ''
    for ($i = 0; $i -lt $proofNames.Count; $i++) {
        $results += "<UnitTestResult testName='OpenClaw.E2ETests.Setup.X.$($proofNames[$i])' outcome='$($Outcomes[$i])' computerName='BUILDHOST01'><Output><StdOut>$Extra</StdOut></Output></UnitTestResult>"
    }
    $passed = @($Outcomes | Where-Object { $_ -eq 'Passed' }).Count
    $text = "<TestRun runUser='CORP\runneruser' xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>$results</Results><ResultSummary outcome='Completed'><Counters total='3' executed='3' passed='$passed' failed='0' /></ResultSummary></TestRun>"
    Set-Content -LiteralPath (Join-Path $Directory 'OpenClaw.E2ETests.Mxc.trx') -Value $text -Encoding UTF8
}

function New-Evidence([string]$Name, [string[]]$Outcomes, [int]$ExitCode = 0, [string]$Extra = '', [string]$Log = 'ok') {
    $results = Join-Path $root "$Name-results"
    $out = Join-Path $root "$Name-evidence"
    Write-MxcTrx $results $Outcomes $Extra
    $consoleLog = Join-Path $root "$Name-validate.log"
    Set-Content -LiteralPath $consoleLog -Value $Log -Encoding UTF8
    & $newEvidence -ResultsDirectory $results -ConsoleLogPath $consoleLog -OutputDirectory $out -PrNumber '42' -HeadSha $sha -RunId '100' -RunAttempt '1' `
        -Runner 'rtx-isv-n1x-3' -ValidationExitCode $ExitCode `
        -SensitiveValue @('runneruser', 'CORP', 'BUILDHOST01', 'C:\Users\runneruser', 'D:\a\_work\openclaw') | Out-Null
    $out
}

function Invoke-Confirm([string]$Evidence, [string]$HeadSha = $sha, [string]$Attempt = '1') {
    & $confirm -EvidenceDirectory $Evidence -PrNumber '42' -HeadSha $HeadSha -RunId '100' -RunAttempt $Attempt
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    $resolved = Invoke-Resolve -HeadSha $sha.ToUpperInvariant()
    Assert-True ($resolved.head_sha -eq $sha -and $resolved.architecture -eq 'arm64' -and $resolved.hardware -eq 'rtx-isv-n1x-3') 'Resolve did not bind the reviewed head and runner.'
    $azure = Invoke-Resolve -Runner 'azure-mxc-1'
    Assert-True ($azure.architecture -eq 'x64' -and $azure.hardware -eq 'azure') 'Azure MXC host routed to the wrong labels.'
    Assert-Rejected { Invoke-Resolve -HeadSha 'abc123' } 'full reviewed commit SHA'
    Assert-Rejected { Invoke-Resolve -Number '0' } 'positive integer'
    Assert-Rejected { Invoke-Resolve -Runner 'ubuntu-latest' } 'not a known windows-wsl-mxc host'
    Assert-Rejected { Invoke-Resolve -Role 'triage' } 'needs a maintainer'
    Assert-Rejected { Invoke-Resolve -Role 'write' } 'needs a maintainer'
    Assert-True ((Invoke-Resolve -Role 'admin').approved_by -eq 'reviewer') 'Maintainer approval was not recorded.'
    Assert-Rejected { Invoke-Resolve -Reviews @() } 'no current maintainer approval'
    Assert-Rejected { Invoke-Resolve -Reviews @(New-Review 'reviewer' 'APPROVED' ('b' * 40)) } 'no current maintainer approval'
    Assert-Rejected { Invoke-Resolve -Reviews @(New-Review 'author' 'APPROVED') } 'no current maintainer approval'
    Assert-Rejected { Invoke-Resolve -Reviews @(New-Review 'writer' 'APPROVED') } 'no current maintainer approval'
    Assert-Rejected { Invoke-Resolve -Reviews @(New-Review 'stranger' 'APPROVED') } 'no current maintainer approval'
    Assert-Rejected { Invoke-Resolve -Reviews @((New-Review 'reviewer' 'APPROVED'), (New-Review 'reviewer' 'DISMISSED')) } 'no current maintainer approval'
    Assert-Rejected { Invoke-Resolve -Reviews @((New-Review 'reviewer' 'APPROVED'), (New-Review 'reviewer' 'CHANGES_REQUESTED')) } 'requested changes'
    Assert-Rejected { Invoke-Resolve -Reviews @((New-Review 'reviewer' 'APPROVED'), (New-Review 'maintainer' 'CHANGES_REQUESTED' ('b' * 40))) } 'requested changes'
    Assert-True ((Invoke-Resolve -Reviews @((New-Review 'reviewer' 'APPROVED'), (New-Review 'reviewer' 'COMMENTED' ('b' * 40)), (New-Review 'writer' 'CHANGES_REQUESTED'))).approved_by -eq 'reviewer') 'Comments or non-maintainer change requests must not revoke maintainer approval.'
    Assert-Rejected { Invoke-Resolve -Pr (New-PullRequest -Head ('b' * 40)) } 'not the reviewed'
    Assert-Rejected { Invoke-Resolve -Pr (New-PullRequest -State 'closed') } 'not open'
    Assert-Rejected { Invoke-Resolve -Pr (New-PullRequest -HeadRepo 'someone/fork') } 'fork'
    Assert-Rejected { Invoke-Resolve -Pr (New-PullRequest -HeadRepo '') } 'fork'
    Assert-Rejected { Invoke-Resolve -Pr (New-PullRequest -Number 7) } 'different pull request'

    $secretLog = "user C:\Users\runneruser\AppData\Local\Temp\x on BUILDHOST01 /home/wsluser/.openclaw OPENCLAW_GATEWAY_TOKEN=s3cr3t-value Authorization: Bearer abc.def `"deviceToken`":`"tok123`" password: `"two words`" D:/a/_work/openclaw/pr"
    $good = New-Evidence 'good' @('Passed', 'Passed', 'Passed') -Extra 'gatewayToken=hidden-xml /home/wsluser/x' -Log $secretLog
    $summary = Get-Content -LiteralPath (Join-Path $good 'mxc-proof-summary.json') -Raw | ConvertFrom-Json
    Assert-True ($summary.proofComplete -and $summary.headSha -eq $sha -and $summary.run.id -eq '100' -and $summary.allowSkip -eq $false) 'Complete evidence was not summarized.'
    Assert-True (@($summary.proofs | Where-Object outcome -eq 'Passed').Count -eq 3) 'Proof outcomes were not recorded.'
    $published = (Get-ChildItem -LiteralPath $good -File | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw }) -join "`n"
    foreach ($leak in @('runneruser', 'BUILDHOST01', 'CORP\', 'wsluser', 's3cr3t-value', 'abc.def', 'tok123', 'two words', 'hidden-xml', '_work/openclaw')) {
        Assert-True ($published.IndexOf($leak, [StringComparison]::OrdinalIgnoreCase) -lt 0) "Published evidence leaked '$leak'."
    }
    [void][xml](Get-Content -LiteralPath (Join-Path $good 'OpenClaw.E2ETests.Mxc.trx') -Raw)
    Assert-True (@(Get-ChildItem -LiteralPath $good -File).Count -eq 3) 'Evidence directory must contain only summary, redacted TRX and redacted log.'
    Invoke-Confirm $good
    $checks++

    Assert-Rejected { Invoke-Confirm $good -HeadSha ('c' * 40) } 'does not match'
    Assert-Rejected { Invoke-Confirm $good -Attempt '2' } 'another run or attempt'
    Add-Content -LiteralPath (Join-Path $good 'validate-mxc-e2e.console.log') -Value 'tampered'
    Assert-Rejected { Invoke-Confirm $good } 'recorded hash'
    Assert-Rejected { New-Evidence 'good' @('Passed', 'Passed', 'Passed') } 'new or empty'

    $extra = New-Evidence 'extra' @('Passed', 'Passed', 'Passed')
    Set-Content -LiteralPath (Join-Path $extra 'raw.trx') -Value 'raw'
    Assert-Rejected { Invoke-Confirm $extra } 'exactly'

    $forged = New-Evidence 'forged' @('Passed', 'NotExecuted', 'Passed')
    $forgedSummaryPath = Join-Path $forged 'mxc-proof-summary.json'
    $forgedSummary = Get-Content -LiteralPath $forgedSummaryPath -Raw | ConvertFrom-Json
    foreach ($proof in $forgedSummary.proofs) { $proof.outcome = 'Passed' }
    $forgedSummary.proofComplete = $true
    $forgedSummary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $forgedSummaryPath -Encoding UTF8
    Assert-Rejected { Invoke-Confirm $forged } 'TRX reports .* as NotExecuted'

    $badTrx = Join-Path $root 'bad-results'
    New-Item -ItemType Directory -Path $badTrx | Out-Null
    Set-Content -LiteralPath (Join-Path $badTrx 'OpenClaw.E2ETests.Mxc.trx') -Value '<TestRun user=C:\Users\runneruser'
    $badError = ''
    try {
        & $newEvidence -ResultsDirectory $badTrx -ConsoleLogPath (Join-Path $root 'none.log') -OutputDirectory (Join-Path $root 'bad-out') `
            -PrNumber '42' -HeadSha $sha -RunId '100' -RunAttempt '1' -Runner 'rtx-isv-n1x-3' -ValidationExitCode 1 | Out-Null
    } catch { $badError = $_.Exception.Message }
    Assert-True ($badError -eq 'The MXC TRX is not valid XML.') 'Malformed TRX errors must not echo input.'

    $skipped = New-Evidence 'skipped' @('Passed', 'NotExecuted', 'Passed')
    Assert-True (-not (Get-Content -LiteralPath (Join-Path $skipped 'mxc-proof-summary.json') -Raw | ConvertFrom-Json).proofComplete) 'A skipped proof was summarized as complete.'
    Assert-Rejected { Invoke-Confirm $skipped } 'NotExecuted'
    $failedExit = New-Evidence 'exit' @('Passed', 'Passed', 'Passed') -ExitCode 1
    Assert-Rejected { Invoke-Confirm $failedExit } 'exited 1'

    $missingOut = Join-Path $root 'missing-evidence'
    & $newEvidence -ResultsDirectory (Join-Path $root 'no-results') -ConsoleLogPath (Join-Path $root 'none.log') -OutputDirectory $missingOut -PrNumber '42' -HeadSha $sha `
        -RunId '100' -RunAttempt '1' -Runner 'rtx-isv-n1x-3' -ValidationExitCode 1 | Out-Null
    Assert-Rejected { Invoke-Confirm $missingOut } 'Missing'

    foreach ($proof in $proofNames) {
        Assert-True ($validateScript.Contains("`"$proof`"")) "validate-mxc-e2e.ps1 no longer requires $proof."
    }
    $pool = @($pools.pools | Where-Object id -eq 'windows-wsl-mxc')[0]
    Assert-True ($pool.authoritativeCommands[0].id -eq 'run-mxc-e2e' -and $pool.authoritativeCommands[0].command -eq '.\scripts\validate-mxc-e2e.ps1') 'The windows-wsl-mxc canonical command changed.'

    Assert-True ($workflow -match '(?m)^on:\r?\n  workflow_dispatch:' -and $workflow -notmatch '(?m)^  (pull_request|pull_request_target|push|schedule|workflow_run):') 'MXC proof must be dispatch-only.'
    Assert-True ($workflow -notmatch 'secrets\.') 'MXC proof must not reference secrets.'
    Assert-True ($workflow -notmatch 'AllowSkip') 'MXC proof must not allow skips.'
    Assert-True ($workflow -match '(?m)^            \./scripts/validate-mxc-e2e\.ps1 \*> \$log\r?$') 'MXC proof must run the canonical command unmodified with private output.'
    Assert-True ($workflow -match "github\.ref == 'refs/heads/main'") 'MXC proof must be dispatched from main.'
    Assert-True ($workflow.IndexOf('Recheck live PR head before running PR code') -ge 0 -and $workflow.IndexOf('Recheck live PR head before running PR code') -lt $workflow.IndexOf('Check out reviewed PR head')) 'The host must recheck the live head before checking out PR code.'
    Assert-True ($workflow -match "if: always\(\) && steps\.redact\.outcome == 'success'\r?\n\s+uses: actions/upload-artifact") 'Upload must require successful redaction.'
    Assert-True ([regex]::Matches($workflow, 'persist-credentials: false').Count -eq [regex]::Matches($workflow, 'actions/checkout@').Count) 'Every checkout must drop credentials.'
    Assert-True ($workflow -match "runs-on: \[openclaw-managed, windows, '\$\{\{ needs\.authorize\.outputs\.architecture \}\}', '\$\{\{ needs\.authorize\.outputs\.hardware \}\}'\]") 'Proof must route through the authorized runner labels.'
    Assert-True ($workflow -match 'ref: \$\{\{ needs\.authorize\.outputs\.head_sha \}\}') 'Proof must check out the authorized head SHA.'
    Assert-True ($workflow -notmatch 'path: pr/TestResults' -and [regex]::Matches($workflow, '\$\{\{ runner\.temp \}\}/mxc-proof-evidence-\$\{\{ github\.run_id \}\}-\$\{\{ github\.run_attempt \}\}/(mxc-proof-summary\.json|OpenClaw\.E2ETests\.Mxc\.trx|validate-mxc-e2e\.console\.log)').Count -eq 3) 'Only the three redacted evidence files may be uploaded.'
    Assert-True ($workflow -match './trusted/scripts/New-MxcProofEvidence\.ps1') 'Evidence must be produced by trusted tooling.'
    Assert-True ($workflow -notmatch 'inputs\.(pr_number|head_sha)[^\r\n]*\r?\n[^\r\n]*run:' -and $workflow -notmatch 'run:[^\r\n]*\$\{\{\s*inputs\.') 'Dispatch inputs must reach scripts through env only.'
    Assert-True ($workflow -match 'Reject a head that moved or lost maintainer approval during the proof') 'Verdict must recheck the PR head and approval.'
    Assert-True ($workflow -notmatch '-(PullRequestJson|ReviewsJson|RoleJson)\b') 'The workflow must read approval and PR state from GitHub, not injected JSON.'
    Assert-True ([regex]::Matches($workflow, 'Resolve-MxcProofRequest\.ps1\r?\n\s+-Repository ').Count -eq 3) 'Authorize, pre-checkout and verdict must all re-verify approval of the head.'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host "MXC proof lane checks passed ($checks)."
