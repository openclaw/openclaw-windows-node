<#
.SYNOPSIS
    Produces redacted windows-wsl-mxc proof evidence from a validate-mxc-e2e.ps1 run.

.DESCRIPTION
    Runs on the managed Windows host after the canonical
    `.\scripts\validate-mxc-e2e.ps1` command. ConsoleLogPath is the privately
    captured output of that command. Only the redacted TRX, the redacted console
    log and mxc-proof-summary.json are written to OutputDirectory, which must be
    new or empty. The summary binds the run, attempt, PR and exact head SHA to
    the three named proof outcomes.

    Redaction replaces the supplied host values (user, machine, profile and
    temporary paths), Windows profile and WSL home user names, and token-like
    key/value pairs. Errors never echo input text. It never reads Gateway or
    tray state files.

.EXAMPLE
    ./trusted/scripts/New-MxcProofEvidence.ps1 -ResultsDirectory pr\TestResults\MxcE2E `
        -ConsoleLogPath $env:RUNNER_TEMP\mxc-private\validate.log `
        -OutputDirectory $env:RUNNER_TEMP\mxc-evidence -PrNumber 123 -HeadSha <sha> `
        -RunId $env:GITHUB_RUN_ID -RunAttempt $env:GITHUB_RUN_ATTEMPT -Runner rtx-isv-n1x-3 `
        -ValidationExitCode 0 -SensitiveValue $env:USERNAME, $env:COMPUTERNAME
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [Parameter(Mandatory)][string]$ConsoleLogPath,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$PrNumber,
    [Parameter(Mandatory)][string]$HeadSha,
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$RunAttempt,
    [Parameter(Mandatory)][string]$Runner,
    [Parameter(Mandatory)][int]$ValidationExitCode,
    [string[]]$SensitiveValue = @(),
    [string]$Architecture,
    [string]$WindowsVersion,
    [string]$WslVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$expectedProofs = @(
    "MirroredWslSafeGatewayPort_IsListeningAndRecorded",
    "RealGateway_SystemRun_ExecutesThroughWindowsNodeMxcSandbox",
    "RealGateway_SystemRun_BlocksWritesToTrayDataDirectoryInMxcSandbox"
)
$trxName = "OpenClaw.E2ETests.Mxc.trx"
$logName = "validate-mxc-e2e.console.log"

