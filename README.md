<p align="center"><img src="docs/images/icon.png" width="128" height="128" alt="NyxRepair icon"></p>

# NyxRepair

Finds and fixes what breaks Windows updates.

When a cumulative update, an optional feature or a language pack fails with codes like
`0x800f0993`, `0x800736b3`, `0x80073701` or `0x800f081f`, the cause is usually a small piece
of damage in the component store (WinSxS and its records in `HKLM\COMPONENTS`): a missing
manifest, a missing hold record, a checkpoint file that was never written. DISM RestoreHealth
often can't repair these, because it trips over the same missing pieces.

NyxRepair reads the CBS logs and the component store, tells you in plain words what it
found, and can repair the specific problems you pick. Every repair shows exactly what it will
do first, keeps a backup, and records what it changed so it can be undone.

It is a Windows desktop app (Avalonia, .NET 10) and a command line tool (`nyxrepair-cli`).

## What it checks

| Check | What it looks for |
| --- | --- |
| Pending restart | RebootPending, PackagesPending, `pending.xml`, Windows Update waiting for a restart |
| Free space on the system drive | Too little room for updates to unpack |
| Free space on the EFI system partition | A nearly full ESP, which fails updates late with `0x800f0922` |
| Leftover image mounts | Broken or forgotten DISM mounts |
| Update services | Windows Update, BITS, Cryptographic Services, Windows Modules Installer and friends disabled |
| Update policies and pauses | WSUS servers, blocked Windows Update access, repair source policies, pauses |
| Recent update failures | Installs that failed in the last 30 days and haven't succeeded since, with the error explained |
| Cumulative update reinstall flags | `LCUReoffer` / `DeepReoffer` left set |
| Packages left half done | Packages stuck pending, staging or partially installed |
| Component store records | Staged marks without their hold, held deployments and component records without a manifest |
| Last component store transaction | The operation list of the last commit and, if it failed, which hold records it couldn't find (`0x800736b3`) |
| Files CBS couldn't build | "Could not find a path to hydrate" failures (`0x800f0993`) |
| Components CBS couldn't find | "Could not find ... in package" failures (`0x800f081f`) still missing from the store |
| Errors in the CBS logs | The error codes CBS logged recently, explained |
| Half installed display languages | Language experience packs without their language pack |
| DISM ScanHealth (slow) | Corruption DISM can see |
| Component store size (slow) | Whether a cleanup would free space |

CBS logs that Windows has already compressed into `CbsPersist_*.cab` files are expanded and read
too, because a failed install often rolls `CBS.log` over before anyone looks.

## What it fixes

Fixes are offered for the findings they belong to:

- **Restore missing hold records**: adds a missing `p!` or `s!` mark to a deployment record as an
  exact copy of its twin on the same record. Saves the whole `COMPONENTS` hive first.
- **Restore missing manifests**: copies the missing manifests from your sources into
  `WinSxS\Manifests`, with the owner and permissions CBS gives its own.
- **Rebuild missing checkpoint files**: rebuilds the checkpoint copy of a file from an older copy
  in WinSxS plus the checkpoint package's own delta. A file is only written when a delta's
  SHA-256 proves it, and it is cross-checked against the current update's delta when that is
  available.
- **Clear the reinstall flag**, **re-enable update services**, **remove half installed
  language experience packs**.

Tools, to run on purpose:

- Restore checkpoint manifests (all of them, for features added after the checkpoint)
- Reinstall the current cumulative update (sets `LCUReoffer`)
- Clean up the component store (DISM StartComponentCleanup, without ResetBase)
- Repair the component store (DISM RestoreHealth)
- Check system files (sfc /scannow)
- Reset the Windows Update cache
- Clean up image mounts
- Collect logs (a zip on the desktop for a forum post or a bug report)

## How it stays safe

- **Checks only read.** Nothing changes until you pick a fix and confirm its plan.
- **Plan first.** Each fix does its slow and uncertain work (reading sources, building files,
  checking hashes) before anything is written, and shows the result: what it will write, where,
  and what to know. If anything in a fix can't be done safely, the fix does nothing at all
  rather than half of it.
- **No permission changes.** The component store belongs to TrustedInstaller. NyxRepair
  writes with the backup and restore privileges administrators hold (registry writes with
  `REG_OPTION_BACKUP_RESTORE`, files with `robocopy /B`), and gives new files the owner and
  permissions of a neighbouring file CBS made. It never takes ownership or changes ACLs to get in.
