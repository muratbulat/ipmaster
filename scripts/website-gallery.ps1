<#
.SYNOPSIS
  Builds the website gallery from the rendered screenshots: copies them into website/public/images/gallery and writes the
  filter buttons and figures of website/index.html (between <!-- gallery:items --> markers) from gallery.json and
  website/gallery-captions.json.
.DESCRIPTION
  Render first (synthetic demo data only; nothing is probed):
    $env:IPMASTER_WEBSITE_GALLERY = '<folder>'; dotnet test --project tests/IPMaster.Tests -- --filter-method "*Renders_the_website_gallery*"
  then ./scripts/website-gallery.ps1 -Source <folder>. Each screenshot needs a caption (title, caption, alt) in
  gallery-captions.json; the script stops when one is missing. The grid shows name-720.webp, the link opens name.png.
  Category counts are computed by site.js from the figures. -Check (CI) fails when index.html is not what the gallery
  would generate or a referenced image is missing.
#>
#Requires -Version 7.0
param([string] $Source, [switch] $Check)
$ErrorActionPreference = 'Stop'
$site = Join-Path $PSScriptRoot '..' 'website'
$gallery = Join-Path $site 'public' 'images' 'gallery'

if ($Source -and -not $Check) {
    $src = (Resolve-Path $Source).Path
    if ($src -ne (Resolve-Path $gallery).Path) {
        if (-not (Test-Path (Join-Path $src 'gallery.json'))) { throw "$src has no gallery.json: render the gallery first." }
        # every rendered PNG needs its WebP before anything in the tracked gallery folder is replaced
        $noWebp = @(Get-ChildItem $src -Filter *.png | Where-Object { -not (Test-Path (Join-Path $src ($_.BaseName + '-720.webp'))) } | ForEach-Object Name)
        if ($noWebp) { throw "the render lacks the 720 px WebP of: $($noWebp -join ', ') (render again with the current tests)" }
        Get-ChildItem $gallery -File | Where-Object { $_.Extension -in '.png', '.webp', '.json' } | Remove-Item
        Get-ChildItem $src -File | Where-Object { $_.Extension -eq '.png' -or $_.Name -like '*-720.webp' -or $_.Name -eq 'gallery.json' } | Copy-Item -Destination $gallery
    }
}

$shots = Get-Content (Join-Path $gallery 'gallery.json') -Raw | ConvertFrom-Json
$captions = Get-Content (Join-Path $site 'gallery-captions.json') -Raw | ConvertFrom-Json -AsHashtable
$order = 'Scanning', 'Discovery', 'Network Diagnostics', 'Network Services', 'Monitoring', 'Remote Management', 'System Administration', 'Calculators', 'Settings'
function Html([string] $s) { [System.Net.WebUtility]::HtmlEncode($s).Replace('&#39;', "'") }
function Slug([string] $s) { ($s.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-') }

$missing = @($shots | Where-Object { -not $captions[($_.file -replace '\.png$', '')] } | ForEach-Object file)
if ($missing) { throw "gallery-captions.json has no caption for: $($missing -join ', ')" }
$unknown = @($shots | Where-Object { $_.category -notin $order } | ForEach-Object category | Sort-Object -Unique)
if ($unknown) { throw "unknown gallery categories: $($unknown -join ', ')" }

$filters = @('<button type="button" aria-pressed="true" data-filter="all">All <span></span></button>')
$filters += $order | ForEach-Object { "<button type=`"button`" aria-pressed=`"false`" data-filter=`"$(Slug $_)`">$(Html $_) <span></span></button>" }
$items = foreach ($cat in $order) {
    foreach ($s in $shots | Where-Object category -eq $cat) {
        $stem = $s.file -replace '\.png$', ''
        $c = $captions[$stem]
        foreach ($f in "$stem.png", "$stem-720.webp") { if (-not (Test-Path (Join-Path $gallery $f))) { throw "missing image $f" } }
        @"
            <figure class="gitem" data-cat="$(Slug $cat)">
              <a href="public/images/gallery/$stem.png"><picture><source type="image/webp" srcset="public/images/gallery/$stem-720.webp"><img src="public/images/gallery/$stem.png" width="$($s.width)" height="$($s.height)" loading="lazy" decoding="async" alt="$(Html $c.alt)"></picture></a>
              <figcaption><strong>$(Html $c.title)</strong><span>$(Html $c.caption)</span></figcaption>
            </figure>
"@.Replace("`r`n", "`n").TrimEnd("`n")
    }
}
$block = "`n          <div class=`"filters`" role=`"group`" aria-label=`"Filter screenshots by category`" hidden>`n            " + ($filters -join "`n            ") +
    "`n          </div>`n          <p class=`"sr-only`" id=`"gallery-status`" role=`"status`"></p>`n          <div class=`"gallery`">`n" + ($items -join "`n") + "`n          </div>`n          "

$indexPath = Join-Path $site 'index.html'
$current = [IO.File]::ReadAllText($indexPath).Replace("`r`n", "`n")
$pattern = '(?s)(<!-- gallery:items -->).*?(<!-- /gallery:items -->)'
if ($current -notmatch $pattern) { throw 'index.html lacks the gallery:items markers' }
$html = [regex]::Replace($current, $pattern, { param($m) $m.Groups[1].Value + $block + $m.Groups[2].Value })
$count = @($shots).Count
$html = [regex]::Replace($html, '(<!-- gallery:count -->)\d+(<!-- /gallery:count -->)', "`${1}$count`${2}")

if ($Check) {
    if ($html -cne $current) { Write-Host 'website/index.html does not match the gallery: run ./scripts/website-gallery.ps1.'; exit 1 }
    Write-Host "Gallery matches: $count screenshots."
    return
}
[IO.File]::WriteAllText($indexPath, $html)
Write-Host "Gallery: $count screenshots."
