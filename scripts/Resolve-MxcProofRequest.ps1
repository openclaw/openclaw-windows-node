<#
.SYNOPSIS
    Authorizes a windows-wsl-mxc CI proof request for one exact reviewed PR head.

.DESCRIPTION
    Used by .github/workflows/mxc-proof.yml on a GitHub-hosted runner before any
    pull request code reaches a managed Windows host. The request is rejected
    unless the dispatching actor has maintain or admin permission, the PR is
    open against this repository, its current head is exactly the reviewed SHA,
    the head branch lives in this repository, and the runner is a known
    windows-wsl-mxc host.

    Maintainer approval is verified, not assumed from the SHA input: a reviewer
    other than the PR author with maintain or admin permission must have an
    APPROVED review submitted on exactly that head commit as their latest
    review state. Any maintainer whose latest review requests changes blocks
    the request. A push, dismissal or later change request invalidates it.

    Fork heads stay unavailable: no disposable, isolated, secret-free runner
    class has been verified for them, and managed hosts are persistent.

    Pull request, review and role JSON can be injected for tests; otherwise the
    script reads them from the GitHub REST API with GH_TOKEN, without needing
    the gh CLI on managed hosts.

.EXAMPLE
    ./scripts/Resolve-MxcProofRequest.ps1 -Repository openclaw/openclaw-windows-node `
        -PrNumber 123 -HeadSha <40-hex> -Runner rtx-isv-n1x-3 -Actor octocat `
        -GitHubOutput $env:GITHUB_OUTPUT
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$PrNumber,
    [Parameter(Mandatory)][string]$HeadSha,
    [Parameter(Mandatory)][string]$Runner,
    [Parameter(Mandatory)][string]$Actor,
    [string]$PullRequestJson,
    [string]$ReviewsJson,
    [string]$RoleJson,
    [string]$GitHubOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$mxcRunners = [ordered]@{
    "rtx-isv-n1x-3" = @{ Architecture = "arm64"; Hardware = "rtx-isv-n1x-3" }
    "rtx-isv-n1x-6" = @{ Architecture = "arm64"; Hardware = "rtx-isv-n1x-6" }
    "rtx-isv-n1x-2" = @{ Architecture = "arm64"; Hardware = "rtx-isv-n1x-2" }
    "azure-mxc-1"   = @{ Architecture = "x64"; Hardware = "azure" }
}
$maintainerRoles = @("admin", "maintain")
$loginPattern = '^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})(?:\[bot\])?$'

function Invoke-GitHubApi([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN)) {
        throw "GH_TOKEN is required to read the pull request."
    }
    $apiUrl = if ($env:GITHUB_API_URL) { $env:GITHUB_API_URL } else { "https://api.github.com" }
    $headers = @{
        Authorization          = "Bearer $env:GH_TOKEN"
        Accept                 = "application/vnd.github+json"
        "X-GitHub-Api-Version" = "2022-11-28"
    }
    try {
        (Invoke-WebRequest -UseBasicParsing -Uri "$apiUrl/$Path" -Headers $headers).Content
    } catch {
        throw "GitHub API request failed: $Path"
    }
}

function Get-JsonValue($Object, [string[]]$Path) {
    $value = $Object
    foreach ($segment in $Path) {
        if ($null -eq $value -or -not ($value.PSObject.Properties.Name -contains $segment)) {
            return $null
        }
        $value = $value.$segment
    }
    $value
}

$injectedRoles = $null
if (-not [string]::IsNullOrWhiteSpace($RoleJson)) {
    $injectedRoles = $RoleJson | ConvertFrom-Json
}

function Get-RepositoryRole([string]$Login) {
    if ($Login -notmatch $loginPattern) { return "" }
    if ($null -ne $injectedRoles) {
        return [string](Get-JsonValue $injectedRoles @($Login))
    }
    try {
        [string](Get-JsonValue ((Invoke-GitHubApi "repos/$Repository/collaborators/$Login/permission") | ConvertFrom-Json) @("role_name"))
    } catch {
        ""
    }
}

function Get-PullRequestReviews {
    if (-not [string]::IsNullOrWhiteSpace($ReviewsJson)) {
        $injected = ConvertFrom-Json -InputObject $ReviewsJson
        return @($injected | Where-Object { $null -ne $_ })
    }
    $reviews = New-Object System.Collections.Generic.List[object]
    for ($page = 1; $page -le 30; $page++) {
        $parsed = ConvertFrom-Json -InputObject (Invoke-GitHubApi "repos/$Repository/pulls/$PrNumber/reviews?per_page=100&page=$page")
        $batch = @($parsed | Where-Object { $null -ne $_ })
        foreach ($review in $batch) { $reviews.Add($review) }
        if ($batch.Count -lt 100) { return $reviews.ToArray() }
    }
    throw "Pull request #$PrNumber has too many reviews to verify approval."
}

