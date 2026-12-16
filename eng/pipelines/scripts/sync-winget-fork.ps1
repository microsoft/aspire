# Verifies that wingetcreate can branch from upstream without a stale fork.
$ErrorActionPreference = 'Stop'

$token = $env:WINGET_CREATE_GITHUB_TOKEN
if ([string]::IsNullOrWhiteSpace($token)) {
    throw 'WINGET_CREATE_GITHUB_TOKEN is not set or empty.'
}

$forkOwner = 'aspire-winget-bot'
$fork = "$forkOwner/winget-pkgs"
$upstream = 'microsoft/winget-pkgs'
$branch = 'master'
$comparePath = "/repos/$upstream/compare/$branch...${forkOwner}:${branch}?per_page=1"
$requestOptions = @{
    Authentication = 'Bearer'
    Token = ConvertTo-SecureString -String $token -AsPlainText -Force
    Headers = @{
        Accept = 'application/vnd.github+json'
        'X-GitHub-Api-Version' = '2022-11-28'
    }
    MaximumRedirection = 0
    TimeoutSec = 30
    SkipHttpErrorCheck = $true
}

function Format-GitHubError([string]$Text) {
    # Keep GitHub's rejection reason without logging credentials or pipeline commands.
    $details = $Text.Replace($token, '***').Replace('##', '# #') -replace '\p{C}', ' '
    $details.Substring(0, [Math]::Min($details.Length, 500))
}

function Invoke-WinGetGitHubRequest($Method, $Path, $Body, $FailureContext) {
    $options = $requestOptions.Clone()
    if ($null -ne $Body) {
        $options.Body = $Body | ConvertTo-Json -Compress
        $options.ContentType = 'application/json'
    }

    try {
        $response = Invoke-WebRequest @options -Method $Method -Uri "https://api.github.com$Path"
    } catch [System.Net.Http.HttpRequestException], [System.OperationCanceledException] {
        $details = Format-GitHubError $_.Exception.Message
        if ($Method -eq 'Post') {
            throw "No response to GitHub $Method $Path. GitHub may already have updated the fork. Compare ${fork}:$branch with ${upstream}:$branch before retrying. Transport error: $details"
        }
        throw "No response to GitHub $Method $Path. Transport error: $details"
    }
    $status = [int]$response.StatusCode
    if ($status -ne 200) {
        $details = Format-GitHubError $response.Content
        throw "GitHub $Method $Path failed (HTTP $status). $FailureContext Response: $details"
    }

    $response.Content | ConvertFrom-Json
}

# wingetcreate derives the fork from the authenticated user, so verify the token
# before updating a fork it might not use.
$user = Invoke-WinGetGitHubRequest -Method Get -Path '/user' -FailureContext 'Check aspire-winget-bot-pat in Aspire-Secrets.'
if ($user.login -ne $forkOwner) {
    throw "aspire-winget-bot-pat must authenticate as $forkOwner; refusing to sync $fork."
}

function Get-WinGetForkComparison {
    $comparison = Invoke-WinGetGitHubRequest -Method Get -Path $comparePath
    # GitHub compare returns behind_by and base_commit.sha for master...aspire-winget-bot:master.
    if ($comparison.behind_by -isnot [long] -or $comparison.behind_by -lt 0 -or $comparison.base_commit.sha -notmatch '^[0-9a-f]{40}$') {
        throw "GitHub did not return a valid comparison for ${fork}:$branch against ${upstream}:$branch."
    }

    $comparison
}

$comparison = Get-WinGetForkComparison
if ($comparison.behind_by -gt 0) {
    Write-Host "${fork}:$branch is $($comparison.behind_by) commit(s) behind ${upstream}:$branch at $($comparison.base_commit.sha)."
    $recovery = "Sync ${fork}:$branch using GitHub's Sync fork, then retry. For a permissions error, check fork write access for aspire-winget-bot-pat in Aspire-Secrets. If GitHub blocks workflow file updates, a classic PAT needs the workflow scope; a fine-grained PAT needs Workflows: Read and write on $fork. If the fork has conflicts, resolve them with the fork owner instead of force-resetting it."
    # Same non-forcing operation wingetcreate uses; doing it here preserves GitHub's response.
    # https://docs.github.com/en/rest/branches/branches#sync-a-fork-branch-with-the-upstream-repository
    $null = Invoke-WinGetGitHubRequest -Method Post -Path "/repos/$fork/merge-upstream" -Body @{ branch = $branch } -FailureContext $recovery
    $comparison = Get-WinGetForkComparison
    if ($comparison.behind_by -gt 0) {
        throw "${fork}:$branch is still $($comparison.behind_by) commit(s) behind ${upstream}:$branch after syncing. $recovery"
    }
}

# Being ahead is fine: wingetcreate creates its PR branch from upstream master,
# not from the fork's default branch.
Write-Host "${fork}:$branch contains upstream commit $($comparison.base_commit.sha)."
