<#
.SYNOPSIS
  Writes the website's release data from the latest PUBLISHED stable GitHub release: website/release.json and the generated
  download blocks of website/index.html (between <!-- release:NAME --> and <!-- /release:NAME --> markers).
.DESCRIPTION
  The website never advertises a draft, a pre-release, an unpublished dev build or an asset the release does not have: every
  link is built from the release's own asset list, and SHA-256 values come from its SHA256SUMS.txt. After a release is
  published, run it on dev, commit the two files and merge them into main by pull request (D-139); Pages deploys from main.
  -Check verifies instead that the committed files match the latest release (CI, Pages) and exits 1 when they do not: the
  CI website job on dev fails from the moment a release is published until the files are regenerated, by design.
.EXAMPLE
  ./scripts/website-release.ps1          # regenerate from the latest release
  ./scripts/website-release.ps1 -Check   # fail when the website is out of date or links a missing asset
#>
#Requires -Version 7.0
param([switch] $Check, [string] $Repository = 'muratbulat/ipmaster')
$ErrorActionPreference = 'Stop'
$site = Join-Path $PSScriptRoot '..' 'website'

$release = gh api "repos/$Repository/releases/latest" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $release) { throw 'Reading the latest release failed.' }
if ($release.draft -or $release.prerelease -or $release.tag_name -notmatch '^v(\d+\.\d+\.\d+)$') { throw "The latest release $($release.tag_name) is not a published stable release." }
$version = $Matches[1]
$byName = @{}
foreach ($a in $release.assets) { $byName[$a.name] = $a }
$sums = @{}
if (-not $byName['SHA256SUMS.txt']) { throw "Release $($release.tag_name) has no SHA256SUMS.txt (IPM-REL-002)." }
foreach ($line in (Invoke-RestMethod $byName['SHA256SUMS.txt'].browser_download_url) -split "`n") {
    if ($line -match '^([0-9a-f]{64})\s+\*?(\S+)\s*$') { $sums[$Matches[2]] = $Matches[1] }
}

# the first existing name wins: the 0.11+ layout (D-142), then the 0.10 one
$choices = [ordered]@{
    'win-x64-portable'   = @{ Names = 'win-x64-portable.exe', 'win-x64-portable.zip'; Label = 'Portable x64' }
    'win-x64-msi'        = @{ Names = 'win-x64-setup.msi', 'win-x64-setup-framework-dependent.msi'; Label = 'MSI x64' }
    'win-arm64-portable' = @{ Names = 'win-arm64-portable.exe', 'win-arm64-portable.zip'; Label = 'Portable Arm64' }
    'win-arm64-msi'      = @{ Names = 'win-arm64-setup.msi', 'win-arm64-setup-framework-dependent.msi'; Label = 'MSI Arm64' }
    'linux-x64'          = @{ Names = 'linux-x64-portable.tar.gz', 'linux-x64.tar.gz'; Label = 'Linux x64' }
    'linux-arm64'        = @{ Names = 'linux-arm64-portable.tar.gz', 'linux-arm64.tar.gz'; Label = 'Linux Arm64' }
    'osx-arm64'          = @{ Names = 'osx-arm64-portable.tar.gz', 'osx-arm64.tar.gz'; Label = 'macOS Apple silicon' }
    'osx-x64'            = @{ Names = 'osx-x64-portable.tar.gz', 'osx-x64.tar.gz'; Label = 'macOS Intel' }
}
$assets = [ordered]@{}
foreach ($key in $choices.Keys) {
    foreach ($n in $choices[$key].Names) {
        $a = $byName["IPMaster-$version-$n"]
        if ($a) {
            $assets[$key] = [ordered]@{ key = $key; label = $choices[$key].Label; name = $a.name; size = $a.size; url = $a.browser_download_url; sha256 = $sums[$a.name] }
            break
        }
    }
}
if (-not $assets['win-x64-portable']) { throw "The release has no Windows x64 portable package." }
$manifest = [ordered]@{
    tag = $release.tag_name; version = $version; published = $release.published_at; url = $release.html_url
    checksums = $byName['SHA256SUMS.txt']?.browser_download_url
    sbom = ($release.assets | Where-Object name -like '*-sbom.cdx.json' | Select-Object -First 1)?.browser_download_url
    assets = @($assets.Values)
}

