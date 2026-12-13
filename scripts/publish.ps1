<#
.SYNOPSIS
  Builds the IPMaster release packages (D-142): one self-contained executable per platform (GUI and CLI, no .NET to install).
.DESCRIPTION
  Output (relative to -Root, default <repo>/artifacts):
    release/<rid>/                                  the published program: IPMaster.exe, IPMaster or IPMaster.app
    packages/IPMaster-<version>-win-<arch>-portable.exe   Windows: the executable itself, run from anywhere
    packages/IPMaster-<version>-win-<arch>-setup.msi      Windows: installs IPMaster.exe only (-Format InstallerMSI or All)
    packages/IPMaster-<version>-<linux|osx>-<arch>.tar.gz Linux and macOS: the executable (0755) or the unsigned IPMaster.app
    packages/SHA256SUMS.txt                               every package of this version
  Packages hold only the program. Third-party notices are embedded in it (Help → Third-party notices, --cli /notices); the
  licence, notices and source are on GitHub (D-142). Single-file, ReadyToRun and compressed; native libraries are extracted
  at first run where the runtime needs them. The executable built for this machine's platform is run with --cli /version.
  Signing (optional, Windows): set IPMASTER_SIGN_THUMBPRINT (a certificate in the user or machine store) or IPMASTER_SIGN_PFX
  and IPMASTER_SIGN_PFX_PASSWORD, and IPMASTER_SIGN_TIMESTAMP (an RFC 3161 URL); signtool.exe signs IPMaster.exe before
  it is packaged and the MSI after. Without them the packages are unsigned, and the script says so.
.EXAMPLE
  ./scripts/publish.ps1                                   # win-x64 and win-arm64 portable executables
  ./scripts/publish.ps1 -Runtimes win-x64 -Format All      # the executable and the MSI
  ./scripts/publish.ps1 -All                              # every supported RID, with the Windows MSIs
  Refuses to replace a release folder that holds settings or history written by running the program there, unless
  -DiscardUserData is given. User data is never packaged.
