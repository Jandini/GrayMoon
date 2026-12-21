<#
.SYNOPSIS
    Copies the GrayMoon skills package from one commit of GrayMoon.Skills into src/GrayMoon.App/Resources/AgentPlugin.

.DESCRIPTION
    GrayMoon pins one commit of GrayMoon.Skills, the canonical source of its agent skills. This script reads every file
    graymoon-package.json lists at that commit with `git show` (the committed bytes, never the working tree), verifies
    each SHA-256, replaces the vendored copy and records the commit in source.json. It needs a local clone of
    GrayMoon.Skills with that commit fetched; it never downloads anything. Run it, build, run the App tests, commit.

.PARAMETER Ref
    The GrayMoon.Skills commit or tag to vendor.

.PARAMETER SkillsRepository
    The GrayMoon.Skills clone. Defaults to the sibling folder of this repository.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Ref,
    [string] $SkillsRepository = (Join-Path $PSScriptRoot '..\..\GrayMoon.Skills')
)

$ErrorActionPreference = 'Stop'
$target = Join-Path $PSScriptRoot '..\src\GrayMoon.App\Resources\AgentPlugin'
$SkillsRepository = (Resolve-Path $SkillsRepository).Path

$commit = (& git -C $SkillsRepository rev-parse --verify "$Ref^{commit}").Trim()
if ($LASTEXITCODE -ne 0) { throw "GrayMoon.Skills has no commit $Ref. Fetch it first." }

function Get-CommittedBytes([string] $Path) {
    # git show writes the blob as it is stored; the package is LF only, so these are the bytes that were hashed.
    $psi = [System.Diagnostics.ProcessStartInfo]::new('git')
    foreach ($a in @('-C', $SkillsRepository, 'show', "${commit}:$Path")) { $psi.ArgumentList.Add($a) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($psi)
    $buffer = [System.IO.MemoryStream]::new()
    $process.StandardOutput.BaseStream.CopyTo($buffer)
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "git show ${commit}:$Path failed: $($process.StandardError.ReadToEnd())" }
    return $buffer.ToArray()
}

$manifestBytes = Get-CommittedBytes 'graymoon-package.json'
$manifest = [System.Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json
if ($manifest.schema -ne 1 -or $manifest.name -ne 'graymoon') { throw 'graymoon-package.json is not a GrayMoon skills package of schema 1.' }

$staging = Join-Path ([System.IO.Path]::GetTempPath()) ("graymoon-agent-plugin-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    foreach ($file in $manifest.files) {
        $path = [string] $file.path
        if ($path -notmatch '^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)*$' -or $path -match '(^|/)\.\.?(/|$)') { throw "Refused path $path" }
        $bytes = Get-CommittedBytes $path
        $sha = [System.Convert]::ToHexStringLower([System.Security.Cryptography.SHA256]::HashData($bytes))
        if ($sha -ne $file.sha256) { throw "$path does not have the hash graymoon-package.json records." }
        $destination = Join-Path $staging $path
        New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
        [System.IO.File]::WriteAllBytes($destination, $bytes)
    }

    [System.IO.File]::WriteAllBytes((Join-Path $staging 'graymoon-package.json'), $manifestBytes)
    $source = [ordered]@{ repository = 'https://github.com/Jandini/GrayMoon.Skills'; commit = $commit; version = $manifest.version }
    [System.IO.File]::WriteAllText((Join-Path $staging 'source.json'), (($source | ConvertTo-Json) -replace "`r`n", "`n") + "`n")

    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    Move-Item $staging $target
    Write-Host "Vendored GrayMoon skills $($manifest.version) (MCP contract $($manifest.mcpContract)) from GrayMoon.Skills $commit."
}
finally {
    if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
}
