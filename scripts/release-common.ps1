# Shared by release-dev.ps1 and release-main.ps1 (D-139): both channels use the same source checks, the same quality checks
# and the same packaging engine (publish.ps1, Release configuration). Dot-source it; it defines functions only.
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$script:Repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Invoke-Git {
    $out = & git -C $script:Repo @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed (exit $LASTEXITCODE)." }
    $out
}

function Get-ProjectVersion {
    ([xml](Get-Content (Join-Path $script:Repo 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}

# The checkout must be the channel's branch, committed, and identical to origin; the version must be a stable X.Y.Z.
function Assert-ReleaseSource([string] $Branch) {
    $current = Invoke-Git branch --show-current
    if ($current -ne $Branch) { throw "This channel builds only from '$Branch'; the checkout is on '$current'." }
    if (Invoke-Git status --porcelain --untracked-files=no) { throw 'Commit or discard the changes first: packages are built from a committed state.' }
    Invoke-Git fetch --quiet origin $Branch | Out-Null
    $commit = Invoke-Git rev-parse HEAD
    $remote = Invoke-Git rev-parse "origin/$Branch"
    if ($commit -ne $remote) { throw "'$Branch' ($commit) differs from origin/$Branch ($remote): pull or push first." }
    $version = Get-ProjectVersion
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$version' in Directory.Build.props is not a stable X.Y.Z version; pre-releases are not used." }
    [pscustomobject]@{ Branch = $Branch; Commit = $commit; Version = $version }
}

# The CI gates, in the same order for both channels: build (warnings are errors), formatting, the full test suite.
function Invoke-QualityChecks {
    Push-Location $script:Repo
    try {
        dotnet build IPMaster.slnx -c Release
        if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
        dotnet format IPMaster.slnx --verify-no-changes
        if ($LASTEXITCODE -ne 0) { throw 'The formatting check failed: run dotnet format IPMaster.slnx.' }
        dotnet test --project tests/IPMaster.Tests -c Release --no-build --timeout 20m
        if ($LASTEXITCODE -ne 0) { throw 'The tests failed.' }
    }
    finally { Pop-Location }
}

# publish.ps1 (every package and SHA256SUMS.txt), then the CycloneDX SBOM, listed in SHA256SUMS.txt like the release workflow does.
function Invoke-Packaging([string] $Root, [string] $Version, [string[]] $Runtimes, [switch] $DiscardUserData, [string] $Channel = 'dev') {
    $publish = @{ Root = $Root; DiscardUserData = $DiscardUserData; Channel = $Channel }
    if ($Runtimes) { $publish.Runtimes = $Runtimes } else { $publish.All = $true }
    & (Join-Path $PSScriptRoot 'publish.ps1') @publish | Out-Host # the function returns only the packages folder
    if (-not $?) { throw 'Packaging failed.' }

    $packages = Join-Path $Root 'packages'
    $tools = Join-Path $script:Repo 'artifacts' 'tools'
    $cyclone = Join-Path $tools ($IsWindows ? 'dotnet-CycloneDX.exe' : 'dotnet-CycloneDX')
    if (-not (Test-Path $cyclone)) {
        dotnet tool install CycloneDX --version 6.3.2 --tool-path $tools | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Installing the SBOM tool failed.' }
    }
    $name = "IPMaster-$Version-sbom.cdx.json"
    & $cyclone (Join-Path $script:Repo 'src/IPMaster.Desktop/IPMaster.Desktop.csproj') -o $packages -fn $name -F Json -sn IPMaster -sv $Version -t | Out-Host
    $sbom = Join-Path $packages $name
    if (-not (Test-Path $sbom)) { throw 'The SBOM was not written.' }
    $sums = Join-Path $packages 'SHA256SUMS.txt'
    $lines = @(if (Test-Path $sums) { Get-Content $sums | Where-Object { $_ -notmatch "  $([regex]::Escape($name))$" } })
    $lines + "$((Get-FileHash $sbom -Algorithm SHA256).Hash.ToLowerInvariant())  $name" | Set-Content -Encoding utf8NoBOM $sums
    $packages
}
