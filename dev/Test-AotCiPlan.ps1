#Requires -Version 7
<#
.SYNOPSIS
    Checks which Native AOT jobs of test.yml run, and the wiring those jobs depend on.

.NOTES
    The "aot-plan" job of test.yml runs it. Run manually:
      ./dev/Test-AotCiPlan.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

. (Join-Path $PSScriptRoot 'AotCiPlan.ps1')

$repoRoot = Split-Path $PSScriptRoot -Parent
$failures = [System.Collections.Generic.List[string]]::new()
function Assert([string] $Name, [bool] $Condition) {
    if ($Condition) { Write-Host "  PASS  $Name" -ForegroundColor Green }
    else { $failures.Add($Name); Write-Host "  FAIL  $Name" -ForegroundColor Red }
}

function Assert-Plan {
    param(
        [string] $Name,
        [string] $EventName = 'pull_request',
        [string] $RefType = 'branch',
        # $null: there is no proven commit to compare with.
        $Files,
        [bool] $Worker,
        [bool] $LibGit2
    )

    $changes = [pscustomobject]@{ Known = $null -ne $Files; Files = @($Files | Where-Object { $_ }) }
    $plan = Get-AotCiPlan -EventName $EventName -RefType $RefType -Changes $changes
    Assert "$Name -> worker $Worker, libgit2 $LibGit2" ($plan.Worker -eq $Worker -and $plan.LibGit2 -eq $LibGit2)
}

Write-Host '==> Which Native AOT jobs run' -ForegroundColor Cyan

Assert-Plan 'App only' -Files @('src/GrayMoon.App/Program.cs') -Worker $false -LibGit2 $false
Assert-Plan 'Application only' -Files @('src/GrayMoon.Application/IThing.cs') -Worker $false -LibGit2 $false
Assert-Plan 'Markdown only' -Files @('README.md', 'docs/architecture/02-system-architecture.md') -Worker $false -LibGit2 $false
Assert-Plan 'no file changed' -Files @() -Worker $false -LibGit2 $false
Assert-Plan 'no proven commit' -Files $null -Worker $true -LibGit2 $true
Assert-Plan 'docker-build.yml' -Files @('.github/workflows/docker-build.yml') -Worker $false -LibGit2 $false
Assert-Plan 'App csproj' -Files @('src/GrayMoon.App/GrayMoon.App.csproj') -Worker $false -LibGit2 $false
Assert-Plan 'the plan scripts' -Files @('dev/AotCiPlan.ps1', 'dev/Get-AotCiPlan.ps1', 'dev/Test-AotCiPlan.ps1') -Worker $false -LibGit2 $false
Assert-Plan 'a file that only looks like a Worker path' -Files @('docs/src/GrayMoon.Worker/notes.md') -Worker $false -LibGit2 $false

# Worker code the probe does not call: only the Worker jobs.
Assert-Plan 'Worker command' -Files @('src/GrayMoon.Worker/Commands/GetBranchesCommand.cs') -Worker $true -LibGit2 $false
Assert-Plan 'Worker hub' -Files @('src/GrayMoon.Worker/Hub/WorkerHubClient.cs') -Worker $true -LibGit2 $false
Assert-Plan 'Worker Program.cs' -Files @('src/GrayMoon.Worker/Program.cs') -Worker $true -LibGit2 $false
Assert-Plan 'Abstractions project' -Files @('src/GrayMoon.Abstractions/Worker/WorkerHubMethods.cs') -Worker $true -LibGit2 $false
Assert-Plan 'Common project' -Files @('src/GrayMoon.Common/Manifest/WorkspaceManifest.cs') -Worker $true -LibGit2 $false
Assert-Plan 'Worker tests' -Files @('src/GrayMoon.Worker.Tests/Infra/AotWorkerSmokeTests.cs') -Worker $true -LibGit2 $false
Assert-Plan 'Worker AOT script' -Files @('dev/Test-WorkerAot.ps1') -Worker $true -LibGit2 $false
Assert-Plan 'GitVersion.yml' -Files @('GitVersion.yml') -Worker $true -LibGit2 $false
Assert-Plan 'dotnet-tools.json' -Files @('dotnet-tools.json') -Worker $true -LibGit2 $false
Assert-Plan 'mixed App and Worker command' -Files @('src/GrayMoon.App/Program.cs', 'src/GrayMoon.Worker/Commands/A.cs') -Worker $true -LibGit2 $false