# provenance is offered only when this release has an attestation (releases before 0.11 have none)
$main = $assets['win-x64-portable']
# only "not found" means none; any other failure (permissions, rate limit, network) stops the script instead of
# silently dropping the verification step from the page
$probe = gh api "repos/$Repository/attestations/sha256:$($main.sha256)" --silent 2>&1
$attested = $LASTEXITCODE -eq 0
if (-not $attested -and "$probe" -notmatch 'HTTP 404') { throw "Checking the build provenance failed: $probe" }
$global:LASTEXITCODE = 0
$manifest['attested'] = [bool] $attested
function Html([string] $s) { [System.Net.WebUtility]::HtmlEncode($s) }
function Size([long] $b) { '{0:0} MB' -f ($b / 1e6) } # SI megabytes (TERMINOLOGY.md)
function Button([string] $key, [string] $class) {
    $a = $assets[$key]
    if (-not $a) { return '' }
    "<a class=`"btn $class`" href=`"$(Html $a.url)`">$(Html $a.label) <span class=`"size`">$(Size $a.size)</span></a>"
}
$exe = $assets['win-x64-portable'].name -like '*.exe'
$winText = if ($exe) {
    '<dt>Portable</dt><dd><code>…-win-x64-portable.exe</code> The program itself: download and run it, no installation or .NET needed.</dd>' +
    '<dt>MSI installer</dt><dd><code>…-win-x64-setup.msi</code> All users, Start Menu entry, silent install and upgrades.</dd>'
} else {
    '<dt>Portable ZIP</dt><dd><code>…-win-x64-portable.zip</code> Self-contained: unzip and run, no .NET needed.</dd>' +
    '<dt>MSI installer</dt><dd><code>…-setup-framework-dependent.msi</code> All users, Start Menu entry, silent install and upgrades. Needs the .NET 10 runtime.</dd>'
}
$blocks = @{
    hero     = "<a class=`"btn btn-primary`" href=`"$(Html $assets['win-x64-portable'].url)`">`n            <svg aria-hidden=`"true`" viewBox=`"0 0 20 20`" width=`"18`" height=`"18`"><path d=`"M10 3v9m0 0-3.5-3.5M10 12l3.5-3.5M4 15.5h12`" fill=`"none`" stroke=`"currentColor`" stroke-width=`"1.8`" stroke-linecap=`"round`" stroke-linejoin=`"round`"/></svg>`n            Download for Windows`n          </a>"
    version  = "<li>Version $version</li>"
    lead     = "<p class=`"section-lead`">Version $version, published $(([datetime]$release.published_at).ToString('d MMMM yyyy', [cultureinfo]::InvariantCulture)). Check a download against <a href=`"$(Html $manifest.checksums)`"><code>SHA256SUMS.txt</code></a>.</p>"
    windows  = "<dl>$winText</dl>`n            <div class=`"pick`">$((Button 'win-x64-portable' 'btn-primary'), (Button 'win-x64-msi' 'btn-ghost'), (Button 'win-arm64-portable' 'btn-ghost'), (Button 'win-arm64-msi' 'btn-ghost') -join '')</div>"
    linux    = "<div class=`"pick`">$((Button 'linux-x64' 'btn-ghost'), (Button 'linux-arm64' 'btn-ghost') -join '')</div>"
    macos    = "<div class=`"pick`">$((Button 'osx-arm64' 'btn-ghost'), (Button 'osx-x64' 'btn-ghost') -join '')</div>"
    verify   = (@(
        "<p>Compare the SHA-256 of the file with its line in <a href=`"$(Html $manifest.checksums)`"><code>SHA256SUMS.txt</code></a>:</p>",
        "<pre class=`"code`" tabindex=`"0`"><code>Get-FileHash .\$(Html $main.name) -Algorithm SHA256   # Windows PowerShell`nsha256sum -c --ignore-missing SHA256SUMS.txt          # Linux and macOS (shasum -a 256 on older macOS)</code></pre>"
    ) + $(if ($attested) { @(
        "<p>Check that GitHub built it from this repository (signed build provenance, needs the <a href=`"https://cli.github.com/`">GitHub CLI</a>):</p>",
        "<pre class=`"code`" tabindex=`"0`"><code>gh attestation verify $(Html $main.name) -R $Repository --signer-workflow $Repository/.github/workflows/release.yml</code></pre>") } else { @() }
    ) + $(if ($manifest.sbom) { @("<p>Software bill of materials (CycloneDX): <a href=`"$(Html $manifest.sbom)`">$(Html ([uri]$manifest.sbom).Segments[-1])</a>.</p>") } else { @() })) -join "`n          "
    schema   = "<script type=`"application/ld+json`">`n" + ([ordered]@{
        '@context' = 'https://schema.org'; '@type' = 'SoftwareApplication'; name = 'IPMaster'
        description = 'Open-source network scanner and administration toolkit: range scanning, device discovery, monitoring and network tools in one desktop application with a command line.'
        url = 'https://getipmaster.xyz/'; applicationCategory = 'UtilitiesApplication'; operatingSystem = 'Windows 10, Windows 11, Linux, macOS'
        softwareVersion = $version; datePublished = ([datetime]$release.published_at).ToString('yyyy-MM-dd', [cultureinfo]::InvariantCulture)
        downloadUrl = $release.html_url; license = 'https://www.gnu.org/licenses/gpl-3.0.html'
        image = 'https://getipmaster.xyz/public/images/branding/ipmaster-icon.png'; screenshot = 'https://getipmaster.xyz/public/images/gallery/scan-results.png'
        isAccessibleForFree = $true; offers = [ordered]@{ '@type' = 'Offer'; price = '0'; priceCurrency = 'USD' }
        author = [ordered]@{ '@type' = 'Person'; name = 'Murat Bulat'; url = 'https://github.com/muratbulat' }
    } | ConvertTo-Json -Depth 4).Replace("`r`n", "`n") + "`n</script>"
    notes    ="<p><a href=`"$(Html $release.html_url)`">Release notes for $version and all packages →</a></p>"
}

$indexPath = Join-Path $site 'index.html'
$html = [IO.File]::ReadAllText($indexPath).Replace("`r`n", "`n")
foreach ($name in $blocks.Keys) {
    $pattern = "(?s)(<!-- release:$name -->).*?(<!-- /release:$name -->)"
    if ($html -notmatch $pattern) { throw "index.html lacks the release:$name markers" }
    $html = [regex]::Replace($html, $pattern, { param($m) $m.Groups[1].Value + $blocks[$name] + $m.Groups[2].Value })
}
$json = ($manifest | ConvertTo-Json -Depth 5).Replace("`r`n", "`n") + "`n"
$jsonPath = Join-Path $site 'release.json'

if ($Check) {
    $stale = @()
    if ([IO.File]::ReadAllText($indexPath).Replace("`r`n", "`n") -cne $html) { $stale += 'website/index.html' }
    if (-not (Test-Path $jsonPath) -or [IO.File]::ReadAllText($jsonPath).Replace("`r`n", "`n") -cne $json) { $stale += 'website/release.json' }
    # no release-download link may point at another version or a missing asset, generated or not
    foreach ($m in [regex]::Matches($html, 'https://github\.com/[^"]+/releases/download/([^/"]+)/([^"]+)')) {
        if ($m.Groups[1].Value -ne $release.tag_name -or -not $byName[[uri]::UnescapeDataString($m.Groups[2].Value)]) { $stale += "link to a missing asset: $($m.Value)" }
    }
    if ($stale) { Write-Host "The website does not match release $($release.tag_name): $($stale -join '; '). Run ./scripts/website-release.ps1 on main."; exit 1 }
    Write-Host "Website matches $($release.tag_name) ($($assets.Count) packages)."
    return
}
[IO.File]::WriteAllText($indexPath, $html)
[IO.File]::WriteAllText($jsonPath, $json)
Write-Host "Website release data: $($release.tag_name), $($assets.Count) packages."