#>
#Requires -Version 7.0
param(
    [string[]] $Runtimes = @('win-x64', 'win-arm64'),
    [switch] $All,
    [string] $Configuration = 'Release',
    [string] $Root = (Join-Path $PSScriptRoot '..' 'artifacts'),
    [ValidateSet('Packages', 'InstallerMSI', 'All')] [string] $Format = 'Packages',
    [switch] $DiscardUserData,
    # stable: the build checks GitHub for newer stable releases automatically (D-141); only release builds pass it
    [ValidateSet('dev', 'stable')] [string] $Channel = 'dev'
)
$ErrorActionPreference = 'Stop'
# absolute: the MSI project resolves relative paths against its own folder, not the caller's
$Root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Root)
if ($All) {
    $Runtimes = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')
    if (-not $PSBoundParameters.ContainsKey('Format')) { $Format = 'All' }
}
$buildMsi = $Format -ne 'Packages'
$buildArchives = $Format -ne 'InstallerMSI'
if (-not $buildArchives) {
    $Runtimes = @($Runtimes | Where-Object { $_ -like 'win-*' })
    if ($Runtimes.Count -eq 0) { throw 'InstallerMSI needs a Windows runtime (win-x64 or win-arm64).' }
}
$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
$version = ([xml](Get-Content (Join-Path $repo 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$releaseRoot = Join-Path $Root 'release'
$packages = Join-Path $Root 'packages'
New-Item -ItemType Directory -Force $releaseRoot, $packages | Out-Null
# packages of this version in the layout of releases up to 0.10 would otherwise be checksummed and uploaded next to the new ones
Get-ChildItem $packages -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "IPMaster-$version-*" -and ($_.Extension -eq '.zip' -or $_.Name -like '*-setup-framework-dependent.msi' -or $_.Name -like '*-portable.tar.gz') } | Remove-Item -Force

# Files the portable app writes next to itself (settings with encrypted credentials, history DB, lock/journal files).
# They belong to whoever ran the build from this folder: never delete them silently, never ship them in an archive.
$userDataPatterns = @('ipmaster.settings.json*', 'ipmaster.history.db*', 'ipmaster.paths.db*', 'ipmaster.update-check')
function Get-UserData([string] $dir) {
    if (-not (Test-Path $dir)) { return @() }
    @(Get-ChildItem $dir -Recurse -File | Where-Object { $n = $_.Name; $userDataPatterns | Where-Object { $n -like $_ } })
}

# Authenticode (D-142), only when a certificate is configured; never a self-signed or test certificate in a release.
$signConfigured = $env:IPMASTER_SIGN_TIMESTAMP -and ($env:IPMASTER_SIGN_THUMBPRINT -or $env:IPMASTER_SIGN_PFX)
function Invoke-Sign([string] $file) {
    if (-not $signConfigured) { return }
    $signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    if (-not $signtool) {
        $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue | Sort-Object FullName | Select-Object -Last 1 -ExpandProperty FullName
    }
    if (-not $signtool) { throw 'signing is configured but signtool.exe was not found (Windows SDK)' }
    $cert = if ($env:IPMASTER_SIGN_THUMBPRINT) { @('/sha1', $env:IPMASTER_SIGN_THUMBPRINT) } else { @('/f', $env:IPMASTER_SIGN_PFX, '/p', $env:IPMASTER_SIGN_PFX_PASSWORD) }
    & $signtool sign /fd SHA256 /td SHA256 /tr $env:IPMASTER_SIGN_TIMESTAMP /d IPMaster /du https://github.com/muratbulat/ipmaster @cert $file | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signing failed: $file" }
    & $signtool verify /pa $file | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "the signature does not verify: $file" }
}
if (-not $signConfigured) { Write-Host 'Signing: not configured; the Windows executables and MSIs are unsigned.' }
# .tar.gz with explicit modes: executables 0755, everything else 0644.
function Write-TarGz([string] $sourceDir, [string] $prefix, [string] $archive, [string[]] $executables) {
    if (Test-Path $archive) { Remove-Item $archive }
    $fs = [System.IO.File]::Create($archive)
    try {
        $gz = [System.IO.Compression.GZipStream]::new($fs, [System.IO.Compression.CompressionLevel]::Optimal)
        $tar = [System.Formats.Tar.TarWriter]::new($gz, [System.Formats.Tar.TarEntryFormat]::Pax, $false)
        try {
            $base = (Resolve-Path $sourceDir).Path.TrimEnd('\', '/')
            $d0 = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, "$prefix/")
            $d0.Mode = [System.IO.UnixFileMode]493   # 0755
            $tar.WriteEntry($d0)
            foreach ($d in Get-ChildItem $base -Recurse -Directory | Sort-Object FullName) {
                $rel = $d.FullName.Substring($base.Length + 1).Replace('\', '/')
                $e = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, "$prefix/$rel/")
                $e.Mode = [System.IO.UnixFileMode]493
                $tar.WriteEntry($e)
            }
            foreach ($f in Get-ChildItem $base -Recurse -File | Sort-Object FullName) {
                $rel = $f.FullName.Substring($base.Length + 1).Replace('\', '/')
                $e = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, "$prefix/$rel")
                $e.Mode = if ($executables -contains $rel) { [System.IO.UnixFileMode]493 } else { [System.IO.UnixFileMode]420 } # 0755 / 0644
                $e.ModificationTime = $f.LastWriteTimeUtc
                $stream = [System.IO.File]::OpenRead($f.FullName)
                try { $e.DataStream = $stream; $tar.WriteEntry($e) } finally { $stream.Dispose() }
            }
        }
        finally { $tar.Dispose(); $gz.Dispose() }
    }
    finally { $fs.Dispose() }
}

# MSI from the self-contained executable (D-105, D-142): it installs IPMaster.exe only. Windows Installer versions are major.minor.build (<256.<256.<65536):
# a prerelease suffix is dropped, so 1.2.3-beta and 1.2.3 map to the same MSI version.
function Build-Msi([string] $rid, [string] $payload) {
    $msiVersion = ($version -split '[-+]')[0]
    $parts = @($msiVersion.Split('.') | ForEach-Object { [int]$_ })
    if ($parts.Count -ne 3 -or $parts[0] -gt 255 -or $parts[1] -gt 255 -or $parts[2] -gt 65535) { throw "version $version cannot be a Windows Installer version" }
    $platform = $rid.Substring(4) # x64 / arm64
    $name = "IPMaster-$version-$rid-setup"
    $out = Join-Path $Root 'obj' 'msi' $rid
    dotnet build (Join-Path $repo 'scripts/installer/msi/IPMaster.Installer.wixproj') -c Release -p:ProductVersion=$msiVersion -p:InstallerPlatform=$platform `
        "-p:PayloadDir=$payload" "-p:OutputName=$name" "-p:OutputPath=$out\" "-p:IntermediateOutputPath=$(Join-Path $out 'obj')\"
    if ($LASTEXITCODE -ne 0) { throw "MSI build failed ($rid)" }
    $msi = Join-Path $packages "$name.msi"
    Copy-Item (Join-Path $out "$name.msi") $msi -Force
    Invoke-Sign $msi
    # read the package back: its ProductVersion must be the one asked for
    $wi = New-Object -ComObject WindowsInstaller.Installer
    $db = $wi.OpenDatabase((Resolve-Path $msi).Path, 0)
    $view = $db.OpenView("SELECT Value FROM Property WHERE Property='ProductVersion'")
    $view.Execute()
    $actual = $view.Fetch().StringData(1)
    $view.Close()
    [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($db)
    if ($actual -ne $msiVersion) { throw "MSI ProductVersion is $actual, expected $msiVersion" }
    Write-Host "MSI:      $((Resolve-Path $msi).Path) ($([math]::Round((Get-Item $msi).Length / 1MB, 1)) MB, version $actual)"
}

$hostRid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier -replace '^(win|linux|osx)[^-]*-', '$1-'
foreach ($rid in $Runtimes) {
    $dest = Join-Path $releaseRoot $rid
    foreach ($old in @($dest, "$dest-portable")) { # -portable: the folder name of releases up to 0.10
        $data = Get-UserData $old
        if ($data.Count -gt 0 -and -not $DiscardUserData) {
            throw "$old contains user data from running the program there ($(($data | ForEach-Object Name) -join ', ')). Move it elsewhere, or pass -DiscardUserData to delete it."
        }
        if (Test-Path $old) { Remove-Item -Recurse -Force $old }
    }
    $bin = if ($rid -like 'osx-*') { Join-Path $dest 'IPMaster.app' 'Contents' 'MacOS' } else { $dest }
    dotnet publish (Join-Path $repo 'src/IPMaster.Desktop') -c $Configuration -r $rid --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
        -p:PublishReadyToRun=true -p:EnableCompressionInSingleFile=true "-p:IpmUpdateChannel=$Channel" `
        -o $bin
    if ($LASTEXITCODE -ne 0) { throw "publish failed ($rid)" }
    # third-party native symbol files (SkiaSharp, HarfBuzz) are not needed at run time and add ~100 MB
    Get-ChildItem $dest -Recurse -Filter *.pdb | Remove-Item -Force
    $exe = if ($rid -like 'win-*') { 'IPMaster.exe' } else { 'IPMaster' }
    $exePath = Join-Path $bin $exe
    if (-not (Test-Path $exePath)) { throw "missing $exe in $bin" }
    # the package is the program only: anything else the publish left (docs, extra executables) is an error
    $extra = @(Get-ChildItem $bin -File | Where-Object { $_.Name -ne $exe })
    if ($extra.Count -gt 0) { throw "unexpected files next to ${exe}: $(($extra | ForEach-Object Name) -join ', ')" }
    if ($rid -eq $hostRid) {
        $v = & $exePath --cli /version
        if ($LASTEXITCODE -ne 0 -or $v -notmatch '^IPMaster \d+\.\d+\.\d+') { throw "the published executable did not run: $v" }
        Write-Host "Checked: $v"
    }

    if ($rid -like 'win-*') {
        Invoke-Sign $exePath
        if ($buildArchives) {
            $portable = Join-Path $packages "IPMaster-$version-$rid-portable.exe"
            Copy-Item $exePath $portable -Force
            Write-Host "Package:  $((Resolve-Path $portable).Path) ($([math]::Round((Get-Item $portable).Length / 1MB, 1)) MB)"
        }
        if ($buildMsi) { Build-Msi $rid $dest }
        continue
    }

    if ($rid -like 'osx-*') {
        $contents = Join-Path $dest 'IPMaster.app' 'Contents'
        New-Item -ItemType Directory -Force (Join-Path $contents 'Resources') | Out-Null
        Copy-Item (Join-Path $repo 'src' 'IPMaster.Desktop' 'Assets' 'ipmaster.png') (Join-Path $contents 'Resources')
        @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>IPMaster</string>
  <key>CFBundleDisplayName</key><string>IPMaster</string>
  <key>CFBundleIdentifier</key><string>app.ipmaster.desktop</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleExecutable</key><string>IPMaster</string>
  <key>CFBundleIconFile</key><string>ipmaster.png</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
"@ | Set-Content -Encoding utf8NoBOM (Join-Path $contents 'Info.plist')
        $execs = @('IPMaster.app/Contents/MacOS/IPMaster')
    }
    else {
        $execs = @('IPMaster')
    }

    $archive = Join-Path $packages "IPMaster-$version-$rid.tar.gz"
    Write-TarGz $dest "IPMaster-$version-$rid" $archive $execs
    Write-Host "Package:  $((Resolve-Path $archive).Path) ($([math]::Round((Get-Item $archive).Length / 1MB, 1)) MB)"
}
# checksums of every package of this version (archives and MSIs), for the release page
$sums = @(Get-ChildItem $packages -File | Where-Object { $_.Name -like "IPMaster-$version-*" -and $_.Extension -in '.exe', '.gz', '.msi' } | Sort-Object Name)
if ($sums.Count -gt 0) {
    $sums | ForEach-Object { "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)" } |
        Set-Content -Encoding utf8NoBOM (Join-Path $packages 'SHA256SUMS.txt')
    Write-Host "Checksums: $((Resolve-Path (Join-Path $packages 'SHA256SUMS.txt')).Path)"
}
