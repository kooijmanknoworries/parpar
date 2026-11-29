# Changelog

All notable changes to ParPar are documented here.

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
