# How it works

This is the servicing background the checks and fixes are built on: what was learned taking
apart failed installs, written down so the code makes sense and others can extend it.

## The pieces

**CBS** (Component Based Servicing, `TiWorker.exe` run by the TrustedInstaller service) installs
packages: cumulative updates, features, language packs. It logs to `C:\Windows\Logs\CBS\CBS.log`
and rolls that over into `CbsPersist_*.log`, which it later compresses into `.cab` files.
Package state lives in `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages`.

**CSI** is the layer underneath that owns the component store: the folders in `C:\Windows\WinSxS`,
the manifests in `WinSxS\Manifests`, and its records in the `COMPONENTS` registry hive
(`C:\Windows\System32\config\COMPONENTS`, loaded at `HKLM\COMPONENTS` only while servicing runs).

**Keyforms.** WinSxS names components as `arch_name_publickeytoken_version_culture_hash`. Names
longer than 40 characters are shortened to their first 19 characters, two dots and their last 19,
so two different components can share a shortened name; only the full name with its hash
identifies one. Two versions of a component share everything before the version and the culture
after it, which this code calls the *stem*.

## Deployment records and holds

Every deployment has a key under `COMPONENTS\CanonicalData\Deployments`, named by a shortened name
and a hash (the same hash as its manifest file). Its `appid` value holds the full identity.

For each package update that holds a deployment, CSI writes two values with the same suffix and
the same data (the reference name's length as 8 bytes, then the name, which is the package
identity, a dot and the update name):

- `p!<suffix>`: pinned (the hold)
- `s!<suffix>`: staged