# Worker code the probe calls, and the LibGit2Sharp version: both.
Assert-Plan 'Worker service' -Files @('src/GrayMoon.Worker/Services/GitRepositoryReader.cs') -Worker $true -LibGit2 $true
Assert-Plan 'Worker model' -Files @('src/GrayMoon.Worker/Models/GitVersionResult.cs') -Worker $true -LibGit2 $true
Assert-Plan 'Worker abstraction' -Files @('src/GrayMoon.Worker/Abstractions/IRepositoryAccess.cs') -Worker $true -LibGit2 $true
Assert-Plan 'Worker project file' -Files @('src/GrayMoon.Worker/GrayMoon.Worker.csproj') -Worker $true -LibGit2 $true
Assert-Plan 'test.yml' -Files @('.github/workflows/test.yml') -Worker $true -LibGit2 $true
foreach ($file in @('global.json', 'nuget.config', 'Directory.Build.props', 'Directory.Packages.props', 'Directory.Build.targets')) {
    Assert-Plan "root build file $file" -Files @($file) -Worker $true -LibGit2 $true
}

# The probe and its script: only the LibGit2 job.
Assert-Plan 'AOT probe' -Files @('src/GrayMoon.Worker.AotProbe/Program.cs') -Worker $false -LibGit2 $true
Assert-Plan 'LibGit2Sharp AOT script' -Files @('dev/Test-LibGit2SharpAot.ps1') -Worker $false -LibGit2 $true

Assert-Plan 'push, App only' -EventName 'push' -Files @('src/GrayMoon.App/Program.cs') -Worker $false -LibGit2 $false
Assert-Plan 'push, no proven commit' -EventName 'push' -Files $null -Worker $true -LibGit2 $true
Assert-Plan 'tag, App only' -EventName 'push' -RefType 'tag' -Files @('src/GrayMoon.App/Program.cs') -Worker $true -LibGit2 $true
Assert-Plan 'manual run, App only' -EventName 'workflow_dispatch' -Files @('src/GrayMoon.App/Program.cs') -Worker $true -LibGit2 $true
Assert-Plan 'manual run, no proven commit' -EventName 'workflow_dispatch' -Files $null -Worker $true -LibGit2 $true

Write-Host '==> Which Test runs prove a commit' -ForegroundColor Cyan

function New-Run([string] $Sha, [string] $RunEvent, [string] $Conclusion = 'success', [string] $Status = 'completed') {
    [pscustomobject]@{ head_sha = $Sha; event = $RunEvent; status = $Status; conclusion = $Conclusion }
}

$a = 'a' * 40; $b = 'b' * 40; $c = 'c' * 40; $d = 'd' * 40; $e = 'e' * 40
$selected = Select-AotProvenCommits -Runs @(
    (New-Run $a 'push'),
    (New-Run $a 'workflow_dispatch'),
    (New-Run $b 'workflow_dispatch'),
    (New-Run $c 'pull_request'),
    (New-Run $d 'push' -Conclusion 'failure'),
    (New-Run $e 'push' -Conclusion '' -Status 'in_progress'),
    (New-Run 'not-a-sha' 'push'))
Assert 'successful push and manual runs prove their commit, once' (($selected -join '|') -ceq "$a|$b")
Assert 'a pull request, failed or unfinished run proves nothing' ($c -notin $selected -and $d -notin $selected -and $e -notin $selected)
Assert 'no runs prove nothing' ((Select-AotProvenCommits -Runs @()).Count -eq 0)

Write-Host '==> Changed files' -ForegroundColor Cyan

$same = Get-AotChangedFiles -RepoRoot $repoRoot -Base 'HEAD'
Assert 'the same commit has no changed files' ($same.Known -and $same.Files.Count -eq 0)
foreach ($base in @('', ('1' * 40))) {
    Assert "base '$base' is reported as not known" (-not (Get-AotChangedFiles -RepoRoot $repoRoot -Base $base).Known)
}