if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Repository must be owner/name."
}
if ($PrNumber -notmatch '^[1-9][0-9]{0,9}$') {
    throw "pr_number must be a positive integer."
}
if ($HeadSha -notmatch '^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$') {
    throw "head_sha must be the full reviewed commit SHA."
}
$headSha = $HeadSha.ToLowerInvariant()
if (-not $mxcRunners.Contains($Runner)) {
    throw "Runner '$Runner' is not a known windows-wsl-mxc host. Known hosts: $($mxcRunners.Keys -join ', ')."
}
if ($Actor -notmatch $loginPattern) {
    throw "Actor is not a valid GitHub login."
}

$role = Get-RepositoryRole $Actor
if ($role -notin $maintainerRoles) {
    throw "Actor '$Actor' has '$role' permission; MXC proof dispatch needs a maintainer (maintain or admin)."
}

if ([string]::IsNullOrWhiteSpace($PullRequestJson)) {
    $PullRequestJson = Invoke-GitHubApi "repos/$Repository/pulls/$PrNumber"
}
$pullRequest = $PullRequestJson | ConvertFrom-Json

if ([string](Get-JsonValue $pullRequest @("number")) -ne $PrNumber) {
    throw "GitHub returned a different pull request than #$PrNumber."
}
if ([string](Get-JsonValue $pullRequest @("state")) -ne "open") {
    throw "Pull request #$PrNumber is not open."
}
if ([string](Get-JsonValue $pullRequest @("base", "repo", "full_name")) -ne $Repository) {
    throw "Pull request #$PrNumber does not target $Repository."
}
$currentHead = ([string](Get-JsonValue $pullRequest @("head", "sha"))).ToLowerInvariant()
if ($currentHead -ne $headSha) {
    throw "Pull request #$PrNumber head is $currentHead, not the reviewed $headSha. Review the current head and dispatch again."
}
$headRepository = [string](Get-JsonValue $pullRequest @("head", "repo", "full_name"))
if ($headRepository -ne $Repository) {
    throw ("Pull request #$PrNumber comes from a fork or deleted repository. Fork heads need a verified " +
        "disposable, isolated runner without secrets or privileged credentials; managed hosts are persistent, " +
        "so this lane is unavailable for forks.")
}

$author = [string](Get-JsonValue $pullRequest @("user", "login"))
$latestReviews = [ordered]@{}
foreach ($review in @(Get-PullRequestReviews)) {
    $state = [string](Get-JsonValue $review @("state"))
    $login = [string](Get-JsonValue $review @("user", "login"))
    if ([string]::IsNullOrWhiteSpace($login) -or $state -notin @("APPROVED", "CHANGES_REQUESTED", "DISMISSED")) {
        continue
    }
    $latestReviews[$login.ToLowerInvariant()] = [pscustomobject]@{
        Login    = $login
        State    = $state
        CommitId = ([string](Get-JsonValue $review @("commit_id"))).ToLowerInvariant()
    }
}

$approvers = New-Object System.Collections.Generic.List[string]
foreach ($latest in $latestReviews.Values) {
    if ($latest.Login -ieq $author -or $latest.State -eq "DISMISSED") { continue }
    if ($latest.State -eq "APPROVED" -and $latest.CommitId -ne $headSha) { continue }
    if ((Get-RepositoryRole $latest.Login) -notin $maintainerRoles) { continue }
    if ($latest.State -eq "CHANGES_REQUESTED") {
        throw "Maintainer '$($latest.Login)' has requested changes on pull request #$PrNumber; MXC proof needs that resolved."
    }
    $approvers.Add($latest.Login)
}
if ($approvers.Count -eq 0) {
    throw ("Pull request #$PrNumber has no current maintainer approval on $headSha. A maintainer other than " +
        "the author must approve exactly this head before MXC proof can run.")
}

$runnerSpec = $mxcRunners[$Runner]
$result = [ordered]@{
    pr_number    = $PrNumber
    head_sha     = $headSha
    runner       = $Runner
    architecture = $runnerSpec.Architecture
    hardware     = $runnerSpec.Hardware
    approved_by  = ($approvers | Sort-Object) -join ","
}

if (-not [string]::IsNullOrWhiteSpace($GitHubOutput)) {
    foreach ($key in $result.Keys) {
        "$key=$($result[$key])" | Add-Content -LiteralPath $GitHubOutput -Encoding utf8
    }
}

[pscustomobject]$result
