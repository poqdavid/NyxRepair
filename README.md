<p align="center">
  <img src="docs/images/icon.png" width="128" height="128" alt="NyxRepair icon">
</p>

<h1 align="center">NyxRepair</h1>

<p align="center">
  <strong>Finds and fixes what breaks Windows updates.</strong>
</p>

<p align="center">
  <a href="https://github.com/poqdavid/NyxRepair/actions/workflows/build.yml"><img src="https://github.com/poqdavid/NyxRepair/actions/workflows/build.yml/badge.svg" alt="Build"></a>
  <a href="https://github.com/poqdavid/NyxRepair/releases"><img src="https://img.shields.io/github/v/release/poqdavid/NyxRepair?include_prereleases&sort=semver&color=6B4EFF" alt="Release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0-6B4EFF" alt="License: GPL-3.0"></a>
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/UI-Avalonia-8B6CFF" alt="Avalonia">
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4" alt="Windows 10 and 11">
  <img src="https://img.shields.io/badge/arch-x64%20%7C%20ARM64%20%7C%20x86-2B1D86" alt="x64, ARM64 and x86">
</p>

<p align="center">
  <a href="#-download">Download</a> ·
  <a href="#-what-it-checks">What it checks</a> ·
  <a href="#-what-it-fixes">What it fixes</a> ·
  <a href="#-how-it-stays-safe">Safety</a> ·
  <a href="#-command-line">Command line</a> ·
  <a href="#-building">Building</a> ·
  <a href="#-donate">Donate</a>
</p>

---

When a cumulative update, an optional feature or a language pack fails with codes like
`0x800f0993`, `0x800736b3`, `0x80073701` or `0x800f081f`, the cause is usually a small piece
of damage in the component store (WinSxS and its records in `HKLM\COMPONENTS`): a missing
manifest, a missing hold record, a checkpoint file that was never written. DISM RestoreHealth
often can't repair these, because it trips over the same missing pieces.

NyxRepair reads the CBS logs and the component store, tells you in plain words what it
found, and can repair the specific problems you pick. Every repair shows exactly what it will
do first, keeps a backup, and records what it changed so it can be undone.

## ✨ Highlights

