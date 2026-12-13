<#
.SYNOPSIS
  Development channel (D-139): optimized Release packages of `dev` for local testing, under artifacts/dev/.
.DESCRIPTION
  Builds only from a committed `dev` that matches origin/dev, runs the same quality checks as release-main.ps1 (build,
  formatting, full test suite) and packages with publish.ps1 in the same configuration: every package, SHA256SUMS.txt and
  the CycloneDX SBOM in artifacts/dev/packages, unpacked builds in artifacts/dev/release.
  Never creates a git tag, a GitHub release or a pre-release, and never uploads anything: development packages stay on
  this computer. Production releases come only from `main` (release-main.ps1).
.EXAMPLE
  ./scripts/release-dev.ps1                         # every runtime, portable and normal, and the Windows MSIs
  ./scripts/release-dev.ps1 -Runtimes win-x64       # one runtime
#>
#Requires -Version 7.0
param(
    [string[]] $Runtimes,
    [switch] $DiscardUserData
)
. (Join-Path $PSScriptRoot 'release-common.ps1')

$source = Assert-ReleaseSource 'dev'
Write-Host "Development build of IPMaster $($source.Version) from dev at $($source.Commit)"
Invoke-QualityChecks
$packages = Invoke-Packaging -Root (Join-Path $script:Repo 'artifacts' 'dev') -Version $source.Version -Runtimes $Runtimes -DiscardUserData:$DiscardUserData
Write-Host "Development packages (local testing only, not for distribution): $packages"
