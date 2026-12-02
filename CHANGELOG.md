# Changelog

All notable changes to ParPar are documented here.

## v1.3.1 - 2026-12-02

### Fixed
* **Monitor hang on large sets with a missing chunk (the v1.3.0 shifted-block scan).** The scan slid its block-sized window with a `Buffer.BlockCopy` of the *entire* window for every byte — O(file size × block size), i.e. roughly 23 seconds of work per MB of file at 1 MB block size (many hours on a large set). With nothing logged meanwhile, the monitor appeared frozen: after "Scan: N par2 file(s) found" no further line ever appeared, and the other sets were not revisited. The window is now kept in a ring buffer, so sliding costs O(1) per byte; a 23 MB / 1 MB-block set is scanned in well under a second.
* **The shifted-block scan no longer wanders into the other sets.** A mid-file deletion shifts blocks only *within the same file* (or a renamed copy of it), never into another set's parts — those hold different data. The scan now searches the damaged file plus its numeric-suffix rename twins only, instead of every data file in the directory. On a directory with several large sets this removes the bulk of the wasted scanning.
* **Long scans are no longer silent.** The repairer now logs when it starts scanning a file (`Scanning 'file' (23 MB) for 12 missing block(s) at shifted offsets`), each block it finds (`Found missing block at offset ...`), a heartbeat every 5 seconds while it is still searching (`… N MB scanned, X of Y found so far`), and how many blocks it recovered from the shift. The GUI/CLI progress bar also moves during the scan.

### Changed
* `par2 --version` now reports the real version from the assembly instead of a hardcoded "1.0".

Verified on Windows 11: a 24 MB set (1 MB blocks) damaged by a 1 MB mid-file deletion is repaired by the monitor in seconds — the log shows the per-file scan, the 10 shifted blocks found at their new offsets, the 2 blocks reconstructed from recovery, and the rebuilt file's MD5 matching the stored full-file hash exactly.

## v1.3.0 - 2026-11-29

### Added
* **Repair of files with a missing chunk in the middle.** When bytes are deleted (or inserted) somewhere inside a source file, every block after the gap sits at a shifted offset, so the position-by-position check reported far more missing blocks than are real — a set like this was previously given up on as "needs N more recovery blocks" even though QuickPar could repair it. The repairer now slides a block-sized window over the whole file (a rolling CRC-32, O(1) per byte, with MD5 confirmation — the same technique QuickPar uses), recovers the shifted blocks, reconstructs only the truly missing ones, and reassembles the file with every block at its canonical offset.
* **Safe reassembly with verification.** A rebuilt file is written to a temp file and verified against the set's stored full-file MD5 before it replaces the original; the damaged original is kept as `<name>.1`. If verification ever fails, the original is left untouched.
* **`RollingCrc32`** (`Par2.Core`): an exact sliding CRC-32 over a fixed-size window for the scan above.

### Changed
* The repairer reads present blocks from the offset they were actually found at (instead of always `blockIndex * blockSize`), so shifted data is fed to the Reed-Solomon solver correctly.

Verified against a real damaged set (`testset3`): 125 blocks appeared missing at their canonical offsets; the sliding scan found 63 of them intact-but-shifted, leaving 62 truly missing, which were reconstructed from 100 recovery blocks — the repaired file's MD5 matches the stored full-file hash. Regression-tested with new `ShiftedBlocksTests` (mid-file deletion, larger 2 MB case, aligned-damage in-place repair, and a rolling-CRC-vs-CRC check).

## v1.2.0 - 2026-11-29

### Added
* **Scrollable, pausable Monitor activity log.** The Monitor tab's Activity log is now a scrollable list with the newest line at the bottom. A *Follow new lines (auto-scroll)* checkbox (on by default) keeps the view pinned to the latest lines; scrolling up pauses the follow, and a *Scroll to newest* button jumps back to the latest lines and re-enables following.
* **Salvage of damaged recovery volumes.** A damaged `.par2` file is no longer discarded as a whole: the scanner reports the damaged packet(s) and keeps scanning, so every intact packet in the volume still contributes its recovery block (matching QuickPar's behaviour). A set whose recovery volumes are partially damaged is now repairable.
* **Matching of renamed download parts.** Source parts renamed by a downloader (for example `movie.7z.001` arriving as `movie.7z.001.1`) are now matched by name, then by that name plus a numeric suffix of the right size, then by an unambiguous size match. The file is always still verified block by block, so a wrong file is never mistaken for a source.
* **Clearer "waiting for more recovery" message** in the monitor log (shows available vs. expected recovery block counts).
* **`.par2` deletion is now logged** after a successful verify/repair (e.g. `verified, removed 11 .par2 file(s)`), and each per-file repair is logged.

### Changed
* The monitor no longer re-processes an unchanged set on every scan; a set that is still incomplete is reported once and revisited only when its state actually changes (more recovery arrives or a data file changes).
* The Monitor activity log no longer re-announces the same damaged-volume warning on every scan.

## v1.1.1 - 2026-11-28
* Monitor: removed the percentage threshold. A set is repaired as soon as enough recovery blocks are present; an incomplete set is logged and revisited on later scans without blocking the others.
* Activity log auto-scrolls; in-progress downloads are reported as "still being written".

## v1.1.0 - 2026-11-28
* Monitor rework: streaming scanner (keeps only block locations, not bytes), on-demand recovery reads, sequential set processing, per-set repair progress bar, and automatic cleanup of a set's `.par2` files after a successful repair (opt-out via `-k` / the "delete its .par2 files" checkbox).

## v1.0.0 - 2026-11-28
* Initial release: PAR 2.0 create / verify / repair, a WPF GUI (Create, Verify & Repair, Monitor tabs), the `par2` CLI, and byte-compatible interop with the reference `par2cmdline` implementation.
