# ParPar — project memory

## Status
- **v1.3.1 (2026-12-02)** — FIX for the v1.3.0 shifted-block monitor hang.
  The v1.3.0 scan slid its block-sized window with
  `Buffer.BlockCopy(win,1,win,0,bsN-1)` for EVERY byte = O(filesize*blocksize)
  (~23 s/MB at 1 MB blocks → hours on a large set), and it logged NOTHING, so
  the monitor looked frozen (only "Scan: N par2 files found" then silence).
  Fix in `Par2Repairer.ScanForMissingBlocksAsync`:
  1. **Ring buffer** for the sliding window: head index moves, new byte is
     written into the slot the head vacated, O(1) per byte (drop the
     whole-window BlockCopy).
  2. **Search scoped to the damaged file + rename twins** (`IsRenameTwin`):
     a mid-file deletion shifts blocks only within the same file, never into
     another set's parts, so scanning the whole directory was wasted work.
  3. **Visibility**: log per-file `Scanning 'f' (N MB) for X missing block(s)
     at shifted offsets`, each `Found missing block at offset ...`, and a 5 s
     heartbeat `… N MB scanned, X of Y found so far`; GUI/CLI progress bar
     moves through a 0-10% band during the scan.
  4. `par2 --version` now reads the real assembly version (was hardcoded "1.0");
     `<Version>` added to Par2.Cli.csproj.
  Verified on the Windows 11 VM: 24 MB / 1 MB-block set with a 1 MB mid-file
  deletion repaired in seconds; log showed the per-file scan, 10 shifted blocks
  found at new offsets, 2 reconstructed from RS; rebuilt file MD5 == stored
  full-file hash exactly. **39/39 unit tests pass** (new regression test
  `ShiftedBlocksTests.ScansLargeFileQuicklyAndLogsProgress`: 16 MB / 1 MB block
  must finish < 60 s and log "shifted offsets").
- v1.3.0 (2026-11-29): repair of files with a missing chunk in the middle
  (shifted blocks), safe verified reassembly (temp file → full MD5 verify →
  swap, original kept `<name>.1`), `RollingCrc32` sliding CRC-32 window.
- v1.2.0: scrollable Monitor log; salvage damaged .par2 volumes; match renamed
  parts `.001.1`; log repair/.par2 deletion; quiet re-scan.
- Older releases: see git tags + CHANGELOG.md.

## Decisions
- Distribute as a **GitHub Release asset**, NOT in git (`dist/`, `dist-cli/`
  are gitignored). A "release" = bump `<Version>` in Par2.App.csproj (+
  Par2.Cli.csproj) + CHANGELOG + README + this file → commit+push+tag →
  build win-x64 → GH release asset `parpar-<ver>-win-x64.exe`.
- Default publish = zero-install self-contained single-file (~68 MB) so users
  double-click with nothing installed.
- WPF cross-compiles from Linux via `EnableWindowsTargeting=true`; build with
  the .NET 10 SDK, app targets net8.0-windows.
- Shift-scan correctness: test data must be **random (non-periodic)** —
  periodic data lets the window scan falsely match a recurring block.
- A set is re-processed only when its fingerprint changes; a file we ourselves
  just verified (mtime in SetState.Verified) is treated as unchanged.

## Open
- Possible future: code-signing (unsigned now → Smart Screen warning),
  `.zip`/Inno installer.
- User standing preference: ALWAYS commit + push + cut a release when app work
  is done; do not wait to be asked.
- User's test data on the VM: `C:\Users\dev\Desktop\Shared\testset1` (damaged),
  `testset2` (healthy), `testset3` (mid-file deletion: 63 shifted + 62 truly
  missing; target MD5 `fe86fccf9548596f036fd4392440100f`).

## Notes
- Build: `dotnet build Par2.sln -c Release`
- Test: `DOTNET_ROLL_FORWARD=Major dotnet test Par2.sln -c Release`
  (sandbox has only the .NET 10 runtime; tests target net8.0).
- Publish GUI (no pwsh in sandbox):
  `dotnet publish Par2.App/Par2.App.csproj -c Release -r win-x64 -p:DebugType=none -p:PublishSingleFile=true --self-contained true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist`
- Publish CLI for VM testing:
  `dotnet publish Par2.Cli/Par2.Cli.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -o dist-cli`
  then add `"rollForward": "Major"` under runtimeOptions in
  `par2.runtimeconfig.json` (VM has .NET 10; CLI is framework-dependent).
  **Copy the WHOLE dir to the VM** (`scp dist-cli/* winvm:C:/work/`) — copying
  only par2.exe+par2.dll leaves a stale Par2.Core.dll and runs old code.
- GitHub API (release + upload): use the **`$GITHUB_TOKEN` env var** (the PAT
  in the git remote 401s on the API). Create the release with a POST, then
  upload the asset with a **raw binary PUT** to `upload_url?name=...`
  (Python `urllib.request.Request(url, data=bytes, method="PUT",
  headers={"Content-Type":"application/octet-stream"})`). DO NOT use
  `curl -F`/multipart: that endpoint stores the raw body, so `-F` uploads the
  multipart envelope (boundary at byte 0) — looked valid by name/size but was
  not a PE. Always verify by downloading the asset and comparing md5.
- Monitor e2e recipe (CLI): damage a source block → `par2 monitor -t2 -k <dir>`
  → expect scan summary, per-file "repaired", "Repaired N block(s).", then a
  quiet second pass; with default (no -k) expect "verified, removed N .par2
  file(s)".
- Verify a GUI exe over SSH: `Start-Process -PassThru` reports
  MainWindowHandle=0 (cross-session) even when running fine; check the
  Application event log for `.NET Runtime`/`Application Error` events instead.