# Real commits and diffs, in a temporary repository.
$tempRepo = Join-Path ([System.IO.Path]::GetTempPath()) "graymoon-aot-ci-plan-$([guid]::NewGuid().ToString('N'))"

function Invoke-TempGit {
    $output = & git -C $tempRepo -c user.name=test -c user.email=test@example.invalid @args
    if ($LASTEXITCODE -ne 0) { throw "git $args failed (exit $LASTEXITCODE)." }
    return $output
}

function New-Tree([string[]] $Paths) {
    Invoke-TempGit read-tree --empty
    foreach ($path in $Paths) { Invoke-TempGit update-index --add --cacheinfo "100644,$blob,$path" }
    return Invoke-TempGit write-tree
}

function New-Commit([string[]] $Paths, [string] $Parent = '') {
    $tree = New-Tree $Paths
    if ($Parent -eq '') { return Invoke-TempGit commit-tree $tree -m commit }
    return Invoke-TempGit commit-tree $tree -p $Parent -m commit
}

function Assert-Diff {
    param([string] $Name, [string[]] $Before = @(), [string[]] $After, [string[]] $Expected, [bool] $Worker)

    $changes = Get-AotChangedFiles -RepoRoot $tempRepo -Base (New-Tree $Before) -Head (New-Tree $After)
    Assert "$Name -> lists $($Expected -join ', ')" ($changes.Known -and ($changes.Files -join '|') -ceq ($Expected -join '|'))
    $plan = Get-AotCiPlan -EventName 'pull_request' -RefType 'branch' -Changes $changes
    Assert "$Name -> worker $Worker" ($plan.Worker -eq $Worker)
}

try {
    $null = New-Item -ItemType Directory -Path $tempRepo
    $null = Invoke-TempGit init --quiet
    Set-Content -LiteralPath (Join-Path $tempRepo 'content') -Value 'content'
    $blob = Invoke-TempGit hash-object -w content

    Assert-Diff 'diff with App only' -After 'src/GrayMoon.App/Program.cs', 'README.md' -Expected 'README.md', 'src/GrayMoon.App/Program.cs' -Worker $false
    Assert-Diff 'diff with Worker' -After 'README.md', 'src/GrayMoon.Worker/Program.cs' -Expected 'README.md', 'src/GrayMoon.Worker/Program.cs' -Worker $true
    Assert-Diff 'diff with a space in a Worker name' -After 'src/GrayMoon.Worker/My command.cs' -Expected 'src/GrayMoon.Worker/My command.cs' -Worker $true
    Assert-Diff 'diff that renames Worker to App' -Before 'src/GrayMoon.Worker/Program.cs' -After 'src/GrayMoon.App/Program.cs' -Expected 'src/GrayMoon.App/Program.cs', 'src/GrayMoon.Worker/Program.cs' -Worker $true

    Write-Host '==> Nearest proven ancestor' -ForegroundColor Cyan

    # first <- workerChange <- appChange, and a side commit that is not an ancestor of appChange.
    $first = New-Commit @('README.md')
    $workerChange = New-Commit @('README.md', 'src/GrayMoon.Worker/Program.cs') -Parent $first
    $appChange = New-Commit @('README.md', 'src/GrayMoon.Worker/Program.cs', 'src/GrayMoon.App/Program.cs') -Parent $workerChange
    $side = New-Commit @('README.md', 'side.txt') -Parent $first
    $missing = '1' * 40

    function Get-Base([string[]] $Proven) { Get-AotProvenBase -RepoRoot $tempRepo -ProvenCommits $Proven -Head $appChange }

    Assert 'the nearest proven ancestor wins, whatever the order' ((Get-Base @($first, $workerChange)) -eq $workerChange -and (Get-Base @($workerChange, $first)) -eq $workerChange)
    Assert 'the commit itself counts' ((Get-Base @($first, $appChange)) -eq $appChange)
    Assert 'a commit that is not an ancestor or not in the clone is ignored' ((Get-Base @($side, $missing, $first)) -eq $first)
    Assert 'no proven ancestor gives no base' ((Get-Base @($side, $missing)) -eq '' -and (Get-Base @()) -eq '')

    # The Worker change failed its Native AOT jobs, so it has no successful run. The App-only push after it
    # must still run them: comparing with the commit before the push would skip them.
    $base = Get-Base @($first, $side)
    $plan = Get-AotCiPlan -EventName 'push' -Changes (Get-AotChangedFiles -RepoRoot $tempRepo -Base $base -Head $appChange)
    Assert 'an App-only push after an unproven Worker change runs the Worker jobs' ($base -eq $first -and $plan.Worker)

    $plan = Get-AotCiPlan -EventName 'push' -Changes (Get-AotChangedFiles -RepoRoot $tempRepo -Base (Get-Base @($workerChange)) -Head $appChange)
    Assert 'an App-only push after a proven Worker change skips both' (-not $plan.Worker -and -not $plan.LibGit2)

    $plan = Get-AotCiPlan -EventName 'push' -Changes (Get-AotChangedFiles -RepoRoot $tempRepo -Base (Get-Base @($side)) -Head $appChange)
    Assert 'a push without a proven ancestor runs both' ($plan.Worker -and $plan.LibGit2)
}
finally {
    if (Test-Path -LiteralPath $tempRepo) { Remove-Item -LiteralPath $tempRepo -Recurse -Force }
}

