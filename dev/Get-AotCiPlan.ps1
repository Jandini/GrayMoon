#Requires -Version 7
<#
.SYNOPSIS
    Writes which Native AOT jobs of test.yml run to the job outputs (worker, libgit2).

.DESCRIPTION
    The rules are in AotCiPlan.ps1 and are checked by Test-AotCiPlan.ps1. A tag and a manual run always run
    the jobs. Every other run compares HEAD with its nearest ancestor that has a successful Test run of a push
    or a manual run, read from the GitHub API with GH_TOKEN (Actions read). When the runs cannot be read or no
    such ancestor exists, the jobs run.

.EXAMPLE
    ./dev/Get-AotCiPlan.ps1 -EventName push -RefType branch -Repository Jandini/GrayMoon
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $EventName,
    [ValidateSet('branch', 'tag')][string] $RefType = 'branch',
    # owner/name. Empty: no lookup, the jobs run.
    [string] $Repository = '',
    [string] $Workflow = 'test.yml'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

. (Join-Path $PSScriptRoot 'AotCiPlan.ps1')

$repoRoot = Split-Path $PSScriptRoot -Parent

function Get-SuccessfulTestRuns {
    # $null when the runs cannot be read. The reason is written to the log and the jobs then run.
    if ([string]::IsNullOrWhiteSpace($Repository)) {
        Write-Host 'No repository was given, so the Test runs are not read.'
        return $null
    }

    $runs = @()
    foreach ($runEvent in @('push', 'workflow_dispatch')) {
        $json = & gh api "repos/$Repository/actions/workflows/$Workflow/runs?event=$runEvent&status=success&per_page=100"
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Could not read the successful $runEvent runs of $Workflow (gh exit code $LASTEXITCODE)."
            return $null
        }
        try {
            $runs += @((($json -join "`n") | ConvertFrom-Json).workflow_runs)
        }
        catch {
            Write-Host "Could not read the answer for the $runEvent runs of ${Workflow}: $($_.Exception.Message)"
            return $null
        }
    }
    return , $runs
}

$base = ''
if ($EventName -ne 'workflow_dispatch' -and $RefType -ne 'tag') {
    $runs = Get-SuccessfulTestRuns
    if ($null -ne $runs) {
        $proven = Select-AotProvenCommits -Runs $runs
        $base = Get-AotProvenBase -RepoRoot $repoRoot -ProvenCommits $proven
        if ($base -eq '') { Write-Host "None of the $($proven.Count) commits with a successful Test run is an ancestor of this commit." }
        else { Write-Host "Nearest ancestor with a successful Test run: $base" }
    }
}

$changes = Get-AotChangedFiles -RepoRoot $repoRoot -Base $base
if ($changes.Known) {
    Write-Host "Changed files since then ($($changes.Files.Count)):"
    foreach ($file in $changes.Files) { Write-Host "  $file" }
}

$plan = Get-AotCiPlan -EventName $EventName -RefType $RefType -Changes $changes
Write-Host "worker-aot, worker-aot-linux: $($plan.Worker ? 'run' : 'skipped') - $($plan.WorkerReason)"
Write-Host "libgit2-aot: $($plan.LibGit2 ? 'runs' : 'skipped') - $($plan.LibGit2Reason)"

if ($env:GITHUB_OUTPUT) {
    "worker=$($plan.Worker.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
    "libgit2=$($plan.LibGit2.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
}
exit 0