- 🔍 **Plain-words diagnosis.** 17 checks across pending restarts, update services and policies, the CBS logs and the component store, each finding explained.
- 🎯 **Targeted repairs.** Pick the findings you want fixed; nothing else is touched.
- 📋 **Plan before change.** Every fix shows what it will write and where, and refuses to do half a job.
- ↩️ **Backups and undo.** Every change is journaled as it happens and can be rolled back.
- 🖥️ **App and command line.** A desktop app (Avalonia, .NET 10) and `nyxrepair-cli` for scripts and remote sessions.
- 🌐 **Ready for translation.** All the text is in one `.resx` file; see [Text and translations](docs/how-it-works.md#text-and-translations).
- 🧩 **x64, ARM64 and x86** builds, self-contained or framework-dependent.

## 📥 Download

Builds are on the [Releases](https://github.com/poqdavid/NyxRepair/releases) page. Each zip
has `NyxRepair.exe` (the app) and `nyxrepair-cli.exe` (the command line), in four kinds for
each of 64-bit (`win-x64`), ARM64 (`win-arm64`) and 32-bit (`win-x86`) Windows:

| Zip ends in | What it is | Needs .NET |
| --- | --- | :---: |
| `selfcontained-singlefile` | Two exes and nothing else. Biggest download. | No |
| `selfcontained` | The same with .NET's files next to the exes instead of inside them. | No |
| `framework-singlefile` | Two small exes. | [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) |
| `framework` | Small exes with their libraries next to them. | .NET 10 Runtime |

> [!TIP]
> Not sure which one? Take `win-x64-selfcontained-singlefile`.

Pick the build that matches Windows:

| Build | For |
| --- | --- |
| 💻 **x64** | Ordinary 64-bit Windows. |
| 📱 **ARM64** | Windows on ARM (Snapdragon and other ARM laptops). The x64 build also runs there under emulation, but the servicing stack's own delta engine is ARM64 only, so rebuilding checkpoint files may not work from it; the Overview page flags the mismatch. |
| 🕰️ **x86** | 32-bit Windows 10 only. On 64-bit Windows a 32-bit program gets its own copy of System32 and of part of the registry, so it would look at the wrong servicing state; the 32-bit build says so and refuses to run there. |

The framework builds need the .NET 10 Runtime for the same architecture (the plain .NET
Runtime is enough; NyxRepair doesn't use the Windows Desktop Runtime).

Every push also builds all twelve as artifacts of the GitHub Actions run.

## 🔍 What it checks

| | Check | What it looks for |
| :---: | --- | --- |
| 🔄 | Pending restart | RebootPending, PackagesPending, `pending.xml`, Windows Update waiting for a restart |
| 💾 | Free space on the system drive | Too little room for updates to unpack |
| 🗂️ | Free space on the EFI system partition | A nearly full ESP, which fails updates late with `0x800f0922` |
| 📀 | Leftover image mounts | Broken or forgotten DISM mounts |
| ⚙️ | Update services | Windows Update, BITS, Cryptographic Services, Windows Modules Installer and friends disabled |
| 📜 | Update policies and pauses | WSUS servers, blocked Windows Update access, repair source policies, pauses |
| ❌ | Recent update failures | Installs that failed in the last 30 days and haven't succeeded since, with the error explained |
| 🚩 | Cumulative update reinstall flags | `LCUReoffer` / `DeepReoffer` left set |
| ⏳ | Packages left half done | Packages stuck pending, staging or partially installed |
| 🗃️ | Component store records | Staged marks without their hold, held deployments and component records without a manifest |
| 🧾 | Last component store transaction | The operation list of the last commit and, if it failed, which hold records it couldn't find (`0x800736b3`) |
| 💧 | Files CBS couldn't build | "Could not find a path to hydrate" failures (`0x800f0993`) |
| 🧩 | Components CBS couldn't find | "Could not find ... in package" failures (`0x800f081f`) still missing from the store |
| 📝 | Errors in the CBS logs | The error codes CBS logged recently, explained |
| 🧩 | Half installed Windows parts | Display languages without their language pack or basic features, language features left behind, Features on Demand and optional features stuck part way, and Store or built-in apps missing files or a package they need |
| 🐢 | DISM ScanHealth | Corruption DISM can see (slow, off by default) |
| 🐢 | Component store size | Whether a cleanup would free space (slow, off by default) |

CBS logs that Windows has already compressed into `CbsPersist_*.cab` files are expanded and read
too, because a failed install often rolls `CBS.log` over before anyone looks.

## 🔧 What it fixes

Fixes are offered for the findings they belong to:

| Fix | What it does |
| --- | --- |
| **Restore missing hold records** | Adds a missing `p!` or `s!` mark to a deployment record as an exact copy of its twin on the same record. Saves the whole `COMPONENTS` hive first. |
| **Restore missing manifests** | Copies the missing manifests from your sources into `WinSxS\Manifests`, with the owner and permissions CBS gives its own. |
| **Rebuild missing checkpoint files** | Rebuilds the checkpoint copy of a file from an older copy in WinSxS plus the checkpoint package's own delta. A file is only written when a delta's SHA-256 proves it, and it is cross-checked against the current update's delta when that is available. |
| **Clear the reinstall flag** | Sets `LCUReoffer` or `DeepReoffer` back to 0, so Windows Update stops offering the current cumulative update again. |
| **Re-enable update services** | Sets disabled update services back to their Windows default start type. |
| **Remove half installed language experience packs** | Removes the Store part of a display language whose language pack isn't installed, so Windows Update stops trying to finish it. |
| **Remove stuck or left behind features** | Removes Features on Demand, language features included, that are stuck part way or were left behind by a language that's gone. They can be added again from Settings. |
| **Install missing typing and spell checking** | Installs a display language's basic features from Windows Update. |
| **Finish stuck optional feature changes** | Enables or disables again an optional feature left pending with no restart to finish it. |
| **Register broken apps again** | Registers Store and built-in apps again from their own folders, which repairs a broken registration and picks up a dependency that is on the PC. |

### 🧰 Tools, to run on purpose

| Tool | What it does |
| --- | --- |
| 📄 Restore checkpoint manifests | All of them, for features added after the checkpoint |
| 🔁 Reinstall the current cumulative update | Sets `LCUReoffer` |
| 🧹 Clean up the component store | DISM StartComponentCleanup, without ResetBase |
| 🩺 Repair the component store | DISM RestoreHealth |
| 🛡️ Check system files | `sfc /scannow` |
| 🗑️ Reset the Windows Update cache | Renames SoftwareDistribution and catroot2 so Windows builds them fresh |
| 📀 Clean up image mounts | Discards images NyxRepair left mounted and has DISM clean up broken mount points |
| 📦 Collect logs | A zip on the desktop for a forum post or a bug report. Changes nothing |

## 🔒 How it stays safe

- ✅ **Checks only read.** Nothing changes until you pick a fix and confirm its plan.
- 📋 **Plan first.** Each fix does its slow and uncertain work (reading sources, building files,
  checking hashes) before anything is written, and shows the result: what it will write, where,
  and what to know. If anything in a fix can't be done safely, the fix does nothing at all
  rather than half of it.
- 🔐 **No permission changes.** The component store belongs to TrustedInstaller. NyxRepair
  writes with the backup and restore privileges administrators hold (registry writes with
  `REG_OPTION_BACKUP_RESTORE`, files with `robocopy /B`), and gives new files the owner and
  permissions of a neighbouring file CBS made. It never takes ownership or changes ACLs to get in.
- ⏸️ **Never while Windows services.** Store changes are refused while TiWorker runs, and
  TrustedInstaller is stopped first so the `COMPONENTS` hive isn't cached by both.
- ↩️ **Backups and undo.** Registry fixes save the whole hive first; replaced files are kept.
  Every change goes into a journal (`%ProgramData%\NyxRepair\journal.json`) right as it
  happens, so even an interrupted fix can be undone from the History page or with
  `nyxrepair-cli undo`.
- 🚫 **No Microsoft files in this repository.** Manifests and update files come from your own
  update packages, install images, the Windows Update download cache, or Microsoft's servers
  via UUP dump.

> [!WARNING]
> This tool edits Windows' servicing state. Make a restore point or a backup first, and read
> the plan before you apply it.

## 📦 Sources

Fixes that put files back need somewhere to take them from. On the Sources page (or in
`settings.json`) you can add:

- 📁 folders, or `.zip` files, with extracted packages or component folders
- 📦 update packages (`.msu`, `.cab`), which are expanded once and kept, and the images inside
  them mounted read-only
- 💿 install images (`.wim`)

It also looks in what Windows Update already downloaded (`SoftwareDistribution\Download`), and
it can download the update packages for your build from Microsoft's servers through the
[UUP dump](https://uupdump.net) API, checking each file against the SHA-1 UUP dump lists.

## 💻 Command line

```powershell
nyxrepair-cli scan [--slow] [--json] [--out report.txt]
nyxrepair-cli fix 2 5          # or: nyxrepair-cli fix all
nyxrepair-cli tools
nyxrepair-cli tool component-cleanup
nyxrepair-cli history
nyxrepair-cli undo 3f2a9c1b
nyxrepair-cli collect-logs
```

`scan` numbers the findings; `fix` scans again and fixes the numbers you give, showing each
plan and asking first unless you add `--yes`. `fix all` leaves out optional fixes, the ones that
remove something that may still be wanted like language features nobody seems to use, unless
you add `--include-optional`. The app's Select all fixable leaves them unticked the same way.
Add `--verbose` to any command to see the log as it is written, and `--lang sv` (any language
there is a translation for) to show the text in another language than the one picked in the
app. The app's language picker is at the bottom of the sidebar; the choice is kept in
`settings.json`, and the log stays in English either way.

> [!NOTE]
> Run it from an elevated prompt. The app asks for elevation itself.

## 🔨 Building

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build NyxRepair.slnx
dotnet test tests/NyxRepair.Core.Tests/NyxRepair.Core.Tests.csproj
dotnet publish src/NyxRepair.App/NyxRepair.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

The projects build on any OS (`EnableWindowsTargeting`), but the tool only runs on Windows.

| Path | What it is |
| --- | --- |
| 🧠 `src/NyxRepair.Core` | Checks, fixes, the engine, and everything that reads and writes the store |
| 🖼️ `src/NyxRepair.App` | The Avalonia app (MVVM with CommunityToolkit.Mvvm) |
| ⌨️ `src/NyxRepair.Cli` | `nyxrepair-cli` |
| 🧪 `tests/NyxRepair.Core.Tests` | Parser and naming tests on synthetic log lines, and checks on the texts |
| 🎨 `tools/icon` | Draws the icon and writes the `.ico` and logos (`pip install cairocffi pillow`) |
| 🌐 `tools/localization` | Writes `Strings.g.cs` from `Strings.resx` after a text changes |

📖 [docs/how-it-works.md](docs/how-it-works.md) explains the servicing internals the checks and
fixes are built on, and how to add a check or a fix.

Built with [Avalonia](https://avaloniaui.net),
[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet),
[Microsoft.Extensions.DependencyInjection](https://github.com/dotnet/runtime),
[Serilog](https://serilog.net) and
[MessageFormat.NET](https://github.com/jeffijoe/messageformat.net).

## 📜 License

Copyright (C) 2026 poqdavid

NyxRepair is free software: you can redistribute it and/or modify it under the terms of the
GNU General Public License as published by the Free Software Foundation, either version 3 of
the License, or (at your option) any later version.

NyxRepair is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without
even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
[GNU General Public License](LICENSE) for more details.

NyxRepair is not made by or affiliated with Microsoft. Windows, WinSxS and the other
names are Microsoft's.

## 💖 Donate

NyxRepair is free. If it got your updates working again and you'd like to say thanks, a
donation helps me keep working on it.

**₿ Bitcoin (Legacy)**
```text
1Q2JQG3iCLZPT2iJfDLow1oQVGKmxheoAh
```

**₿ Bitcoin (SegWit)**
```text
bc1q8gurls0wjkfe43ygmrqmu2pzmyjetnrvgws9sr
```

**🟢 Bitcoin Cash**
```text
qrks52smlqw7d8700d77uqvmve03d4knzvd2vghaqz
```

**💎 Ethereum**
```text
0x7218779242a8425879B09969431c20F5eC1a192D
```

> [!IMPORTANT]
> Send each coin only to its own address, on its own network. Coins sent on the wrong network
> may be lost.