function Get-SensitiveVariants([string[]]$Values) {
    $variants = New-Object System.Collections.Generic.List[string]
    foreach ($value in $Values) {
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        $trimmed = $value.Trim().TrimEnd('\', '/')
        if ($trimmed.Length -lt 2) { continue }
        foreach ($candidate in @($trimmed, $trimmed.Replace('\', '/'), $trimmed.Replace('\', '\\'))) {
            if (-not $variants.Contains($candidate)) { $variants.Add($candidate) }
        }
    }
    @($variants | Sort-Object Length -Descending)
}

function Protect-MxcProofText {
    param(
        [AllowEmptyString()][Parameter(Mandatory)][string]$Text,
        [string[]]$Values = @()
    )

    $options = [System.Text.RegularExpressions.RegexOptions]::IgnoreCase
    foreach ($value in (Get-SensitiveVariants $Values)) {
        $pattern = "(?<![A-Za-z0-9])" + [regex]::Escape($value) + "(?![A-Za-z0-9])"
        $Text = [regex]::Replace($Text, $pattern, "[REDACTED]", $options)
    }

    $Text = [regex]::Replace($Text, '(?i)([A-Z]:(?:\\{1,2}|/)Users(?:\\{1,2}|/))[^\\/\s"''<>&;]+', '${1}[USER]')
    $Text = [regex]::Replace($Text, '(?i)(/mnt/[a-z]/Users/)[^/\s"''<>&;]+', '${1}[USER]')
    $Text = [regex]::Replace($Text, '(/home/)[^/\s"''<>&;]+', '${1}[WSL-USER]')
    $Text = [regex]::Replace($Text, '(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]+', '${1}[REDACTED]')
    $key = '(?i)((?:&quot;|["''])?[A-Za-z_-]*(?:token|secret|password|setup_?code|api_?key|private_?key)(?:&quot;|["''])?\s*[:=]\s*)'
    $Text = [regex]::Replace($Text, $key + '&quot;.*?&quot;', '${1}&quot;[REDACTED]&quot;')
    $Text = [regex]::Replace($Text, $key + '"[^"\r\n]*"', '${1}"[REDACTED]"')
    $Text = [regex]::Replace($Text, $key + "'[^'\r\n]*'", '${1}''[REDACTED]''')
    $Text = [regex]::Replace($Text, $key + '(?![''"]|&quot;)[^\s,;}&<]+', '${1}[REDACTED]')
    $Text
}

function Get-FileSha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

if ($HeadSha -notmatch '^(?:[0-9a-f]{40}|[0-9a-f]{64})$') {
    throw "HeadSha must be a full lowercase commit SHA."
}

if ((Test-Path -LiteralPath $OutputDirectory) -and @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -gt 0) {
    throw "OutputDirectory must be new or empty."
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$artifacts = New-Object System.Collections.Generic.List[object]
$proofs = New-Object System.Collections.Generic.List[object]
$counts = [ordered]@{ total = 0; executed = 0; passed = 0; failed = 0; notExecuted = 0 }

$trxPath = Join-Path $ResultsDirectory $trxName
$rawTrx = $null
if (Test-Path -LiteralPath $trxPath) {
    $rawText = Get-Content -LiteralPath $trxPath -Raw
    try { $rawTrx = [xml]$rawText } catch { throw "The MXC TRX is not valid XML." }
    $redactedTrx = Protect-MxcProofText -Text $rawText -Values $SensitiveValue
    try { [void][xml]$redactedTrx } catch { throw "Redacted TRX is not valid XML." }
    $outTrx = Join-Path $OutputDirectory $trxName
    Set-Content -LiteralPath $outTrx -Value $redactedTrx -Encoding utf8 -NoNewline
    $artifacts.Add([ordered]@{ name = $trxName; sha256 = Get-FileSha256 $outTrx })
}

if (Test-Path -LiteralPath $ConsoleLogPath) {
    $redactedLog = Protect-MxcProofText -Text ([string](Get-Content -LiteralPath $ConsoleLogPath -Raw)) -Values $SensitiveValue
    $outLog = Join-Path $OutputDirectory $logName
    Set-Content -LiteralPath $outLog -Value $redactedLog -Encoding utf8 -NoNewline
    $artifacts.Add([ordered]@{ name = $logName; sha256 = Get-FileSha256 $outLog })
}

$results = @()
if ($null -ne $rawTrx) {
    $results = @($rawTrx.SelectNodes("//*[local-name()='UnitTestResult']"))
    $counters = $rawTrx.SelectSingleNode("//*[local-name()='ResultSummary']/*[local-name()='Counters']")
    if ($null -ne $counters) {
        foreach ($key in @("total", "executed", "passed", "failed")) {
            $counts[$key] = [int]$counters.GetAttribute($key)
        }
    }
    $counts.notExecuted = @($results | Where-Object { $_.GetAttribute("outcome") -in @("NotExecuted", "Skipped") }).Count
}

foreach ($proof in $expectedProofs) {
    $result = @($results | Where-Object { $_.GetAttribute("testName") -like "*$proof*" }) | Select-Object -First 1
    $outcome = if ($null -eq $result) { "Missing" } else { $result.GetAttribute("outcome") }
    $proofs.Add([ordered]@{ name = $proof; outcome = $outcome })
}

$complete = $ValidationExitCode -eq 0 -and @($proofs | Where-Object { $_.outcome -ne "Passed" }).Count -eq 0
$hostInfo = [ordered]@{
    architecture   = $Architecture
    windowsVersion = if ($WindowsVersion) { Protect-MxcProofText -Text $WindowsVersion -Values $SensitiveValue } else { $null }
    wslVersion     = if ($WslVersion) { Protect-MxcProofText -Text $WslVersion -Values $SensitiveValue } else { $null }
}
$summary = [ordered]@{
    schemaVersion      = 1
    poolId             = "windows-wsl-mxc"
    commandId          = "windows-wsl-mxc/run-mxc-e2e"
    command            = ".\scripts\validate-mxc-e2e.ps1"
    allowSkip          = $false
    pullRequest        = [int]$PrNumber
    headSha            = $HeadSha
    run                = [ordered]@{ id = $RunId; attempt = $RunAttempt }
    runner             = $Runner
    host               = $hostInfo
    validationExitCode = $ValidationExitCode
    counts             = $counts
    proofs             = $proofs
    proofComplete      = $complete
    artifacts          = $artifacts
}
$summaryPath = Join-Path $OutputDirectory "mxc-proof-summary.json"
$summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $summaryPath -Encoding utf8
[pscustomobject]$summary
