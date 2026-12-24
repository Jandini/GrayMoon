#Requires -Version 7
<#
.SYNOPSIS
    Decides which Native AOT jobs of test.yml run. Pure decisions plus read-only Git queries.

.NOTES
    Dot-sourced by Get-AotCiPlan.ps1 (the workflow) and Test-AotCiPlan.ps1 (the checks).
    The unit-test job always runs; this decides libgit2-aot (LibGit2) and worker-aot with worker-aot-linux (Worker).

    The rule that keeps a skip safe: a successful Test run of a push or a manual run means the Native AOT
    inputs of that commit are proven, because its jobs either ran or were skipped against a commit that was
    proven before it. So the changed files are always taken against the nearest ancestor that has such a run,
    never against the commit before the push: that one may have failed its Native AOT jobs.
#>

# Files every Native AOT job depends on.
$script:AotBuildFilePatterns = @(
    '^\.github/workflows/test\.yml$'
    '^global\.json$'
    '^nuget\.config$'
    '^Directory\.Build\.props$'
    '^Directory\.Packages\.props$'
    '^Directory\.Build\.targets$'
)

# worker-aot and worker-aot-linux publish the Worker (with GitVersion) and run AotWorkerSmokeTests from GrayMoon.Worker.Tests.
$script:WorkerAotInputPatterns = $script:AotBuildFilePatterns + @(
    '^src/GrayMoon\.Worker/'
    '^src/GrayMoon\.Worker\.Tests/'
    '^src/GrayMoon\.Abstractions/'
    '^src/GrayMoon\.Common/'
    '^dev/Test-WorkerAot\.ps1$'
    '^GitVersion\.yml$'
    '^dotnet-tools\.json$'
)

# libgit2-aot compares the in-process Git reads between the two runtimes. Its result depends on the probe, on the
# GrayMoon.LibGit2Sharp version (in the Worker project file) and on the Worker code the probe calls
# (namespaces GrayMoon.Worker.Abstractions, Models and Services). The probe is built with a fixed version, so
# GitVersion is not an input.
$script:LibGit2AotInputPatterns = $script:AotBuildFilePatterns + @(
    '^src/GrayMoon\.Worker\.AotProbe/'
    '^src/GrayMoon\.Worker/GrayMoon\.Worker\.csproj$'
    '^src/GrayMoon\.Worker/(Abstractions|Models|Services)/'
    '^dev/Test-LibGit2SharpAot\.ps1$'
)

function Select-AotProvenCommits {
    <#
    .SYNOPSIS
        The commits whose Native AOT inputs are proven, from Test workflow runs as the GitHub API returns them.
        A pull request run does not count: it tested the merge commit, not its head commit.
    #>
    param([object[]] $Runs)

    $shas = [System.Collections.Generic.List[string]]::new()
    foreach ($run in @($Runs | Where-Object { $null -ne $_ })) {
        if ([string]$run.status -ne 'completed' -or [string]$run.conclusion -ne 'success') { continue }
        if ([string]$run.event -notin @('push', 'workflow_dispatch')) { continue }
        $sha = [string]$run.head_sha
        if ($sha -match '^[0-9a-f]{40}$' -and -not $shas.Contains($sha)) { $shas.Add($sha) }
    }
    return , $shas.ToArray()
}

function Get-AotProvenBase {
    <#
    .SYNOPSIS
        The nearest ancestor of Head among the proven commits (Head itself counts), or an empty string when
        there is none in this clone.
    #>
    param(
        [Parameter(Mandatory = $true)][string] $RepoRoot,
        [string[]] $ProvenCommits = @(),
        [string] $Head = 'HEAD'
    )

    $best = ''
    $bestDistance = [int]::MaxValue
    foreach ($sha in $ProvenCommits) {
        & git -C $RepoRoot cat-file -e "$sha^{commit}" 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        & git -C $RepoRoot merge-base --is-ancestor $sha $Head 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        $count = & git -C $RepoRoot rev-list --count "$sha..$Head" 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        $distance = [int]"$count".Trim()
        if ($distance -lt $bestDistance) { $best = $sha; $bestDistance = $distance }
    }
    return $best
}

function Get-AotChangedFiles {
    <#
    .SYNOPSIS
        The files that differ between two commits. Known is false when there is no base or Git cannot tell;
        the caller then runs the jobs instead of skipping them.
    #>
    param(
        [Parameter(Mandatory = $true)][string] $RepoRoot,
        [AllowEmptyString()][string] $Base,
        [string] $Head = 'HEAD'
    )

    $unknown = [pscustomobject]@{ Known = $false; Files = @() }

    if ([string]::IsNullOrWhiteSpace($Base)) { return $unknown }
    & git -C $RepoRoot cat-file -e "$Base^{tree}" 2>$null
    if ($LASTEXITCODE -ne 0) { return $unknown }

    # --no-renames lists the old name too: a Worker file renamed into the App is still a Worker change. -z keeps names unquoted.
    $output = & git -C $RepoRoot diff --name-only --no-renames -z $Base $Head --
    if ($LASTEXITCODE -ne 0) { return $unknown }

    $files = @(($output -join "`n") -split "`0" | Where-Object { $_ -ne '' })
    return [pscustomobject]@{ Known = $true; Files = $files }
}

function Get-AotJobPlan([string] $What, [string[]] $Patterns, $Changes) {
    if (-not $Changes.Known) {
        return [pscustomobject]@{ Run = $true; Reason = 'no proven commit to compare with' }
    }

    $hit = @($Changes.Files | Where-Object { $file = $_; @($Patterns | Where-Object { $file -match $_ }).Count -gt 0 })
    if ($hit.Count -gt 0) {
        return [pscustomobject]@{ Run = $true; Reason = "$($hit.Count) changed file(s) are $What inputs, for example $($hit[0])" }
    }
    return [pscustomobject]@{ Run = $false; Reason = "no $What inputs changed since the proven commit" }
}

function Get-AotCiPlan {
    <#
    .SYNOPSIS
        Whether the Worker jobs and the LibGit2 job run, each with the reason that is written to the log.
    #>
    param(
        [Parameter(Mandatory = $true)][ValidateSet('pull_request', 'push', 'workflow_dispatch')][string] $EventName,
        [ValidateSet('branch', 'tag')][string] $RefType = 'branch',
        # From Get-AotChangedFiles, against the commit from Get-AotProvenBase.
        [Parameter(Mandatory = $true)] $Changes
    )

    $always = if ($EventName -eq 'workflow_dispatch') { 'manual run' } elseif ($RefType -eq 'tag') { 'tag' } else { '' }
    if ($always -ne '') {
        return [pscustomobject]@{ Worker = $true; WorkerReason = $always; LibGit2 = $true; LibGit2Reason = $always }
    }

    $worker = Get-AotJobPlan 'Worker Native AOT' $script:WorkerAotInputPatterns $Changes
    $libGit2 = Get-AotJobPlan 'LibGit2Sharp probe' $script:LibGit2AotInputPatterns $Changes
    return [pscustomobject]@{
        Worker        = $worker.Run
        WorkerReason  = $worker.Reason
        LibGit2       = $libGit2.Run
        LibGit2Reason = $libGit2.Reason
    }
}
