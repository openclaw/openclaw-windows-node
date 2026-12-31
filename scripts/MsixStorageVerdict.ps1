# MSIX storage verdict helpers for validate-msix-storage-paths.ps1.
# Reads engine JSON outcome/exitCode and cleanup fields from PSCustomObject
# or ordered dictionaries (the validator stores verdict and copied
# postconditions as [ordered] hashtables).
#
# Example:
#   . .\scripts\MsixStorageVerdict.ps1
#   Test-EngineUninstallSucceeded -EngineJson $json -ProcessExitCode 0
#   Get-MsixStorageUnconfirmedReason -Verdict "PathB-CleanRemove" -VerdictData $verdict -EngineResult $engine

function Get-MsixStorageProperty {
    param(
        $Object,
        [string]$Name
    )

    if ($null -eq $Object) {
        return $null
    }

    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) {
            return $Object[$Name]
        }

        return $null
    }

    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) {
        return $null
    }

    return $property.Value
}

function Test-EngineUninstallSucceeded {
    param(
        $EngineJson,
        [int]$ProcessExitCode
    )

    if ($null -eq $EngineJson -or $ProcessExitCode -ne 0) {
        return $false
    }

    $outcome = Get-MsixStorageProperty $EngineJson "outcome"
    $declaredExitText = Get-MsixStorageProperty $EngineJson "exitCode"
    if ($null -eq $outcome -or $null -eq $declaredExitText) {
        return $false
    }

    $declaredExit = 0
    if (-not [int]::TryParse([string]$declaredExitText, [ref]$declaredExit)) {
        return $false
    }

    return ([string]$outcome) -eq "Success" -and $declaredExit -eq 0
}

function Test-MsixStorageVerdictConfirmed {
    param(
        [string]$Verdict,
        $CrossCheckConsistent,
        $Postconditions
    )

    if ($Verdict -ne "PathA-OrphanRisk" -and $Verdict -ne "PathB-CleanRemove") {
        return $false
    }
    if ($CrossCheckConsistent -ne $true) {
        return $false
    }
    if ($null -eq $Postconditions) {
        return $false
    }

    $token = Get-MsixStorageProperty $Postconditions "device_token_cleared"
    $distro = Get-MsixStorageProperty $Postconditions "wsl_distro_absent"
    if ($null -eq $token -or $null -eq $distro) {
        return $false
    }

    return [bool]$token -and [bool]$distro
}

function Get-MsixStorageUnconfirmedReason {
    param(
        [string]$Verdict,
        $VerdictData,
        $EngineResult
    )

    if ($Verdict -ne "PathA-OrphanRisk" -and $Verdict -ne "PathB-CleanRemove") {
        return $null
    }

    $engineSucceeded = (Get-MsixStorageProperty $EngineResult "success") -eq $true
    if (-not $engineSucceeded) {
        return "The engine did not report outcome Success with exit code 0."
    }

    $postconditions = Get-MsixStorageProperty $EngineResult "postconditions"
    if ($null -eq $postconditions) {
        return "The installed engine did not report cleanup postconditions."
    }

    $consistent = (Get-MsixStorageProperty $VerdictData "cross_check_consistent") -eq $true
    if (-not (Test-MsixStorageVerdictConfirmed -Verdict $Verdict -CrossCheckConsistent $consistent -Postconditions $postconditions)) {
        if (-not $consistent) {
            return "The Path A or Path B cross check did not pass."
        }

        return "The engine reported that the device token or WSL distro was not cleared."
    }

    return $null
}
