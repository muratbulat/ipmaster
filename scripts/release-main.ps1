<#
.SYNOPSIS
  Production channel (D-139): verified release packages of `main` under artifacts/main/, a stable version tag, and the
  publication of a stable GitHub release after explicit authorization.
.DESCRIPTION
  Builds only from a committed `main` that matches origin/main, with a stable X.Y.Z version in Directory.Build.props. Runs the
  same quality checks and packaging as release-dev.ps1: every package, SHA256SUMS.txt and the CycloneDX SBOM in
  artifacts/main/packages.

  -Tag also requires a CHANGELOG.md section for the version and a tag that does not exist yet. It then creates the
  annotated tag vX.Y.Z on the verified commit and pushes it. That push starts .github/workflows/release.yml, which
  rebuilds and tests on CI, attaches the packages, SHA256SUMS.txt, the SBOM and signed build provenance, and creates a
  DRAFT release. Nothing is public yet.

  -Publish -AuthorizeRelease vX.Y.Z publishes that draft as a stable release (never a pre-release), after checking that the
  tag is on main and the draft carries SHA256SUMS.txt and the SBOM. It does not build anything. Earlier releases are never
  changed.
.EXAMPLE
  ./scripts/release-main.ps1                                          # verify and package locally
  ./scripts/release-main.ps1 -Tag                                     # ... then tag vX.Y.Z: CI builds the draft release
  ./scripts/release-main.ps1 -Publish -AuthorizeRelease v0.11.0       # publish the reviewed draft as a stable release
#>
#Requires -Version 7.0
param(
    [string[]] $Runtimes,
    [switch] $Tag,
    [switch] $Publish,
    [string] $AuthorizeRelease,
    [switch] $DiscardUserData
)
. (Join-Path $PSScriptRoot 'release-common.ps1')

$source = Assert-ReleaseSource 'main'
$tagName = "v$($source.Version)"
$remoteTag = Invoke-Git ls-remote --tags origin "refs/tags/$tagName"

if ($Publish) {
    if ($Tag) { throw '-Tag and -Publish are separate steps: tag, let CI build the draft and review it, then publish.' }
    if ($AuthorizeRelease -ne $tagName) { throw "Publishing needs explicit authorization: -AuthorizeRelease $tagName." }
    if (-not $remoteTag) { throw "Tag $tagName does not exist on origin: run with -Tag first." }
    Invoke-Git fetch --quiet origin "refs/tags/${tagName}:refs/tags/$tagName" | Out-Null
    $tagged = Invoke-Git rev-list -n 1 $tagName
    & git -C $script:Repo merge-base --is-ancestor $tagged origin/main
    if ($LASTEXITCODE -ne 0) { throw "Tag $tagName ($tagged) is not on main." }
    $release = gh release view $tagName --json isDraft,isPrerelease,assets | ConvertFrom-Json
    if (-not $release) { throw "No release for $tagName yet: wait for the release workflow." }
    if (-not $release.isDraft) { throw "$tagName is already published; a published release is never replaced (IPM-REL-009)." }
    $assets = @($release.assets.name)
    foreach ($wanted in 'SHA256SUMS.txt', "IPMaster-$($source.Version)-sbom.cdx.json") {
        if ($assets -notcontains $wanted) { throw "The draft lacks $wanted." }
    }
    gh release edit $tagName --draft=false --prerelease=false --latest
    if ($LASTEXITCODE -ne 0) { throw 'Publishing the release failed.' }
    Write-Host "Published IPMaster $($source.Version) as a stable release."
    return
}

if ($Tag) {
    if ($remoteTag) { throw "Tag $tagName already exists on origin; raise the version in Directory.Build.props for a new release." }
    $changelog = Get-Content (Join-Path $script:Repo 'CHANGELOG.md') -Raw
    if ($changelog -notmatch "(?m)^## \[$([regex]::Escape($source.Version))\]") { throw "CHANGELOG.md has no '## [$($source.Version)]' section (IPM-REL-007)." }
}

Write-Host "Production build of IPMaster $($source.Version) from main at $($source.Commit)"
Invoke-QualityChecks
$packages = Invoke-Packaging -Root (Join-Path $script:Repo 'artifacts' 'main') -Version $source.Version -Runtimes $Runtimes -DiscardUserData:$DiscardUserData -Channel stable
Write-Host "Verified production packages: $packages"

if ($Tag) {
    Invoke-Git tag -a $tagName -m "IPMaster $($source.Version)" $source.Commit | Out-Null
    Invoke-Git push origin "refs/tags/$tagName" | Out-Null
    Write-Host "Pushed ${tagName}: the release workflow builds a draft release with provenance. Review it, then run -Publish -AuthorizeRelease $tagName."
}
