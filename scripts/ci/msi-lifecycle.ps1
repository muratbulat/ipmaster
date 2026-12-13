<#
.SYNOPSIS
  MSI lifecycle check (D-142), for a disposable Windows machine with administrator rights (the CI runner): never run it on a
  workstation. Installs -OldMsi (optional, e.g. the 0.10 MSI) then -Msi over it, checks the installed layout, repairs, and
  uninstalls; user data in %APPDATA%\IPMaster must survive every step.
#>
#Requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $Msi,
    [string] $OldMsi,
    [string] $LogDir = (Join-Path ([IO.Path]::GetTempPath()) 'ipmaster-msi-logs')
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $LogDir | Out-Null
$dir = Join-Path $env:ProgramFiles 'IPMaster'
function Invoke-Msi([string[]] $arguments, [string] $log) {
    $p = Start-Process msiexec.exe -ArgumentList ($arguments + @('/qn', '/norestart', '/l*v', (Join-Path $LogDir $log))) -Wait -PassThru
    if ($p.ExitCode -notin 0, 3010) { throw "msiexec $($arguments -join ' ') exited $($p.ExitCode) (log: $log)" }
}
$data = Join-Path $env:APPDATA 'IPMaster'
New-Item -ItemType Directory -Force $data | Out-Null
$keep = Join-Path $data 'msi-lifecycle-check.txt'
Set-Content $keep 'user data must survive install, upgrade, repair and uninstall'

$upgradeCode = '{E12D6F0A-B3D1-451F-873B-E44EFAD1FE0B}'
# no write access for Users, Authenticated Users, Everyone or Interactive on the folder or the exe (the exe may be run elevated)
function Assert-NotUserWritable([string] $path) {
    $writeBits = 0x2 -bor 0x4 -bor 0x10 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
    foreach ($rule in (Get-Acl $path).Access) {
        $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
        if ($rule.AccessControlType -eq 'Allow' -and $sid -in 'S-1-5-32-545', 'S-1-5-11', 'S-1-1-0', 'S-1-5-4' -and ([int64]$rule.FileSystemRights -band $writeBits)) {
            throw "$path grants $($rule.IdentityReference) $($rule.FileSystemRights)"
        }
    }
}
function Get-Installed { @((New-Object -ComObject WindowsInstaller.Installer).RelatedProducts($upgradeCode)) }
if ($OldMsi) {
    # the upgrade is the point of this step: an old MSI that does not install fails it (0.10 checks for the .NET 10 runtime)
    Invoke-Msi @('/i', $OldMsi) 'old.log'
    if (-not (Test-Path (Join-Path $dir 'IPMaster.exe'))) { throw 'the old MSI did not install IPMaster.exe' }
    "Old MSI installed: $(@(Get-ChildItem $dir -Recurse -File).Count) files"
}
Invoke-Msi @('/i', $Msi, 'DESKTOPSHORTCUT=1') 'install.log'
$files = @(Get-ChildItem $dir -Recurse -File | ForEach-Object { $_.FullName.Substring($dir.Length + 1) })
if (($files -join ',') -ne 'IPMaster.exe') { throw "installed files: $($files -join ', ') (expected IPMaster.exe only; an upgrade must remove the 0.10 documents)" }
$reg = Get-ItemProperty 'HKLM:\SOFTWARE\IPMaster' -ErrorAction SilentlyContinue
if ("$($reg.InstallDir)".TrimEnd('\') -ne $dir) { throw "HKLM\SOFTWARE\IPMaster InstallDir is '$($reg.InstallDir)', expected $dir" }
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\IPMaster.lnk'
if (-not (Test-Path $shortcut)) { throw "missing the Start Menu shortcut $shortcut" }
$v = & (Join-Path $dir 'IPMaster.exe') --cli /version
if ($LASTEXITCODE -ne 0 -or $v -notmatch '^IPMaster \d+\.\d+\.\d+') { throw "the installed executable did not run: $v" }
"Installed: $v, files: $($files -join ', ')"
Assert-NotUserWritable $dir; Assert-NotUserWritable (Join-Path $dir 'IPMaster.exe')
if ((Get-Installed).Count -ne 1) { throw "expected one installed IPMaster product, found: $((Get-Installed) -join ', ')" }
# the installed copy keeps user data out of Program Files (registry detection, D-142): run it, then look again
$scan = Join-Path ([IO.Path]::GetTempPath()) 'ipmaster-msi-scan.csv'
& (Join-Path $dir 'IPMaster.exe') --cli /auto:$scan /range:127.0.0.1 > $null 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $scan)) { throw "the installed program's loopback scan failed (exit $LASTEXITCODE)" }
Remove-Item $scan
$after = @(Get-ChildItem $dir -Recurse -File | ForEach-Object { $_.FullName.Substring($dir.Length + 1) })
if (($after -join ',') -ne 'IPMaster.exe') { throw "running the installed program wrote into its folder: $($after -join ', ')" }

Remove-Item (Join-Path $dir 'IPMaster.exe') -Force
Invoke-Msi @('/fa', $Msi) 'repair.log'
if (-not (Test-Path (Join-Path $dir 'IPMaster.exe'))) { throw 'repair did not restore IPMaster.exe' }
'Repaired'

Invoke-Msi @('/x', $Msi) 'uninstall.log'
if (Test-Path (Join-Path $dir 'IPMaster.exe')) { throw 'uninstall left IPMaster.exe' }
if (Test-Path 'HKLM:\SOFTWARE\IPMaster') { throw 'uninstall left HKLM\SOFTWARE\IPMaster' }
if (Test-Path $shortcut) { throw 'uninstall left the Start Menu shortcut' }
if ((Get-Installed).Count -ne 0) { throw 'uninstall left an IPMaster product registered' }
if (-not (Test-Path $keep)) { throw 'user data in %APPDATA%\IPMaster was removed' }
Remove-Item $keep
'Uninstalled; user data kept'

# a custom INSTALLFOLDER under a parent where every user may write (like the root of a data drive): the installed folder
# must not inherit that
$parent = Join-Path $env:SystemDrive 'ipmaster-msi-custom'
New-Item -ItemType Directory -Force $parent | Out-Null
$acl = Get-Acl $parent
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]'S-1-5-11', 'Modify', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
Set-Acl $parent $acl
$custom = Join-Path $parent 'IPMaster'
Invoke-Msi @('/i', $Msi, "INSTALLFOLDER=$custom\") 'custom.log'
if (-not (Test-Path (Join-Path $custom 'IPMaster.exe'))) { throw "the custom INSTALLFOLDER $custom has no IPMaster.exe" }
Assert-NotUserWritable $custom; Assert-NotUserWritable (Join-Path $custom 'IPMaster.exe')
Invoke-Msi @('/x', $Msi) 'custom-uninstall.log'
Remove-Item -Recurse -Force $parent
'Custom folder: not writable by standard users'
exit 0 # the last native command's exit code must not decide the step
