# ParPar — project memory

## Status
- **v1.2.0 released 2026-11-29**:
  https://github.com/kooijmanknoworries/parpar/releases/tag/v1.2.0
  — asset `parpar-1.2.0-win-x64.exe`.
  1. Monitor Activity log is now a **scrollable list, newest at bottom**, with a
     *Follow new lines (auto-scroll)* checkbox + *Scroll to newest* button
     (scrolling up pauses follow).
  2. **Salvage of damaged `.par2` volumes**: a bad packet is reported and the
     scan continues, so the volume's intact packets still contribute recovery
     blocks (QuickPar behaviour). A set with partially-damaged recovery volumes
     is now repairable.
  3. **Renamed download parts matched**: expected `movie.7z.001` found on disk
     as `movie.7z.001.1` — matched by name, then name+numeric-suffix (right
     size), then unambiguous size match; always block-verified.
  4. `.par2` deletion + per-file repair are logged; "not enough recovery blocks
     (X of Y)" message; a set that is still incomplete is reported once and only
     re-processed when its state actually changes.
  Verified on the Windows 11 VM against the user's real testset1 (damaged set,
  6 of 11 volumes damaged + parts renamed `...7z.00N.1`): repaired 185 blocks
  across all 9 parts, then verified 2000/2000 OK. testset2 (healthy single
  `qZqSqSu4na2N8J9W2k.mp4.7z`): verified OK, 11 `.par2` deleted. GUI smoke
  test: launches, stays alive, no Application-log errors.
  Build 0 warnings / 0 errors; **34/34 unit tests passing**.
- v1.1.1 / v1.1.0 / v1.0.0 see git tags + CHANGELOG.md.

## Decisions
- Distribute the binary as a **GitHub Release asset**, NOT in git (~68 MB PE;
  `dist/`, `dist-cli/` are gitignored). A "release" = bump `<Version>` in
  Par2.App.csproj + tag + GH release upload.
- Default publish = zero-install self-contained single-file (~68 MB) so users
  double-click with nothing installed.
- WPF cross-compiles from Linux via `EnableWindowsTargeting=true`; build with
  the .NET 10 SDK, app targets net8.0-windows.
- Source-file matching must accept a numeric suffix (`.1`, `.2`, …) after the
  expected part name, because downloaders rename split-archive parts; but the
  file is always re-verified block-by-block so a wrong file is never matched.
- A set is re-processed only when its fingerprint changes; a file we ourselves
  just verified (mtime recorded in SetState.Verified) is treated as unchanged
  so a repair's own write does not trigger a re-scan.

## Open
- Possible future: code-signing (unsigned now → Smart Screen warning),
  `.zip`/Inno installer.
- User standing preference: ALWAYS commit + push + cut a release when app work
  is done; do not wait to be asked.
- User's test data: `C:\Users\dev\Desktop\Shared\testset1` (damaged, parts
  `...7z.00N.1`, 6/11 volumes damaged) and `testset2` (healthy single 7z).
  Backups at `testset1_bk` / `testset2_bk` on the VM.

## Notes
- Build: `dotnet build Par2.sln -c Release`
- Test: `DOTNET_ROLL_FORWARD=Major dotnet test Par2.sln -c Release`
  (sandbox has only the .NET 10 runtime; tests target net8.0).
- Publish GUI (no pwsh in sandbox):
  `dotnet publish Par2.App/Par2.App.csproj -c Release -r win-x64 -p:DebugType=none -p:PublishSingleFile=true --self-contained true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist`
- Publish CLI for VM testing: `dotnet publish Par2.Cli/Par2.Cli.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -o dist-cli`
  then add `"rollForward": "Major"` under runtimeOptions in `par2.runtimeconfig.json`
  (the VM has .NET 10; the CLI is framework-dependent).
- GitHub API (create release + upload): use the **`$GITHUB_TOKEN` env var** —
  the PAT embedded in the git remote does NOT work against the API (401).
  Create: `curl -X POST -H "Authorization: Bearer $GITHUB_TOKEN" -H
  "Accept: application/vnd.github+json"
  https://api.github.com/repos/kooijmanknoworries/parpar/releases -d '{...}'`
  then upload to the returned `upload_url` with
  `-H "Content-Type: application/octet-stream" --data-binary @dist/parpar.exe`.
- Monitor e2e recipe (CLI): damage a source block → `par2 monitor -t5 -k <dir>`
  → expect scan summary, per-file "repaired", "Repaired N block(s).", then a
  quiet second pass (no re-verify); with default (no -k) expect
  "verified, removed N .par2 file(s)". A damaged volume logs
  "has damaged data but was still used: N damaged packet(s)" once.
- Verify a GUI exe over SSH: `Start-Process -PassThru` reports
  MainWindowHandle=0 (cross-session) even though it is running fine; check the
  Application event log for `.NET Runtime`/`Application Error` events instead.
  VM GUI lives at `C:\work\parpar-pub\parpar.exe`.
