# External tools

IPMaster is portable and ships no third-party programs. Some features use programs, drivers or Windows components that
are already on the computer. **Options → External Tools Manager…** lists them. For each one it shows the status, the
version, where it was found and which features need it. It also offers Browse…, Install… (where a verified package
exists) and a link to the official website.

## What IPMaster uses

| Tool | Needed by | Detection | Install route (Windows) |
|---|---|---|---|
| Nmap | Nmap queries (Remote Query Manager) | saved path, `Program Files (x86)\Nmap`, PATH, WinGet list; `nmap --version` | official installer `nmap-7.993-setup.exe` from nmap.org (SHA-256 checked, runs in its own window, needs admin); WinGet `Insecure.Nmap` only when it is as new |
| Python 3 | Python queries | saved path, python.org install folders, PATH, WinGet list; `python --version` | WinGet `Python.Python.3.14` (Python Software Foundation) |
| iperf3 | iPerf Network Performance | saved path, PATH; `-v` through the iPerf service | manual: ESnet does not support Windows; optional there when iperf2 is available |
| iperf2 | iPerf Network Performance | saved path, PATH, IPMaster's tools folder; `-v` | official `iperf-2.2.2-win64.exe` from sourceforge.net/projects/iperf2 (SHA-256 checked), kept in `%LOCALAPPDATA%\IPMaster\tools\iperf2`; no admin |
| Npcap / libpcap | Device IP Discovery capture, raw ARP sweep, Find Duplicate IP Addresses | `npcap` service key, `AdminOnly` option, `System32\Npcap\wpcap.dll`, driver version, device listing | manual only (npcap.com) |
| WinGet | WinGet Manager, the Install buttons | `winget --version` | manual: App Installer from the Microsoft Store |
| PowerShell | PowerShell queries | Windows PowerShell file version; `pwsh --version` elsewhere | part of Windows |
| Windows Script Host | VBScript/JScript queries | `cscript.exe`, `vbscript.dll`, policy | part of Windows (VBScript is an optional feature) |
| gpresult | Group Policy Viewer | file version | part of Windows |
| netsh | Wi-Fi link quality in monitoring | file version | part of Windows |

The catalog contains nothing else. SSH uses the bundled SSH.NET library, not `ssh.exe`. Ncat is not used. The native
libraries bundled with the app (SkiaSharp, HarfBuzz, SQLite) and the NuGet packages are not listed: they cannot be
installed or missing.

## Detection

Checks run only when you open the window or press Check or Check All. Nothing runs at start-up or in the background. A
candidate counts only if its version command answers as that tool. The check uses an argument list, a 5-second limit
(10 seconds for iPerf) and at most 16 KB of output. The file name alone never counts. No Python script and no pip
command is ever run.

* The Microsoft Store `python.exe` placeholder (App Execution Alias) is reported as **Not installed**.
* Nmap being installed does not mean Npcap works. Npcap has its own row.
* If several copies are found, the first one in detection order is used and the others are listed.

Statuses:

| Status | Meaning |
|---|---|
| Ready | The tool works and is the newest verified release (or no release is pinned for it). |
| Update available | The tool works, but a newer verified official release exists. **Update…** is in its details. |
| Installation available | The tool was not found, and IPMaster can install it (official download or WinGet). |
| Manual installation required | The tool was not found, and you install it yourself (Npcap, iperf3, Linux and macOS). |
| Not installed | A Windows component is missing. |
| Installation failed | The last install did not leave a working copy. The details say why. |
| Incompatible | Wrong program or version, for example Python 2. |
| Not configured | Installed, but the feature cannot see it: it is not on IPMaster's PATH, or the saved path is gone. **Use This Path** fixes it. |
| Admin required | Npcap is restricted to administrators. |
| Install unavailable | For example, Windows Script Host is disabled by policy. |
| Detection failed | The check timed out, or Npcap is registered but lists no devices. |
| Unsupported platform | The tool is not used on this operating system. |

Installation status and version currency are separate: a working but outdated copy is never shown as Ready. Each
IPMaster release pins the newest official release it verified (Nmap 7.993 and iperf2 2.2.2 in this build). A newer
upstream release appears only after the pin is updated.

## Custom paths

Browse… checks the chosen file. If it really is the tool, its path is saved in the setting the feature already reads:

* `queries.nmap.executablePath`
* `queries.pythonPath`
* `tools.iperfExecutable` (iperf3)
* `tools.iperf2Executable` (new)

The feature uses the new path at once. PATH is not changed and no administrator rights are needed. Settings files
written before this change keep working: an iperf2 path saved in `iperfExecutable` is still recognised.

## Installing

* **Install…** (or **Update…**) compares the routes first. For Nmap, the WinGet package is used only when it is at
  least as new as the pinned official release; otherwise the official installer is used and the confirmation says why.
  The confirmation shows the tool, publisher, version, source, what it replaces, destination, administrator needs and
  licence. Nothing happens before you confirm. A working copy is never downgraded or reinstalled.
* **Official downloads** come from the project's HTTPS address. IPMaster checks the size and the SHA-256 that the
  project publishes before it saves or runs the file. A file that does not match is deleted and never run.
  * Nmap: the official installer opens its own window, where you choose the options and approve the Windows prompt.
    It is never run silently: silent installation is only for Nmap OEM. It offers Npcap as a separate component under
    the Npcap licence; IPMaster still checks Npcap on its own row. The installer file is deleted after it ends.
  * iperf2: the program is saved under its upstream name in `%LOCALAPPDATA%\IPMaster\tools\iperf2`, and its path is
    saved for the iPerf window. No administrator rights, no PATH change. **Remove IPMaster Copy** deletes only the
    files IPMaster downloaded there, and only if they did not change.
* **WinGet installs** run through the WinGet Manager's service: `--exact --source winget --disable-interactivity`.
  WinGet checks the installer's SHA-256 against its manifest. Agreements are accepted only if you tick the box.
* One installer runs at a time and is never stopped. Afterwards the tool is checked again. If it is installed but not
  on IPMaster's PATH, its path is saved. If it still does not work, the row shows **Installation failed**.
* **Install Missing…** first shows a preflight with separate sections: install (and what needs admin), manual action
  required, unavailable, updates available, and skipped. Working tools and Windows components are never installed.
  Updates are listed but never run by Install Missing: use **Update…** in each tool's details. After you continue, it
  installs the tools in order and shows each one as pending, running, done, skipped, failed or cancelled. Cancel stops
  before the next installer starts. A failure does not stop the tools that come after it. The final summary never
  says the job is complete while failed or manual steps remain, and it counts the available updates.

## Npcap licensing

The Npcap free licence limits use and forbids redistribution without an OEM licence. IPMaster therefore never bundles,
downloads or silently installs Npcap, and never replaces a working installation. Install it yourself from
https://npcap.com/#download.

## Platforms

On Linux and macOS, WinGet and the Windows components are hidden. Every install is manual through the package manager
(nmap, python3, iperf3, iperf, libpcap, pwsh). Packet capture needs root or CAP_NET_RAW.

## Verification

The automated tests (`ExternalToolsTests.cs`) use scripted processes, a fake WinGet, a fake iPerf service and fixture
downloads with their own pinned hashes. No real download or installer runs in the tests. Still open on a real machine:
the official Nmap installer and the iperf2 download through the window, WinGet installs of Python, Npcap with and
without admin-only mode, VBScript removed.
