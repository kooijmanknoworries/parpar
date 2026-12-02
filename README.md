# ParPar

A PAR 2.0 recovery-volume creation and repair tool for Windows (and any
.NET 8 platform), in the style of
[QuickPar](http://www.quickpar.org.uk/Download.htm) and
[MultiPar](https://github.com/Yutaka-Sawada/MultiPar).

PAR 2.0 "virtually" splits source files into equal-sized slices (blocks) and
stores Reed-Solomon recovery data for them, so:

* damaged files can be **repaired** (not just reconstructed);
* files with a **missing chunk in the middle** are repaired too (the intact
  blocks after the gap are found at their shifted offsets and the file is
  reassembled);
* recovery file size is independent of source file size;
* damaged PAR files still contribute their intact recovery blocks;
* up to 32768 files can be protected, with no need to pre-split large files.

## Projects

| Project      | Description                                                    |
|--------------|----------------------------------------------------------------|
| `Par2.Core`  | PAR 2.0 format: packets, MD5/CRC32, GF(2^16) Reed-Solomon, writer, scanner, repairer, and the monitored-directory auto-repair engine. |
| `Par2.App`   | Windows **WPF GUI** (Create / Verify &amp; Repair / Monitor tabs). |
| `Par2.Cli`   | `par2` command line tool (create / verify / repair / monitor).  |
| `Par2.Tests` | xUnit tests (GF(2^16) tables, MD5, CRC32, Reed-Solomon, monitor). |

## Windows GUI

`Par2.App` is a WPF desktop application with three tabs:

* **Create** – pick the folder to protect (or add specific files), set
  redundancy %, block size (automatic or manual KB), number of recovery
  files and the recovery-file scheme, then *Create recovery volumes*.
* **Verify & Repair** – choose a `.par2` file and click *Verify only* or
  *Verify & repair*; the report lists the state of every source file.
* **Monitor** – set a **watched directory** plus the scan interval, then
  *Start monitor*. The app scans the folder and starts a repair
  automatically as soon as a recovery set has enough recovery data,
  logging each action (including repairs and the deletion of the set's
  `.par2` files after a successful verify/repair).

  The **Activity** log is scrollable with newest lines at the bottom.
  *Follow new lines (auto-scroll)* is on by default; scrolling up pauses
  the follow, and the *Scroll to newest* button returns to the latest
  lines and re-enables following.

Settings are remembered between runs in
`%APPDATA%\ParPar\settings.json`.

Build and run the GUI on Windows:

```sh
dotnet run --project Par2.App
```

### Distributing the GUI

Use `publish.ps1` (Windows, PowerShell) to produce a shippable `parpar.exe`:

```powershell
pwsh ./publish.ps1                      # zero-install: standalone parpar.exe -> dist\
pwsh ./publish.ps1 -FrameworkDependent  # tiny exe, needs the .NET 8 Desktop Runtime
```

* **Default (zero-install):** a self-contained, single-file, compressed `parpar.exe`
  with the .NET runtime and native libraries embedded. It runs on any Windows 10/11
  x64 machine with **nothing installed** — no .NET, no admin prompt (~68 MB).
* **`-FrameworkDependent`:** a tiny `parpar.exe` (~0.3 MB) that instead requires the
  [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) on the
  target machine.

(Trimming is not used — the .NET SDK does not support trimming WPF apps.)

## Build & test

```sh
dotnet build Par2.sln
dotnet test  Par2.sln
```

## Usage

```
par2 c(reate) [options] <PAR2 file> [files] : Create PAR2 files
par2 v(erify) [options] <PAR2 file> [files] : Verify files using PAR2 file
par2 r(epair) [options] <PAR2 file> [files] : Repair files using PAR2 files
par2 monitor [options] <directory>          : Watch a directory and auto-repair
```

Create options:

| Option | Meaning |
|--------|---------|
| `-r<n>` | Redundancy in percent (e.g. `-r20`) |
| `-c<n>` | Number of recovery blocks to create |
| `-s<n>` | Block size in bytes (multiple of 4) |
| `-f<n>` | First recovery block number |
| `-n<n>` | Number of recovery files |
| `-u`   | Uniformly sized recovery files |
| `-l`   | Limit the size of the recovery files |
| `-q`   | Quiet |

If `[files]` are not given, the current directory is scanned for non-`.par2`
files.

### Monitored directory auto-repair

`par2 monitor` watches a directory for PAR 2.0 recovery sets and starts a
repair automatically as soon as a set has enough recovery data, e.g.:

```
par2 monitor -t5 "D:\downloads"
```

* `-t<seconds>` – scan interval (default 5).
* `-k` – keep the set's `.par2` files after a successful repair (by default
  they are deleted once the set is verified or repaired).

There is no percentage threshold: the expected recovery count is the highest
recovery exponent seen plus one, so it grows as more recovery files arrive.
A set that is still incomplete is logged ("not enough recovery blocks") and
the monitor moves on to the next set, revisiting it on later scans. A set is
only re-processed when something relevant changes (more recovery data
arrives, or one of the set's own data files appears, changes, or is
re-damaged), so intact or permanently unrecoverable sets do not cause
repeated work.

## Dealing with real-world messiness

* **Damaged recovery volumes are salvaged.** If a `.par2` file is damaged
  (a bad slice from the download, a hash mismatch in one of its packets),
  the tool does not discard the whole file: it reports the damaged
  packet(s) and keeps scanning, so every intact packet in the volume still
  contributes its recovery block. This matches QuickPar's behaviour and is
  what makes a set repairable when one or several of its recovery volumes
  are damaged.
* **Renamed download parts are recognised.** Downloaders often rename the
  parts of a split archive: a set that expects `movie.7z.001` may find
  `movie.7z.001.1` (or `movie.7z.001.2`, …) on disk. A file is matched by
  name, then by that name plus a numeric suffix (of the right size), then by
  an unambiguous size match. The file is always still checked block by
  block, so a wrong file is never mistaken for a source.
* **A missing chunk in the middle of a file is repaired.** If bytes are
  deleted (or inserted) somewhere inside a source file, every block after the
  gap sits at the wrong offset, so a plain position-by-position check reports
  far more damage than is real. The repairer slides a block-sized window over
  the file (a rolling CRC-32 kept in a ring buffer, O(1) per byte, confirmed by
  MD5 — the same technique QuickPar uses), recovers the shifted blocks,
  reconstructs only the truly missing ones, and reassembles the file with
  every block at its canonical offset. The search is limited to the damaged
  file (a mid-file deletion never shifts blocks into another set's parts), and
  the scan is logged as it runs (`Scanning 'file' (N MB) for X missing
  block(s)`, each block found, and a periodic progress line), so even a
  multi-GB file is scanned quickly and you can see it working. The rebuilt file
  is verified against the set's stored full-file MD5 *before* it replaces the
  original; the damaged original is kept as `<name>.1`. A set that was
  previously "unrepairable" (more apparent missing blocks than recovery blocks)
  is often repairable this way.

## Compatibility

The output is byte-compatible with the reference `par2cmdline` implementation
(QuickPar). Verified both directions: sets created by this tool are repaired
by `par2cmdline`, and sets created by `par2cmdline` are repaired by this
tool, in single-file and multi-file, multi-volume scenarios.

## License

MIT
