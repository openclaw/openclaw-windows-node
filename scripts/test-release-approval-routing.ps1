$ErrorActionPreference = 'Stop'
$workflow = Get-Content (Join-Path $PSScriptRoot '../.github/workflows/ci.yml') -Raw
$selection = [regex]::Match($workflow, '(?m)^        \$signingApprovalRequired = .*')
if (-not $selection.Success) { throw 'Missing signing approval policy.' }
foreach ($case in @(
    @{ Version = '2026.12.20-alpha.2'; Prerelease = $true; Expected = $false },
    @{ Version = '2026.12.20-beta.1'; Prerelease = $true; Expected = $false },
    @{ Version = '2026.12.20'; Prerelease = $false; Expected = $true },
    @{ Version = '2026.12.20-1'; Prerelease = $false; Expected = $true },
    @{ Version = '2026.12.20-rc.1'; Prerelease = $true; Expected = $true }
)) {
    $actual = & {
        $semVer = $case.Version
        $isPrerelease = $case.Prerelease
        . ([scriptblock]::Create($selection.Value))
        $signingApprovalRequired
    }
    if ($actual -ne $case.Expected) { throw "Wrong signing approval policy for $($case.Version)." }
}
$gate = [regex]::Match($workflow, '(?ms)^  approve-stable-signing:.*?(?=^  sign-cleanup-host:)').Value
$signing = [regex]::Match($workflow, '(?ms)^  sign-cleanup-host:.*?(?=^  build-x64:)').Value
foreach ($token in @("needs.metadata.outputs.signingApprovalRequired == 'true'", 'environment: stable-signing-approval')) {
    if (-not $gate.Contains($token)) { throw "Missing stable signing gate: $token" }
}
foreach ($token in @('needs: [change-classification, metadata, approve-stable-signing]', "needs.approve-stable-signing.result == 'success'", "needs.metadata.outputs.signingApprovalRequired == 'false' && needs.approve-stable-signing.result == 'skipped'", 'environment: release-signing')) {
    if (-not $signing.Contains($token)) { throw "Signing lost approval dependency: $token" }
}
if ([regex]::Matches($workflow, '(?m)^    environment: release-signing\r?$').Count -ne 3) { throw 'Existing OIDC environments changed.' }
if (-not $workflow.Contains('name: stable-release')) { throw 'Stable final publication gate changed.' }
Write-Host 'Signing approval routing: five version cases and gate/credential handoff passed.'

foreach ($pair in @(@('prepare-release-assets', 'approve-stable-assets'), @('release', 'approve-stable-publication'))) {
    $stage = [regex]::Match($workflow, "(?ms)^  $($pair[0]):.*?(?=^  [a-z][a-z-]*:|\z)").Value
    if (-not $stage.Contains($pair[1]) -or -not $stage.Contains("needs.$($pair[1]).result == 'success'") -or
        -not $stage.Contains("needs.metadata.outputs.signingApprovalRequired == 'false' && needs.$($pair[1]).result == 'skipped'")) {
        throw "Stable approval was not retained for $($pair[0])."
    }
}
if ([regex]::Matches($workflow, '(?m)^    environment: stable-signing-approval\r?$').Count -ne 3) { throw 'Stable must retain all three approval points.' }
