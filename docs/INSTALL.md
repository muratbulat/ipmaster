# Installing IPMaster

Downloads: the [latest release](https://github.com/muratbulat/ipmaster/releases/latest) or <https://getipmaster.xyz/#download>.
From 0.11 every package is self-contained: no .NET runtime to install.

## Packages

| Platform | Package | Use |
|---|---|---|
| Windows 10/11 x64, Arm64 | `IPMaster-<version>-win-<arch>-portable.exe` | The program itself. Save it anywhere (a tools folder, a USB drive) and run it. |
| Windows 10/11 x64, Arm64 | `IPMaster-<version>-win-<arch>-setup.msi` | Installs `IPMaster.exe` for all users in `Program Files\IPMaster` with a Start Menu entry. |
| Linux x64, Arm64 | `IPMaster-<version>-linux-<arch>.tar.gz` | The `IPMaster` executable: `tar -xzf …` and run `./IPMaster`. |
| macOS Apple silicon, Intel | `IPMaster-<version>-osx-<arch>.tar.gz` | `IPMaster.app`, unsigned and not notarised: open it with Control-click → Open. |

Releases up to 0.10 used ZIP archives, a second framework-dependent flavour and a framework-dependent MSI
(`…-setup-framework-dependent.msi`, which needs the .NET 10 runtime); their files are unchanged on their release pages.

One executable is both the desktop application and the command line (`IPMaster --cli /help`). The licence, the
third-party notices and the build's source commit are inside it: Help → Third-party notices, or `IPMaster --cli /notices`.

## Verify a download

Compare the file's SHA-256 with its line in the release's `SHA256SUMS.txt`:

```powershell
Get-FileHash .\IPMaster-<version>-win-x64-portable.exe -Algorithm SHA256     # Windows PowerShell
sha256sum -c --ignore-missing SHA256SUMS.txt                                 # Linux and macOS
```

Releases from 0.11 also carry signed build provenance, which shows that GitHub Actions built the file from this
repository's tagged source ([GitHub CLI](https://cli.github.com/) needed):

```powershell
gh attestation verify IPMaster-<version>-win-x64-portable.exe -R muratbulat/ipmaster --signer-workflow muratbulat/ipmaster/.github/workflows/release.yml
```

The Windows packages are not code-signed unless the release notes say so. Windows SmartScreen may ask before the first
start: choose **More info → Run anyway** only for a file whose checksum matches. An antivirus detection of a matching file
is most likely a false positive; report it to the vendor and open an issue.

## Windows Installer (MSI)

```powershell
msiexec /i IPMaster-<version>-win-x64-setup.msi                         # interactive
msiexec /i IPMaster-<version>-win-x64-setup.msi /qn /norestart          # silent
msiexec /i IPMaster-<version>-win-x64-setup.msi /qn DESKTOPSHORTCUT=1   # with a desktop shortcut
msiexec /i IPMaster-<version>-win-x64-setup.msi /qn INSTALLFOLDER="D:\Apps\IPMaster"
msiexec /x IPMaster-<version>-win-x64-setup.msi /qn /norestart          # silent uninstall
```

The MSI is per-machine (administrator rights), installs only `IPMaster.exe`, runs no custom actions or helper programs and
downloads nothing. It supports repair and major upgrades, including from the 0.10 MSI; a newer installed version is never
replaced by an older MSI (uninstall it first). It records its folder in `HKLM\SOFTWARE\IPMaster` (`InstallDir`), by which the
program knows it is installed.

## Settings and data

| Copy | Settings, history and logs |
|---|---|
| Portable | Next to the executable when that folder is writable, otherwise `%APPDATA%\IPMaster` (Windows) or `~/.config/IPMaster` (Linux, macOS; `$XDG_CONFIG_HOME` when set) |
| Installed (MSI) | `%APPDATA%\IPMaster`, kept on uninstall and upgrade |

`IPMASTER_CONFIG_DIR` overrides the folder for both.

## Updates

From 0.11, release builds of the desktop application check GitHub for a newer stable release at most once a day and show a notice
with **Download update** (opens the release page) and **Skip this version**. Nothing is downloaded or installed
automatically; turn the check off under Help → Automatically check for updates. The command line never checks.

## Optional components

- Npcap (Windows) or libpcap: packet-capture features (passive discovery, LLDP/CDP capture).
- Nmap, Python, iperf3 or iperf2: their query types and tools, detected on the PATH or set in Options.
