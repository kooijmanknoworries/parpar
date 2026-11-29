# ParPar тАФ project memory

## Status
- **v1.3.0 released 2026-11-29**:
  https://github.com/kooijmanknoworries/parpar/releases/tag/v1.3.0
  тАФ asset `parpar-1.3.0-win-x64.exe`.
  **Repair of files with a missing chunk in the middle (shifted blocks).**
  A mid-file deletion shifts every later block earlier, so the aligned
  position check reported far more missing blocks than are real and the set
  was given up on (the user's `testset3`: 125 "missing" of which 63 were
  intact-but-shifted, only 62 truly missing; QuickPar repaired it, old
  ParPar didn't). Now:
  1. `RollingCrc32` (`Par2.Core/Crc32.cs`): exact sliding CRC-32 window,
     O(1) per byte. Recurrence `state' = T0(state) ^ T^N(tbl[drop]) ^
     tbl[in] ^ C`, `C = T^N(0xFFFFFFFF) ^ T^(N+1)(0xFFFFFFFF)`, drop =
     `data[pos-1]`, in = `data[pos+N-1]`.
  2. `Par2Repairer.ScanForMissingBlocksAsync`: slides a block-sized window
     over candidate files; CRC match тЖТ MD5 confirm; records found offset.
  3. `perFile` tuples carry `long[] Offsets`; present blocks are fed to the
     RS solver from their *found* offset; `hasShifted` тЖТ rebuild via
     `BuildNewFilesAsync` (temp file тЖТ full-file MD5 verify тЖТ swap, original
     kept as `<name>.1`); in-place patching only when nothing shifted.
  Verified on the Windows 11 VM with the win-x64 build: repaired the user's
  real `C:\Users\dev\Desktop\Shared\testset3` тЖТ MD5
  `fe86fccf9548596f036fd4392440100f` (stored full-file hash), `.par2`
  removed, damaged original kept as `.1`. GUI smoke test: launches, stays
  alive. Build 0 warnings / 0 errors; **38/38 unit tests passing** (incl.
  new `ShiftedBlocksTests`: mid-file deletion, 2 MB case, aligned-damage
  regression, rolling-CRC check).
  NOTE: test test files must use **random (non-periodic)** data тАФ periodic
  data let the shift scan falsely "find" a damaged block's recurring bytes.
- v1.2.0 (2026-11-29): scrollable Monitor log; salvage damaged .par2 volumes;
  match renamed parts `.001.1`; log repair/.par2 deletion; quiet re-scan.
- v1.1.1 / v1.1.0 / v1.0.0 see git tags + CHANGELOG.md.

## Decisions
- Distribute the binary as a **GitHub Release asset**, NOT in git (~68 MB PE;
  `dist/`, `dist-cli/` are gitignored). A "release" = bump `<Version>` in
  Par2.App.csproj + tag + GH release upload.
- Default publish = zero-install self-contained single-file (~68 MB) so users
  double-click with nothing installed.
- WPF cross-compiles from Linux via `EnableWindowsTargeting=true`; build with
  the .NET 10 SDK, app targets net8.0-windows.
- Source-file matching must accept a numeric suffix (`.1`, `.2`, тАж) after the
  expected part name, because downloaders rename split-archive parts; but the
  file is always re-verified block-by-block so a wrong file is never matched.
- A set is re-processed only when its fingerprint changes; a file we ourselves
  just verified (mtime recorded in SetState.Verified) is treated as unchanged
  so a repair's own write does not trigger a re-scan.

## Open
- Possible future: code-signing (unsigned now тЖТ Smart Screen warning),
  `.zip`/Inno installer.
- User standing preference: ALWAYS commit + push + cut a release when app work
  is done; do not wait to be asked.
- User's test data: `C:\Users\dev\Desktop\Shared\testset1` (damaged, parts
  `...7z.00N.1`, 6/11 volumes damaged), `testset2` (healthy single 7z),
  `testset3` (mid-file deletion: 125 blocks "missing" at canonical offsets,
  63 intact-but-shifted + 62 truly missing, 100 recovery blocks; target MD5
  `fe86fccf9548596f036fd4392440100f`) — **repaired by v1.3.0 on the VM**
  (damaged original kept as `...7z.1`). Sandbox copies: `/tmp/testset3`
  (damaged), `/tmp/testset3_now`. Backups at `testset1_bk` / `testset2_bk`.

## Notes
- Build: `dotnet build Par2.sln -c Release`
- Test: `DOTNET_ROLL_FORWARD=Major dotnet test Par2.sln -c Release`
  (sandbox has only the .NET 10 runtime; tests target net8.0).
- Publish GUI (no pwsh in sandbox):
  `dotnet publish Par2.App/Par2.App.csproj -c Release -r win-x64 -p:DebugType=none -p:PublishSingleFile=true --self-contained true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist`
- Publish CLI for VM testing: `dotnet publish Par2.Cli/Par2.Cli.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -o dist-cli`
  then add `"rollForward": "Major"` under runtimeOptions in `par2.runtimeconfig.json`
  (the VM has .NET 10; the CLI is framework-dependent).
- GitHub API (create release + upload): use the **`$GITHUB_TOKEN` env var** тАФ
  the PAT embedded in the git remote does NOT work against the API (401).
  Create: `curl -X POST -H "Authorization: Bearer $GITHUB_TOKEN" -H
  "Accept: application/vnd.github+json"
  https://api.github.com/repos/kooijmanknoworries/parpar/releases -d '{...}'`
  then upload the asset with a **raw binary PUT** to `upload_url?name=...`
  (Python `urllib.request.Request(url, data=file_bytes, method="PUT",
  headers={"Content-Type":"application/octet-stream", ...})`). DO NOT use
  `curl -F`/multipart: that endpoint stores the *raw request body*, so
  `-F` uploads the whole multipart envelope (boundary at byte 0) as the
  asset — it looked valid by name/size but was not a PE. Always verify by
  downloading the asset and comparing md5 with the local file.
- Monitor e2e recipe (CLI): damage a source block тЖТ `par2 monitor -t5 -k <dir>`
  тЖТ expect scan summary, per-file "repaired", "Repaired N block(s).", then a
  quiet second pass (no re-verify); with default (no -k) expect
  "verified, removed N .par2 file(s)". A damaged volume logs
  "has damaged data but was still used: N damaged packet(s)" once.
- Verify a GUI exe over SSH: `Start-Process -PassThru` reports
  MainWindowHandle=0 (cross-session) even though it is running fine; check the
  Application event log for `.NET Runtime`/`Application Error` events instead.
  VM GUI lives at `C:\work\parpar-pub\parpar.exe`.
