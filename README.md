<img src="images/icon.png" width="96">

# DataCompressor

Shrinks the textures of your installed Penumbra mods, one mod at a time, after a preview, with a backup of every file
it replaces in a folder you choose.

`/dcomp` · Dalamud API 15 · .NET 10

> **No support will be provided. This software is to be used as is, without warranty of any kind.**

## Screenshots

Mock-ups built from the plugin's window code, not captures from the live game. The mods, sizes and savings come from
running the plugin's own rules on sample textures with made-up mod names.

| | |
| --- | --- |
| ![Preview tab after a scan](docs/screenshots/01-preview.png) | **Preview** — after *Scan all mods*: per texture its role, format and size now, what it becomes, the saving and why; the mask and the normal map stay *unchanged*. One *Compress...* button per mod. |
| ![Compress this mod? confirmation](docs/screenshots/02-confirm.png) | **Compress this mod?** — one mod's texture count and disk saving, and how much of its originals are copied to the backup folder first (against the cap). |
| ![Backups tab](docs/screenshots/03-backups.png) | **Backups** — the chosen folder's *DataCompressor backups* sub-folder, use against the cap, and *Restore*, *Restore anyway* and *Forget...* per mod. |
| ![New installs tab](docs/screenshots/04-new-installs.png) | **New installs** — with *Ask* on, each mod Penumbra installs gets a row with *Preview* and *Dismiss*, and a notification. |
| ![DataCompressor Settings](docs/screenshots/05-settings.png) | **Settings** — the backup folder (locked while it holds backups), rules for diffuse and normal maps (masks are always kept), body protection, new installs, redraw and the backup cap. |
| ![/dcomp probe chat line](docs/screenshots/06-probe.png) | **/dcomp probe** — one read-only chat line: Penumbra, mod count, AetherPress, backup folder, backups and settings import. |

### Mock-up video

The same mock-up window sequenced into a ~**15 s** H.264 clip (1280×720): *Scan all mods*, opening one mod's preview,
*Compress...* and its confirmation, the job's progress and result, then the Backups tab. On-screen captions and the
gold **Mock-up** label stay on throughout — **not a real in-game capture**.

![Mock-up walkthrough preview](docs/videos/mockup-walkthrough.gif)

[Download mock-up walkthrough (MP4)](docs/videos/mockup-walkthrough.mp4)

## What it does