When an update removes staged content, CBS hands CSI an operation list ("Performing N operations
as follows") with an `Unpin` and a `MarkUnstaged` per deployment and holder. If a run was cut off
between writing one mark and the other, CSI later refuses with "was not pinned by this installer",
logs `... at index N of M operations`, and the install fails with `0x800736b3`.

The *last component store transaction* check parses that list (gluing back the lines the log
wraps, and checking every reference against its logged length), ties the failure line to it by
the list's size, finds every deployment by its `appid` identity, and lists the marks that are
missing. A missing mark whose twin is there can be rebuilt exactly. If any missing mark has no
twin, the fix is not offered at all, because restoring only some would still leave the update
failing.

Holds left by packages CBS no longer has are never asked for again, so the records check counts
them as harmless leftovers instead of faults.

## Checkpoints and hydration

Cumulative updates ship most files as deltas from a *checkpoint*: an earlier cumulative update
that stays staged (for example 26100.1746 under later 26100 updates). To install a new version of
a file, CBS takes the checkpoint copy from WinSxS and applies the update's forward delta (`f\`).

When WinSxS has no checkpoint copy, typically for a feature or language added after the
checkpoint at its base version, CBS logs "Could not find a path to hydrate file X ... Tried
previous component(s): ..." and fails with `0x800f0993`.

*Rebuild missing checkpoint files* starts from an older copy of the file in WinSxS and applies the
checkpoint package's own `f\` delta (or its `n\` delta, which starts from nothing). Microsoft's
deltas carry the SHA-256 of the file they produce, and the delta engine (`UpdateCompression.dll`,
or `msdelta.dll`) checks it, so a successful apply proves the result. When the current update's
delta is available too, it is applied on top of the rebuilt copy, which proves it is the starting
point CBS wants. The new folder copies the layout this PC's own checkpoint folders have (whether
they keep `r\` and `f\` next to the file). Store delta files carry a CRC32 of the rest of the file
in front of the delta; deltas taken straight out of a package are often wrapped once more as a
delta from nothing, which applying to an empty buffer unwraps.

## Manifests

A deployment held by packages needs its manifest in `WinSxS\Manifests`; without it CSI logs
CorruptManifest and installs fail with `0x80073712` or `0x80073701`. CBS also needs the checkpoint
version's manifests to stage the checkpoint step of a reinstall, and fails with `0x800f081f`
("Could not find ..., version 10.0.26100.1746 ... in package") when neither the store nor the
download has them.

Manifests that nothing holds are not damage: cleanup removes them again. That is why the checks
look at what the records need instead of comparing the store against a package, and why restored
manifests should be put back right before retrying the install.

Manifests are matched by exact name, by hash for deployment records, or by the name up to the
hash for what CBS logged. A match that isn't unique is refused rather than guessed.

## Writing to the store without changing it

- Registry values are written with `RegCreateKeyEx(REG_OPTION_BACKUP_RESTORE)` and the backup and
  restore privileges enabled, which bypasses the key's access list instead of changing it.
- Files are read with `FILE_FLAG_BACKUP_SEMANTICS`, written with `robocopy /B`, and deleted with
  backup semantics and delete-on-close.
- New files and folders get the owner and access list of a neighbouring item CBS made, so
  TrustedInstaller owns them.
- Nothing is written while `TiWorker.exe` runs. Before writing the hive, the TrustedInstaller
  service is stopped so the hive unloads, then it is mounted here alone and saved whole to the
  backup folder first.

## Code layout

- `Checks/`: one class per check, all deriving from `CheckBase`. A check only reads, returns
  `Finding`s, and throws `CheckSkippedException` when it can't run here.
- `Fixes/`: one class per fix or tool, deriving from `FixBase`. `PlanAsync` does all the work that
  can fail and returns a `FixPlan` (or `Nothing` with the reason); `ApplyAsync` only writes, and
  records each change in the journal as it goes.
- `Engine/RepairEngine.cs`: runs checks and fixes off the caller's thread, turns every exception
  into a result, and lets only one change run at a time. `UndoService` replays the journal
  backwards.
- `Servicing/`: parsers and readers for CBS logs, the CBS registry, the COMPONENTS hive, keyforms,
  deltas and DISM.
- `Sources/`: where repairs find files (folders, zips, packages, images, the update cache, UUP dump).
- `Native/`: the privilege, registry and file calls that work without changing permissions.
- `Localization/`: `Strings.resx` with every text people see, the generated `Strings` class
  that reads it, and `Localizer`, which picks the language.

## Adding a check

1. Derive from `CheckBase` in `Checks/`, give it an `Id`, `Title`, `Description` and `Category`.
   Its texts go in `Strings.resx` (see [Text and translations](#text-and-translations)); the id
   and finding keys stay as they are, since they are how a finding is known across scans.
2. In `RunAsync`, read what you need (use `Task.Run` around slow work), and return findings made
   with `Make(...)`. A finding with a `FixId` and `FixData` can be fixed.
3. Register it in `RepairEngine.CreateDefault`.
4. Add a test with synthetic input if it parses anything.

## Adding a fix

1. Add an id to `FixIds` and, if the fix needs data from findings, a record in `FixData.cs`.
2. Derive from `FixBase`. In `PlanAsync`, collect `findings.Items<YourData>()`, check everything
   again (the PC may have changed since the scan), stage what will be written, and return
   `Plan(summary, steps, warnings, state)`.
3. In `ApplyAsync`, start a journal entry with `context.Journal.Begin`, add an `UndoAction` for
   each change right after making it, and save the entry.
4. Register it in `RepairEngine.CreateDefault`. Set `IsTool` for tools that don't need a finding.

## Text and translations

Every text people see is in `src/NyxRepair.Core/Localization/Strings.resx`, shared by the app
and the command line. Code never uses the keys directly: `tools/localization/generate_strings.py`
turns the file into `Strings.g.cs`, so `Strings.Checks.Disk.Title` is checked by the compiler.

To add or change a text, edit `Strings.resx` and run the script (Python 3, nothing to install):

```powershell
python tools/localization/generate_strings.py
```

Keys are dotted, like `Fixes.Holds.Summary`, and become nested classes. A text with no
arguments is a property; one with arguments is a method, so a missing argument is a build error.
The texts use [ICU MessageFormat](https://unicode-org.github.io/icu/userguide/format_parse/messages/),
read by [MessageFormat.NET](https://github.com/jeffijoe/messageformat.net):

- `{file}` is an argument, passed by name.
- `{count, plural, one {# file} other {# files}}` picks the form for the number, by the rules
  of the language. Arguments used in a plural are numbers in the generated method.
- `{risk, select, Low {low risk} other {{risk} risk}}` picks a text by value. Yes and no
  values arrive as `True` and `False`.
- A quote starts quoted text only before `{`, `}` or, inside a plural, `#`, so "isn't" is fine
  as it is. Write `'{'` for a brace and `''` for a quote that would start quoting.

Views use `{loc:Tr Scan.Title}` for texts without arguments; a test checks those keys. Numbers
and dates follow Windows' regional format. The log stays in English, and so does the summary
that Collect logs writes, since both are for reading alongside each other. When a text is
missing from a translation, or its pattern doesn't parse, the English one is used.

To translate, copy `Strings.resx` to `Strings.<language>.resx` next to it (like
`Strings.sv.resx` or `Strings.pt-BR.resx`), translate the values, and run the script, which adds
the language to the picker. Leave out anything not translated yet. Weblate and Crowdin both read
`.resx` files, and the comments on the entries say where a text appears or what an argument
holds. `LocalizationTests` fails if a translation names an argument the English text doesn't
have, or doesn't parse.

## Logging

NyxRepair logs with [Serilog](https://serilog.net). `context.Log` is the shared logger.

- Write message templates, not interpolated strings:
  `context.Log.Information("Copied {File} to {Target}", file, target)`. The values stay
  separate properties, and the line reads the same.
- Pass an exception first: `context.Log.Error(ex, "Could not read {File}", file)`. The file
  gets the stack trace; the Log page shows the exception's message.
- `context.Log.Success(...)` is an Information event marked as done, which the Log page shows
  in green.
- Don't repeat which check or fix is running. The engine pushes its id onto the log context,
  so every line written while it runs, helpers included, shows it, like `[check system.reboot]`,
  `[fix.hold-records]` or `[undo 3f2a9c1b]`.
- A class that keeps its own logger takes it with `log.ForContext<T>()`, so its lines name it.

The files are `%ProgramData%\NyxRepair\logs\nyxrepair-yyyyMMdd.log` (the user's
`%LocalAppData%` when ProgramData isn't writable): one a day, a new one past 20 MB, and the
newest 31 files kept. The app and the command line write the same files, and each line says which one
wrote it. The app also sends Avalonia's own warnings and errors there, such as a failed
binding. `nyxrepair-cli --verbose` prints the log to stderr as it is written.
