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
  tag is on main and downloading the draft: exactly the expected assets, every SHA-256 matching SHA256SUMS.txt, and verified
  build provenance for each package (gh attestation verify). It does not build anything. Earlier releases are never changed.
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
    # the draft's own files (D-142): exactly the expected set, every checksum, and signed provenance for each package
    $v = $source.Version
    $expected = @('win-x64-portable.exe', 'win-arm64-portable.exe', 'win-x64-setup.msi', 'win-arm64-setup.msi', 'linux-x64.tar.gz',
                  'linux-arm64.tar.gz', 'osx-x64.tar.gz', 'osx-arm64.tar.gz', 'sbom.cdx.json') | ForEach-Object { "IPMaster-$v-$_" }
    $expected += 'SHA256SUMS.txt'
    $diff = Compare-Object ($expected | Sort-Object) (@($release.assets.name) | Sort-Object)
    if ($diff) { throw "The draft's assets differ from the expected set: $($diff | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" })" }
    $check = Join-Path $script:Repo 'artifacts' 'main' 'draft'
    if (Test-Path $check) { Remove-Item -Recurse -Force $check }
    New-Item -ItemType Directory -Force $check | Out-Null
    gh release download $tagName --dir $check | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Downloading the draft assets failed.' }
    $sums = @{}
    foreach ($line in Get-Content (Join-Path $check 'SHA256SUMS.txt')) { if ($line -match '^([0-9a-f]{64})  (.+)$') { $sums[$Matches[2]] = $Matches[1] } }
    foreach ($f in Get-ChildItem $check -File | Where-Object Name -ne 'SHA256SUMS.txt') {
        if ($sums[$f.Name] -ne (Get-FileHash $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()) { throw "The checksum of $($f.Name) does not match SHA256SUMS.txt." }
        if ($f.Name -notlike '*.cdx.json') {
            # built by the release workflow from this tag on a GitHub-hosted runner, not by any other workflow or ref
            gh attestation verify $f.FullName --repo muratbulat/ipmaster --signer-workflow muratbulat/ipmaster/.github/workflows/release.yml --source-ref "refs/tags/$tagName" --deny-self-hosted-runners | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "The build provenance of $($f.Name) does not verify." }
        }
        $size = [math]::Round($f.Length / 1MB, 1)
        $signature = if ($f.Extension -in '.exe', '.msi') { (Get-AuthenticodeSignature $f.FullName).Status } else { 'n/a' }
        Write-Host ("{0,-44} {1,7} MB  signature: {2}" -f $f.Name, $size, $signature)
    }
    Write-Host 'Draft verified: assets, checksums and provenance.'
    gh release edit $tagName --draft=false --prerelease=false --latest
    if ($LASTEXITCODE -ne 0) { throw 'Publishing the release failed.' }
    Write-Host "Published IPMaster $($source.Version) as a stable release."
    return
}

if ($Tag) {
    if ($remoteTag) { throw "Tag $tagName already exists on origin; raise the version in Directory.Build.props for a new release." }
    $changelog = Get-Content (Join-Path $script:Repo 'CHANGELOG.md') -Raw
    $section = [regex]::Match($changelog, "(?ms)^## \[$([regex]::Escape($source.Version))\][^\n]*\n(.*?)(?=^## \[|\z)")
    if (-not $section.Success) { throw "CHANGELOG.md has no '## [$($source.Version)]' section (IPM-REL-007)." }
    if (-not $section.Groups[1].Value.Trim()) { throw "The CHANGELOG.md section for $($source.Version) is empty: it becomes the release notes." }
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