Write-Host '==> test.yml wiring' -ForegroundColor Cyan

$workflow = (Get-Content -Raw -LiteralPath (Join-Path $repoRoot '.github/workflows/test.yml')) -replace "`r", ''
$triggers = [regex]::Match($workflow, '(?ms)^on:\n.*?(?=^\S)').Value

# Desktop's wait for this workflow needs a run on every push and tag. A path filter on the triggers
# would leave no run, and that wait would start Test itself or fail.
Assert 'no path filter on the triggers' ($triggers -ne '' -and $triggers -notmatch 'paths(-ignore)?:')

function Get-JobText([string] $Id) {
    [regex]::Match($workflow, "(?ms)^  $([regex]::Escape($Id)):\n.*?(?=^  [a-z][a-z0-9-]*:\n|\z)").Value
}

$planJob = Get-JobText 'aot-plan'
Assert "job 'aot-plan' has no condition and needs no other job" ($planJob -ne '' -and $planJob -notmatch '(?m)^    (if|needs):')
Assert "job 'aot-plan' writes the worker and libgit2 outputs" (
    $planJob -match '(?m)^    outputs:\n      worker: \$\{\{ steps\.plan\.outputs\.worker \}\}\n      libgit2: \$\{\{ steps\.plan\.outputs\.libgit2 \}\}\n')
Assert "job 'aot-plan' may read the Test runs and the code, nothing else" (
    $planJob -match '(?m)^    permissions:\n      contents: read\n      actions: read\n(?!      )')
Assert "job 'aot-plan' has the whole history" ($planJob -match 'fetch-depth: 0')
Assert "job 'aot-plan' does not compare with the commit before the push" ($planJob -notmatch 'event\.before|HEAD\^')
Assert "job 'test' does not wait for aot-plan" ((Get-JobText 'test') -notmatch 'aot-plan')

# GitHub counts a skipped job as passed, and it skips a job whose needed job failed. So a job is skipped
# only when the plan succeeded and said "false"; a failed plan or a missing output runs it.
foreach ($entry in @(
        @{ Id = 'libgit2-aot'; Output = 'libgit2' },
        @{ Id = 'worker-aot'; Output = 'worker' },
        @{ Id = 'worker-aot-linux'; Output = 'worker' })) {
    $job = Get-JobText $entry.Id
    Assert "job '$($entry.Id)' is skipped only when the plan said so" (
        $job.Contains("    if: `${{ !cancelled() && (needs.aot-plan.result != 'success' || needs.aot-plan.outputs.$($entry.Output) != 'false') }}`n"))
    Assert "job '$($entry.Id)' needs aot-plan" ($job -match '(?m)^    needs:\n      - aot-plan\n')
}

Write-Host ''
if ($failures.Count -gt 0) {
    Write-Host "FAILED ($($failures.Count)):" -ForegroundColor Red
    foreach ($failure in $failures) { Write-Host "  - $failure" -ForegroundColor Red }
    exit 1
}

Write-Host 'All Native AOT CI plan checks passed.' -ForegroundColor Green
exit 0