- **Never while Windows services.** Store changes are refused while TiWorker runs, and
  TrustedInstaller is stopped first so the `COMPONENTS` hive isn't cached by both.
- **Backups and undo.** Registry fixes save the whole hive first; replaced files are kept.
  Every change goes into a journal (`%ProgramData%\NyxRepair\journal.json`) right as it
  happens, so even an interrupted fix can be undone from the History page or with
  `nyxrepair-cli undo`.
- **No Microsoft files in this repository.** Manifests and update files come from your own
  update packages, install images, the Windows Update download cache, or Microsoft's servers
  via UUP dump.

Still: this tool edits Windows' servicing state. Make a restore point or a backup first, and
read the plan before you apply it.

## Sources

Fixes that put files back need somewhere to take them from. On the Sources page (or in
`settings.json`) you can add:

- folders, or `.zip` files, with extracted packages or component folders
- update packages (`.msu`, `.cab`), which are expanded once and kept, and the images inside
  them mounted read-only
- install images (`.wim`)

It also looks in what Windows Update already downloaded (`SoftwareDistribution\Download`), and
it can download the update packages for your build from Microsoft's servers through the
[UUP dump](https://uupdump.net) API, checking each file against the SHA-1 UUP dump lists.

## Command line

```
nyxrepair-cli scan [--slow] [--json] [--out report.txt]
nyxrepair-cli fix 2 5          (or: nyxrepair-cli fix all)
nyxrepair-cli tools
nyxrepair-cli tool component-cleanup
nyxrepair-cli history
nyxrepair-cli undo 3f2a9c1b
nyxrepair-cli collect-logs
```

`scan` numbers the findings; `fix` scans again and fixes the numbers you give, showing each
plan and asking first unless you add `--yes`. Run it from an elevated prompt.

## Download

Builds are on the [Releases](https://github.com/poqdavid/NyxRepair/releases) page. Each zip
has `NyxRepair.exe` (the app) and `nyxrepair-cli.exe` (the command line), in four kinds for
each of 64-bit (`win-x64`), ARM64 (`win-arm64`) and 32-bit (`win-x86`) Windows:

| Zip ends in | What it is |
| --- | --- |
| `selfcontained-singlefile` | Two exes and nothing else. No .NET needed. Biggest download; the easy choice. |
| `selfcontained` | The same with .NET's files next to the exes instead of inside them. No .NET needed. |
| `framework-singlefile` | Two small exes. Needs the [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed. |
| `framework` | Small exes with their libraries next to them. Needs the .NET 10 Runtime. |

Pick the build that matches Windows:

- **x64** for ordinary 64-bit Windows.
- **ARM64** for Windows on ARM (Snapdragon and other ARM laptops). The x64 build also runs
  there under emulation, but the servicing stack's own delta engine is ARM64 only, so
  rebuilding checkpoint files may not work from it; the Overview page flags the mismatch.
- **x86** for 32-bit Windows 10 only. On 64-bit Windows a 32-bit program gets its own copy of
  System32 and of part of the registry, so it would look at the wrong servicing state; the
  32-bit build says so and refuses to run there.

The framework builds need the .NET 10 Runtime for the same architecture (the plain .NET
Runtime is enough; NyxRepair doesn't use the Windows Desktop Runtime).

Every push also builds all twelve as artifacts of the GitHub Actions run.

## Building

You need the .NET 10 SDK.

```
dotnet build NyxRepair.slnx
dotnet test tests/NyxRepair.Core.Tests/NyxRepair.Core.Tests.csproj
dotnet publish src/NyxRepair.App/NyxRepair.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

The projects build on any OS (`EnableWindowsTargeting`), but the tool only runs on Windows.

| Project | What it is |
| --- | --- |
| `src/NyxRepair.Core` | Checks, fixes, the engine, and everything that reads and writes the store |
| `src/NyxRepair.App` | The Avalonia app (MVVM with CommunityToolkit.Mvvm) |
| `src/NyxRepair.Cli` | `nyxrepair-cli` |
| `tests/NyxRepair.Core.Tests` | Parser and naming tests, on synthetic log lines |
| `tools/icon` | Draws the icon and writes the `.ico` and logos (`pip install cairocffi pillow`) |

[docs/how-it-works.md](docs/how-it-works.md) explains the servicing internals the checks and
fixes are built on, and how to add a check or a fix.

## License

MIT, see [LICENSE](LICENSE).

NyxRepair is not made by or affiliated with Microsoft. Windows, WinSxS and the other
names are Microsoft's.