- **Backup folder first.** Settings > *Backup folder* opens a folder picker; the path is shown read-only. Until you
  choose one, nothing can be compressed (scanning and previews still work). The folder must be a full path, creatable
  and writable (a probe file is written and deleted), and outside the Penumbra mod folder (from Penumbra's
  `GetModDirectory`), the game install, `pluginConfigs/DataCompressor` and `pluginConfigs/KosHome/DataCompressor`;
  links, drive roots and `\\?\`, UNC or short-name spellings of those folders are resolved before the check. Backups go
  into a `DataCompressor backups` sub-folder of it, and nothing else in your folder is read or touched. It cannot be
  changed or cleared while it holds backups ("Restore or forget the N backups first"); files are never moved. If the
  folder cannot be found or read (an unplugged drive), the change is refused too, because its backups cannot be
  counted; Ctrl+click overrides that.
- **Scan first, write later.** *Scan what I'm wearing* (the mods supplying your character's loaded textures, from
  Penumbra's resource paths), *Scan all mods*, or one mod from a list. Scanning only reads. The preview lists every
  texture with its role, current format, size and file size, what it would become, the saving, and why a texture is
  left alone. Mods are sorted by saving. Totals show disk saving and an estimate of video memory.
- **Mod by mod.** Each mod in the preview has its own *Compress...* button; a run covers exactly one mod. It asks
  first, with the mod's totals and the backup space it needs. For each file: check it has not changed since the scan,
  build the new texture outside the mod, check it, copy the original to the backup store and check the copy's hash,
  then replace the mod file in one step (write to `<file>.dcomp-new`, flush, rename over the file). A file that fails
  at any step keeps its original; if the written file does not read back as built, the original is put back, and the
  result says which files need a restore. Penumbra then reloads the mod, and you are redrawn.
- **What changes.** Plain BGRA diffuse and normal textures become BC7 (a quarter of the size) when the role's rule says
  so; Penumbra does the conversion through its own `ConvertTextureFile` IPC, so nothing is bundled. Textures already
  block-compressed (BC1-BC7) are never re-encoded. A size limit drops the largest stored mip levels, so the smaller
  copies the author shipped are kept byte for byte; a texture without stored smaller levels keeps its size, unless it
  is converted anyway (Penumbra then builds the levels). BC results need both sides a multiple of 4.
- **What is never touched:** masks (`_m`, `_mask`, legacy `_s`) are always kept uncompressed, at any size, with no
  setting to change it; ID maps (`_id`), anything outside `chara/` (UI, VFX, world), files no option redirects to,
  textures with an irregular mip table, any file reached through a junction or symbolic link inside the mod (it could
  be outside the mod folder), any mod whose own folder is such a link (the preview lists it as skipped; Penumbra's mod
  directory itself may be one), and, while *Protect body* is on (default), `chara/human/...` and custom body paths (skin,
  face, hair, tails). Role comes from the game path the mod redirects to the file: `_d`/`_base` diffuse, `_n`/`_norm`
  normal, `_m`/`_mask`/`_s` mask.
- **Backups:** `<your backup folder>/DataCompressor backups/<mod folder>/`, one per mod with its own `manifest.json`
  index (marked as DataCompressor's; a folder without that mark is never listed, restored, cleaned or deleted) and
  `files/`, holding the true originals (a later run never overwrites them), so one mod's backup can be restored or
  deleted on its own. *Restore* per mod or *Restore all*; a file changed since DataCompressor wrote it (a mod update) is
  skipped unless you press *Restore anyway*. A restore cut off by a crash picks up where it stopped. *Forget...* deletes
  only that mod's index and files (anything else you keep in its folder stays). The cap (default 25 GB, for the whole
  folder) refuses a run that would pass it, and free space is checked on the backup folder's drive; *Forget oldest to
  fit the cap...* lists what it would delete first.
- **Exclusions:** a *Skip* tick per texture and *Never compress this mod*, both saved.
- **New installs:** *Do nothing* (default), *Ask* (a notification and a *New installs* tab with Preview), or
  *Automatic* (opt-in, with its own confirmation; backs up, then compresses that one mod once its files have stopped
  changing, at the earliest about 25 s after the install; if they are still changing after about a minute, it asks).
  Automatic needs a backup folder: without one it behaves as *Ask* and the notification says why.
- **One job at a time**, off the game's main thread, with a progress bar and *Cancel* (takes effect between files).

### What it is not meant to do

- **It does not compress more than one mod per run.** There is no apply-all; every run is one mod you picked, or one
  new install you allowed.
- **It does not compress masks.** Masks stay uncompressed whatever the settings say.
- **It does not write without a backup.** No backup folder, no compression; a backup that fails its hash check stops
  that file.
- **It does not run beside AetherPress.** While AetherPress is loaded, previews work but nothing is written, and a
  running job stops if AetherPress loads.

## How it works

Scanning reads each mod folder's redirects (`default_mod.json`, `group_*.json`) and the header of every `.tex` they
point at (format, size, mip table), with no game API. The planner (`Logic/Planner.cs`) applies the role rules; the applier stages each new texture outside
the mod, asks Penumbra's `ConvertTextureFile` for BC7, checks the result and swaps it in after the backup.
During the swap the old file is locked, checked once more and moved aside, and the new one never overwrites: when a mod
installer or another program updates the file at that moment, its version is kept and the file is reported as changed.
Penumbra calls are made on the framework thread; the job runs on a background task.

What it fixes compared with AetherPress 1.3.8: no backup and in-place, non-atomic overwrites; already-compressed
normal maps converted to 4x larger BGRA by the default rule; textures whose mip byte has its flag bit set (or whose
array-size byte is 1) refused as unreadable; `_s` maps treated as diffuse; custom body paths missed by skin protection;
block-compressed textures decoded and re-encoded to downscale; no Penumbra reload or redraw after a change; work
started on the game's thread; a texconv process left running on cancel or unload; and `meta.json` rewritten in place.

### Moving from KosHome

DataCompressor lived inside KosHome as an app until 2026-12. Settings carry over on first start: until DataCompressor
has saved its own `pluginConfigs/DataCompressor/DataCompressor.json`, it reads KosHome's
`pluginConfigs/KosHome/DataCompressor.json` without changing it. Only DataCompressor's own types and simple .NET types
and collections are accepted from a settings file. Your backup folder and the backups in it carry over as they are:
their mark is unchanged. Backups the first KosHome build kept in `pluginConfigs/KosHome/DataCompressor/backups` (normally
none) are listed read-only with *Restore*.

With neither settings file present, it reads `pluginConfigs/AetherPress.json` once (never writes it): Base/Normal
scale and format, skin protection. Its mask rule is ignored (masks stay uncompressed) and the note says so.
AetherPress's automatic compression of new mods becomes *Ask*; BC5 becomes BC7; automatic compression of worn items is
not carried over. Settings shows what was mapped.

An older KosHome stops its DataCompressor app when it sees this plugin load; until it has, `/dcomp` still belongs to
the app, and this plugin tries to register the command again every second for up to 30 s.

## Commands

| Command | Effect |
| --- | --- |
| `/dcomp` | open or close the window |
| `/dcomp settings` | open or close Settings (`config` works too) |
| `/dcomp probe` | read-only report in chat: Penumbra, mod folder, mod count, AetherPress, backup folder, backups, old location, imported settings |

## Settings

- **Backup folder** — the folder picker, *Clear*, and the backup cap in GB.
- **Rules** — for diffuse (`_d`, `_base`) and normal (`_n`, `_norm`) textures, the format and the largest side; and
  *Protect body, skin, face and hair*.
- **New installs** — *Do nothing*, *Ask* or *Automatic* (with *Turn on Automatic* / *Keep it off*).
- **After a change** — redraw nobody, you (default) or everyone; Penumbra always reloads each changed mod.
- **Imported** — what came over from AetherPress, if anything.
- **Window** — *Frosted window* (off by default): the game shows through the window, blurred.

## Build

Requires the .NET 10 SDK and the Dalamud dev distribution
(`%APPDATA%\XIVLauncher\addon\Hooks\dev`, or `DALAMUD_HOME`). [KosLib](https://github.com/priestkos/KosLib) is
source-included as a git submodule: `git clone --recurse-submodules`, or `git submodule update --init` in an existing
clone. Each hour the Library pins workflow moves the pin to KosLib's latest `main` once the build and tests pass.

```
dotnet build -c Debug      # load bin/Debug/DataCompressor.dll as a dev plugin
dotnet build -c Release    # zip in bin/Release/DataCompressor/latest.zip
```

## Install (dev plugin)

1. `/xlsettings` → Experimental → Dev Plugin Locations → add `bin\Debug\DataCompressor.dll`.
2. `/xlplugins` → Dev Tools → enable **DataCompressor**.
3. `/dcomp` opens the window; `/dcomp settings` opens Settings.

## Tests

A console harness compiles `Configuration.cs`, `Logic/*.cs` and `SettingsJson.cs` with no Dalamud, no Penumbra and no
game: tex header, roles, planner, mask rule, backup folder checks, per-mod backups and restore, foreign folders left
alone, links refused, resumable restore, atomic writes, apply with a stand-in converter, new-install mode, AetherPress
settings import, and the import of KosHome's settings file with the type allowlist.

```
dotnet run --project DataCompressor.Tests/DataCompressor.Tests.csproj -c Release    # 319 checks
```

## Limits

- Not verified in game: the conversion through Penumbra's `ConvertTextureFile`, the mod reload and the redraw are taken
  from Penumbra 1.7.2.1's decompiled code, not a live run. The offline tests use a stand-in converter.
- Whether the game accepts a BC texture whose size is not a multiple of 4 is not tested; DataCompressor never makes
  one. Normal maps are kept as they are by default; BC7 for them is your call.
- The backup-folder picker (Dalamud's file dialog) is not tried in game.
- Not verified in game as a standalone plugin; the code is unchanged from the KosHome app apart from its window
  wiring, settings file, folders and command registration.

## Credits

A rewrite of [AetherPress](https://github.com/ShaalaXIV/AetherPress) by ShaalaXIV (MIT; notice in
`AETHERPRESS-LICENSE.txt`), from AetherPress 1.3.8 (`9bb22cf`). The logic is rewritten; no AetherPress code is used.
Look there when Penumbra's API or texture formats change, or AetherPress adds a feature.

## Layout

```
DataCompressorPlugin.cs   entry: /dcomp, jobs, backups, new installs, AetherPress check
PenumbraBridge.cs         Penumbra IPC: mods, resource paths, ConvertTextureFile, reload, redraw
Configuration.cs          saved settings (no Dalamud types)
SettingsStore.cs          the settings file and the import from KosHome
SettingsJson.cs           settings JSON and the type allowlist (compiled by the tests)
Logic/                    tex files, scanning, planner, applier, backups, folder checks, AetherPress import
Windows/                  main window and settings
KosLib/                   the family style library (submodule, sources only)
DataCompressor.Tests/     console harness
```
