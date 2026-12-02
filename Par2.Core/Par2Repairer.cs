namespace Par2.Core;

public enum RepairStatus
{
    Ok,                 // everything verified
    Repaired,           // damaged blocks were reconstructed
    NotEnoughRecovery,  // not enough recovery blocks to repair
    NotRepairable,      // damage beyond what recovery can fix
    NoFiles,            // no source files found
    Error
}

public sealed record FileReport(string Name, string? Path, int BlockCount, int MissingBlocks, string Problem);

public sealed record RepairReport(
    RepairStatus Status,
    int SourceFileCount,
    int SourceBlockCount,
    int MissingBlocks,
    int RecoveryBlocksAvailable,
    IReadOnlyList<FileReport> Files,
    string Message);

/// <summary>
/// Verifies and repairs a PAR 2.0 recovery set by checking the source files
/// in <c>baseDirectory</c> against the set's verification packets, and
/// reconstructing any damaged or missing blocks.
///
/// A source file is considered intact if its full-file MD5 matches the
/// description packet's <c>hashfull</c>. Otherwise each block's hash and CRC
/// are checked against the verification packet; blocks that do not match are
/// marked missing and are reconstructed with Reed-Solomon.
/// </summary>
public sealed class Par2Repairer
{
    private readonly Action<string> _log;
    private readonly bool _quiet;

    // The progress object for the current run, kept as a field so the
    // long-running per-byte scans (shifted-block search, whole-file hashing)
    // can keep the UI progress bar moving while they work.
    private IProgress<int>? _progress;
    private DateTime _lastProgressAt = DateTime.MinValue;

    public Par2Repairer(Action<string>? log = null, bool quiet = false)
    {
        _log = log ?? (_ => { });
        _quiet = quiet;
    }

    private void Log(string message)
    {
        if (!_quiet)
            _log(message);
    }

    /// <summary>
    /// Report progress at most once per second, so the long per-byte scans
    /// (shifted-block search, whole-file hash of many candidate files) keep a
    /// UI progress bar moving and never look frozen.
    /// </summary>
    private void ReportProgressThrottled(int percent)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastProgressAt).TotalSeconds >= 1)
        {
            _lastProgressAt = now;
            _progress?.Report(percent);
        }
    }

    /// <summary>
    /// Run the repair. <paramref name="progress"/> (optional) is called with a
    /// percentage 0-100 as the repair advances, so a UI can show a progress
    /// bar for the set being repaired.
    /// </summary>
    public async Task<RepairReport> RunAsync(RecoverySet set, string baseDirectory, bool repair, CancellationToken ct = default, IProgress<int>? progress = null)
    {
        _progress = progress;
        _lastProgressAt = DateTime.MinValue;
        if (set.Main is not { } main)
            return new RepairReport(RepairStatus.Error, 0, 0, 0, set.Recovery.Count, Array.Empty<FileReport>(), "No main packet found for this set.");

        long blockSize = (long)set.BlockSize;
        var fileIds = main.FileIds;

        // Candidate data files (everything in baseDirectory that is not a par2).
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bySize = new Dictionary<long, List<string>>();
        var candidates = new List<string>();
        // Downloaders and file managers often rename the parts of a split
        // archive: "movie.7z.001" may arrive as "movie.7z.001.1" (or the whole
        // single-file archive as "movie.7z.1"). Expected name + a separator +
        // any numeric suffix is tried as a last resort; a candidate this way
        // must still prove itself against the set's block hashes, so a wrong
        // file is never matched.
        var bySuffix = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(baseDirectory))
        {
            foreach (var f in Directory.EnumerateFiles(baseDirectory))
            {
                if (f.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
                    continue;
                var info = new FileInfo(f);
                if (!info.Exists)
                    continue;
                candidates.Add(f);
                byName[info.Name] = f;
                if (!bySize.TryGetValue(info.Length, out var list))
                    bySize[info.Length] = list = new List<string>();
                list.Add(f);
                int dot = info.Name.LastIndexOf('.');
                if (dot > 0 && int.TryParse(info.Name[(dot + 1)..], out _))
                {
                    string stem = info.Name[..dot];
                    if (!bySuffix.TryGetValue(stem, out var suff))
                        bySuffix[stem] = suff = new List<string>();
                    suff.Add(f);
                }
            }
        }

        var reports = new List<FileReport>();
        var perFile = new (int Blocks, string? Path, bool Full, bool[] Present, long[] Offsets)[fileIds.Length];
        int totalBlocks = 0;

        // ---- Match each description to a file and determine block presence ----
        for (int fi = 0; fi < fileIds.Length; fi++)
        {
            ct.ThrowIfCancellationRequested();
            var desc = set.Descriptions.FirstOrDefault(d => fileIds[fi].Equals(d.FileId));
            if (desc == null)
            {
                perFile[fi] = (0, null, false, Array.Empty<bool>(), Array.Empty<long>());
                continue;
            }
            var verif = set.Verifications.FirstOrDefault(v => desc.FileId.Equals(v.FileId));
            var matched = await MatchAndVerifyAsync(desc, verif, byName, bySize, bySuffix, candidates, blockSize, ct);
            perFile[fi] = matched;
            int missing = matched.Present.Count(p => !p);
            reports.Add(new FileReport(desc.FileName, matched.Path, matched.Blocks, missing, DescribeProblem(matched)));
            totalBlocks += matched.Blocks;
        }

        if (totalBlocks == 0)
        {
            if (reports.Count > 0 && set.Recovery.Count > 0)
                return new RepairReport(RepairStatus.NoFiles, fileIds.Length, 0, 0, set.Recovery.Count, reports,
                    "No source blocks could be matched yet (the downloaded files do not match this set's description); waiting for the download to settle.");
            return new RepairReport(RepairStatus.NoFiles, fileIds.Length, 0, 0, set.Recovery.Count, reports, "No source files could be associated with this set.");
        }

        // Build the global arrays in main.FileIds order.
        var globalPresent = new bool[totalBlocks];
        var blockFile = new int[totalBlocks];
        var blockInFile = new int[totalBlocks];
        var blockOffset = new long[totalBlocks];
        int pos = 0;
        for (int fi = 0; fi < fileIds.Length; fi++)
        {
            for (int b = 0; b < perFile[fi].Blocks; b++)
            {
                globalPresent[pos] = perFile[fi].Present[b];
                blockFile[pos] = fi;
                blockInFile[pos] = b;
                blockOffset[pos] = perFile[fi].Offsets[b];
                pos++;
            }
        }

        int missingCount = globalPresent.Count(p => !p);
        int available = set.Recovery.Count;

        // True when any present block was found somewhere other than its
        // canonical offset (b * blockSize): the file has a gap, so later
        // blocks sit earlier than expected. In-place patching would then
        // overwrite healthy data, so the result is assembled as a fresh file.
        bool hasShifted = false;
        for (int g = 0; g < totalBlocks && !hasShifted; g++)
            if (globalPresent[g] && blockOffset[g] != (long)blockInFile[g] * blockSize)
                hasShifted = true;
        if (hasShifted && missingCount > 0)
            Log("Blocks are found shifted in the file (data missing mid-file); the repaired file will be written as a new file and verified.");

        Log($"You have {totalBlocks - missingCount} out of {totalBlocks} source blocks.");
        if (missingCount > 0)
        {
            Log($"You are missing {missingCount} source block(s).");
            if (available < missingCount)
            {
                int need = missingCount - available;
                Log($"You need {need} more recovery block(s) to repair this set.");
                return new RepairReport(RepairStatus.NotEnoughRecovery, fileIds.Length, totalBlocks, missingCount, available, reports,
                    $"Need {need} more recovery block(s).");
            }
        }

        if (missingCount == 0 && !hasShifted)
        {
            Log("All source files are intact.");
            return new RepairReport(RepairStatus.Ok, fileIds.Length, totalBlocks, 0, available, reports, "All source files verified OK.");
        }

        // Every block is present but some sit at a shifted offset (a
        // mid-file deletion moved them earlier): no Reed Solomon is needed,
        // the file just has to be reassembled with each block at its
        // canonical offset.
        if (missingCount == 0)
        {
            if (!repair)
            {
                Log("All source blocks are present but out of order; run repair to reassemble the file.");
                return new RepairReport(RepairStatus.NotRepairable, fileIds.Length, totalBlocks, 0, available, reports,
                    "All blocks present but shifted (data missing mid-file); run repair to reassemble.");
            }
            Log("All source blocks are present but out of order (data missing mid-file); reassembling the file.");
            var (swapped0, written0) = await BuildNewFilesAsync(set, perFile, fileIds, blockInFile, blockOffset,
                Array.Empty<byte[]>(), new List<int>(), blockSize, totalBlocks, ct, progress);
            ReportProgress(progress, 1, 1, 0, 0, 1); // 100
            if (!swapped0)
                return new RepairReport(RepairStatus.NotRepairable, fileIds.Length, totalBlocks, 0, available, reports,
                    "Reassembled file failed its final verification; the original was left in place.");
            Log($"Wrote {written0} bytes to disk.");
            return new RepairReport(RepairStatus.Repaired, fileIds.Length, totalBlocks, 0, available, reports,
                "Reassembled the file: all blocks were present but shifted by a mid-file deletion.");
        }

        if (!repair)
        {
            Log($"{missingCount} source block(s) need repair. Run repair to reconstruct them.");
            return new RepairReport(RepairStatus.NotRepairable, fileIds.Length, totalBlocks, missingCount, available, reports,
                $"{missingCount} block(s) damaged; run repair to fix.");
        }

        // ---- Choose the lowest-missingCount recovery exponents ----
        var chosen = set.Recovery.Keys.OrderBy(e => e).Take(missingCount).ToList();

        // ---- Build the RS matrix ----
        Log("Computing Reed Solomon matrix.");
        var rs = new ReedSolomon();
        rs.SetInput(globalPresent);
        foreach (int e in chosen)
            rs.SetOutput(true, e);

        if (!rs.Compute(out string? error))
            return new RepairReport(RepairStatus.NotRepairable, fileIds.Length, totalBlocks, missingCount, available, reports, error ?? "Reed Solomon failure.");

        // ---- Allocate output buffers ----
        var outputs = new byte[missingCount][];
        for (int r = 0; r < missingCount; r++)
            outputs[r] = new byte[blockSize];

        // ---- Input order: present data (global order) then chosen recovery ----
        var presentGlobal = new List<int>();
        for (int g = 0; g < totalBlocks; g++)
            if (globalPresent[g])
                presentGlobal.Add(g);

        int totalInput = presentGlobal.Count + chosen.Count;
        int progressBase = 10;
        int progressSpan = 75; // data+recovery input fills 10..85; writing fills 85..100

        ReportProgress(progress, 0, totalInput, progressBase, progressSpan, 1);

        Log("Repairing source blocks.");
        var inputBuf = new byte[blockSize];
        int inputIndex = 0;

        foreach (int g in presentGlobal)
        {
            ct.ThrowIfCancellationRequested();
            int fi = blockFile[g];
            int b = blockInFile[g];
            var (pfBlocks, pfPath, pfFull, pfPresent, pfOffsets) = perFile[fi];
            if (pfPath == null)
                continue;
            // Blocks are read from the offset they were found at, not their
            // canonical position: a mid-file deletion shifts later blocks
            // earlier, so b * blockSize is wrong for them.
            long at = pfOffsets[b];
            await ReadRangeZeroPaddedAsync(pfPath, at, blockSize, inputBuf, ct);
            rs.Process((int)blockSize, inputIndex, inputBuf, outputs);
            inputIndex++;
            ReportProgress(progress, inputIndex, totalInput, progressBase, progressSpan, 1);
        }

        foreach (int e in chosen)
        {
            ct.ThrowIfCancellationRequested();
            // Recovery data is read from disk on demand (only the blocks this
            // repair needs), never kept by the scanner.
            byte[] recData = set.Recovery[e].ReadData();
            if (recData.Length == 0)
                return new RepairReport(RepairStatus.NotRepairable, fileIds.Length, totalBlocks, missingCount, available, reports,
                    $"Recovery block {e} could not be read (its .par2 file changed or was removed); try again once the download settles.");
            if (recData.Length > blockSize)
                recData = recData[..(int)blockSize];
            rs.Process((int)blockSize, inputIndex, recData, outputs);
            inputIndex++;
            ReportProgress(progress, inputIndex, totalInput, progressBase, progressSpan, 1);
        }

        // ---- Write the reconstructed blocks back ----
        Log("Writing recovered data.");
        var missingGlobals = new List<int>();
        for (int g = 0; g < totalBlocks; g++)
            if (!globalPresent[g])
                missingGlobals.Add(g);

        long totalWritten = 0;
        if (hasShifted)
        {
            // Blocks are out of alignment: patching in place would overwrite
            // healthy data. Reassemble the file fresh — every present block
            // from the offset it was found at, every missing block from the
            // reconstruction — verify the whole file, then swap it in.
            var (swapped, written) = await BuildNewFilesAsync(set, perFile, fileIds, blockInFile, blockOffset,
                outputs, missingGlobals, blockSize, totalBlocks, ct, progress);
            totalWritten = written;
            if (!swapped)
                return new RepairReport(RepairStatus.NotRepairable, fileIds.Length, totalBlocks, missingCount, available, reports,
                    "Repaired data was computed but the new file failed its final verification; the original was left in place.");
        }
        else
        {
            for (int r = 0; r < missingCount; r++)
            {
                ct.ThrowIfCancellationRequested();
                int g = missingGlobals[r];
                int fi = blockFile[g];
                int b = blockInFile[g];
                var (pfBlocks, pfPath, pfFull, pfPresent, pfOffsets) = perFile[fi];
                if (pfPath == null)
                    continue;
                var desc = set.Descriptions.FirstOrDefault(d => fileIds[fi].Equals(d.FileId));
                long offset = (long)b * blockSize;
                long writeLen = (long)outputs[r].Length;
                if (desc != null && offset + writeLen > (long)desc.FileLength)
                    writeLen = (long)desc.FileLength - offset;
                if (writeLen <= 0)
                    continue;
                await WriteBlockAsync(pfPath, offset, outputs[r], writeLen, ct);
                totalWritten += writeLen;
                ReportProgress(progress, r + 1, missingCount, 85, 15, 0);
            }
        }

        ReportProgress(progress, 1, 1, 0, 0, 1); // 100
        Log($"Wrote {totalWritten} bytes to disk.");
        return new RepairReport(RepairStatus.Repaired, fileIds.Length, totalBlocks, missingCount, available, reports,
            $"Repaired {missingCount} block(s).");
    }

    /// <summary>
    /// Rebuild every damaged source file from scratch — present blocks copied
    /// from the offset they were found at, missing blocks from the Reed
    /// Solomon reconstruction — write each to a temp file, verify the whole
    /// file against its stored full-file MD5, and only then swap it into
    /// place (the damaged original is kept as "&lt;name&gt;.1"). Used when
    /// blocks were found shifted, where patching in place would overwrite
    /// healthy data. Returns (didSwap, bytesWritten).
    /// </summary>
    private async Task<(bool Ok, long BytesWritten)> BuildNewFilesAsync(
        RecoverySet set, (int Blocks, string? Path, bool Full, bool[] Present, long[] Offsets)[] perFile,
        Md5Hash[] fileIds, int[] blockInFile, long[] blockOffset,
        byte[][] outputs, List<int> missingGlobals, long blockSize, int totalBlocks,
        CancellationToken ct, IProgress<int>? progress)
    {
        var outputsByGlobal = new Dictionary<int, byte[]>();
        for (int r = 0; r < missingGlobals.Count; r++)
            outputsByGlobal[missingGlobals[r]] = outputs[r];

        // Global base offset of each file's blocks (files are laid out in
        // main.FileIds order), so (fi, b) -> global index is a prefix sum.
        var baseOf = new int[fileIds.Length];
        int acc = 0;
        for (int fi = 0; fi < fileIds.Length; fi++)
        {
            baseOf[fi] = acc;
            acc += perFile[fi].Blocks;
        }

        bool anySwap = false;
        long bytesWritten = 0;
        var copyBuf = new byte[(int)blockSize];
        long done = 0;

        for (int fi = 0; fi < perFile.Length; fi++)
        {
            ct.ThrowIfCancellationRequested();
            var pf = perFile[fi];
            var desc = set.Descriptions.FirstOrDefault(d => fileIds[fi].Equals(d.FileId));
            if (pf.Path == null || desc == null || pf.Full)
                continue; // intact or unmatched: nothing to rebuild

            string tmp = Path.Combine(Path.GetDirectoryName(pf.Path)!, "." + Path.GetFileName(pf.Path) + ".parpar.tmp");
            try
            {
                await using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    for (int b = 0; b < pf.Blocks; b++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long canonical = (long)b * blockSize;
                        long writeLen = (long)blockSize;
                        if (canonical + writeLen > (long)desc.FileLength)
                        {
                            writeLen = (long)desc.FileLength - canonical;
                            if (writeLen <= 0)
                                break;
                        }
                        int g = baseOf[fi] + b;
                        if (outputsByGlobal.TryGetValue(g, out var rec))
                        {
                            await outFs.WriteAsync(rec.AsMemory(0, (int)writeLen), ct);
                        }
                        else
                        {
                            // Present block: copy it from the offset it was
                            // found at (its canonical offset when not shifted).
                            await ReadRangeZeroPaddedAsync(pf.Path, blockOffset[g], blockSize, copyBuf, ct);
                            await outFs.WriteAsync(copyBuf.AsMemory(0, (int)writeLen), ct);
                        }
                        bytesWritten += writeLen;
                        if (++done % 16 == 0)
                            ReportProgress(progress, (int)done, totalBlocks, 85, 15, 0);
                    }
                }

                // Verify the rebuilt file before touching the original.
                ct.ThrowIfCancellationRequested();
                if (!desc.HashFull.Equals(await Md5OfAsync(tmp, ct)))
                {
                    Log($"Repaired '{Path.GetFileName(pf.Path)}' failed its final verification; the original was left in place.");
                    return (anySwap, bytesWritten);
                }

                string backup = pf.Path + ".1";
                if (File.Exists(backup))
                    File.Delete(backup);
                File.Move(pf.Path, backup);
                File.Move(tmp, pf.Path);
                anySwap = true;
                Log($"Repaired '{Path.GetFileName(pf.Path)}'; the damaged original was kept as '{Path.GetFileName(backup)}'.");
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        return (anySwap, bytesWritten);
    }

    /// <summary>Map done/total work units onto a percentage range of the bar.</summary>
    private static void ReportProgress(IProgress<int>? progress, int done, int total, int basePercent, int spanPercent, int last)
    {
        if (progress == null || total <= 0)
            return;
        int percent = basePercent + (int)((long)done * spanPercent / total);
        if (last == 1)
            percent = basePercent + spanPercent;
        if (percent > 100)
            percent = 100;
        progress.Report(percent);
    }

    private static string DescribeProblem((int Blocks, string? Path, bool Full, bool[] Present, long[] Offsets) f)
    {
        if (f.Path == null)
            return "not found";
        if (f.Full)
            return "ok";
        int missing = f.Present.Count(p => !p);
        return missing == 0 ? "ok" : $"damaged ({missing} block(s))";
    }

    // ---- Matching and per-block verification ----

    private async Task<(int Blocks, string? Path, bool Full, bool[] Present, long[] Offsets)> MatchAndVerifyAsync(
        Par2Packet desc, Par2Packet? verif, Dictionary<string, string> byName,
        Dictionary<long, List<string>> bySize, Dictionary<string, List<string>> bySuffix,
        List<string> candidates, long blockSize, CancellationToken ct)
    {
        int blocks = (int)(((long)desc.FileLength + blockSize - 1) / blockSize);
        string name = desc.FileName;

        // Candidate selection, most specific first (the same strategy
        // QuickPar/par2cmdline use):
        //  1. exact file name;
        //  2. the expected name with a numeric suffix (renamed download part,
        //     e.g. "movie.7z.001" arrived as "movie.7z.001.1");
        //  3. any file of exactly the expected size.
        // A single candidate of the right size is accepted even when its full
        // hash does not match (the file may be damaged — block verification
        // below decides the real state). With several size-matching files the
        // full hash is used to pick the right one.
        string? candidate = null;
        if (byName.TryGetValue(name, out var named))
        {
            candidate = named;
        }
        else if (bySuffix.TryGetValue(name, out var suffixed))
        {
            var sized = new List<string>();
            foreach (var f in suffixed)
                if (new FileInfo(f).Length == (long)desc.FileLength)
                    sized.Add(f);
            candidate = await PickCandidateAsync(sized);
        }
        else if (bySize.TryGetValue((long)desc.FileLength, out var sizedFiles) && sizedFiles.Count > 0)
        {
            candidate = await PickCandidateAsync(sizedFiles);
        }

        if (candidate == null)
            return (blocks, null, false, new bool[blocks], new long[blocks]);

        // With exactly one candidate of the right size, accept it: the file
        // may well be damaged (a full-hash mismatch is expected in that case),
        // and the verification below decides its real state. With several,
        // the full hash picks the right one.
        async Task<string?> PickCandidateAsync(List<string> list)
        {
            if (list.Count == 1)
                return list[0];
            foreach (var f in list)
            {
                ct.ThrowIfCancellationRequested();
                if (desc.HashFull.Equals(await Md5OfAsync(f, ct)))
                    return f;
            }
            return null;
        }

        var fullHash = await Md5OfAsync(candidate, ct);
        bool fullMatch = desc.HashFull.Equals(fullHash);
        var offsets = new long[blocks];
        for (int b = 0; b < blocks; b++)
            offsets[b] = (long)b * blockSize;
        if (fullMatch)
        {
            return (blocks, candidate, true, Enumerable.Repeat(true, blocks).ToArray(), offsets);
        }

        // Damaged: verify block by block against the verification packet.
        var present = new bool[blocks];
        if (verif == null)
        {
            return (blocks, candidate, false, present, offsets);
        }

        var buf = new byte[blockSize];
        for (int b = 0; b < blocks; b++)
        {
            ct.ThrowIfCancellationRequested();
            long offset = (long)b * blockSize;
            if (offset >= (long)desc.FileLength)
                break;
            await ReadBlockZeroPaddedAsync(candidate, b, blockSize, buf, ct);
            var h = Md5Context.HashBytes(buf);
            uint crc = Crc32.BlockCrc(buf, (int)blockSize);
            present[b] = b < verif.BlockCount && verif.Entries[b].Hash.Equals(h) && verif.Entries[b].Crc == crc;
        }

        // A mid-file deletion shifts every later block earlier in the file, so
        // the aligned check above marks them missing even though their bytes
        // are still in the file. Recover them with a sliding window scan over
        // the candidate files, looking for the missing blocks' hashes at
        // arbitrary offsets (the same technique QuickPar uses). Blocks found
        // this way are later read back from the offset where they were found.
        int stillMissing = 0;
        for (int b = 0; b < blocks; b++)
            if (!present[b])
                stillMissing++;
        if (stillMissing > 0)
        {
            int recovered = await ScanForMissingBlocksAsync(candidate, candidates, verif, present, offsets, blockSize, stillMissing, ct);
            if (recovered > 0)
                Log($"Found {recovered} missing block(s) at shifted offsets in the file (data deleted mid-file).");
        }

        return (blocks, candidate, false, present, offsets);
    }

    /// <summary>
    /// Find blocks that are missing at their canonical offsets but present
    /// somewhere else in the candidate files. A CRC-32 window the size of a
    /// block is slid over every byte of each file (O(1) per byte); a window
    /// whose CRC matches a missing block's stored CRC is confirmed by MD5 and
    /// the block is recorded at that offset. Returns the number of blocks
    /// found.
    /// </summary>
    private async Task<int> ScanForMissingBlocksAsync(
        string matchedPath, List<string> candidates, Par2Packet verif,
        bool[] present, long[] offsets, long blockSize, int stillMissing, CancellationToken ct)
    {
        var wanted = new Dictionary<uint, List<int>>();
        for (int b = 0; b < present.Length; b++)
        {
            if (present[b] || b >= verif.BlockCount)
                continue;
            if (!wanted.TryGetValue(verif.Entries[b].Crc, out var list))
                wanted[verif.Entries[b].Crc] = list = new List<int>();
            list.Add(b);
        }
        if (wanted.Count == 0)
            return 0;

        // A mid-file deletion shifts every later block earlier *within the
        // same file*, so the missing blocks are always in the matched file (or
        // a renamed copy of it, e.g. a downloader renamed the part). They can
        // never be in another set's parts — those hold different data — so the
        // search is limited to the matched file and its numeric-suffix twins.
        // (Scanning the whole directory here previously made this step take
        // many hours on a directory with a large set.)
        string matchedName = Path.GetFileName(matchedPath);
        var ordered = new List<string> { matchedPath };
        ordered.AddRange(candidates
            .Where(f => !string.Equals(f, matchedPath, StringComparison.OrdinalIgnoreCase))
            .Where(f => IsRenameTwin(Path.GetFileName(f), matchedName)));

        int bsN = (int)blockSize;
        // Total data the search will read (all candidate files that hold at
        // least one block), so progress can fill a 0-10% band as it goes.
        long totalBytes = 0;
        foreach (var f in ordered)
        {
            try { var len = new FileInfo(f).Length; if (len >= bsN) totalBytes += len - bsN; }
            catch { /* file gone; ignore */ }
        }

        var rolling = new RollingCrc32(bsN);
        // The window is a ring buffer: sliding one byte forward moves the head
        // index and writes the new byte into the slot the head vacated, which
        // is O(1). (The old code did a Buffer.BlockCopy of the whole window on
        // every byte, i.e. O(filesize * blockSize), which froze the monitor for
        // hours on a large file.)
        var ring = new byte[bsN];
        int head = 0;
        var confirm = new Md5Context();
        var chunk = new byte[81920];
        int recovered = 0;
        long scannedBytes = 0;
        var lastHeartbeat = DateTime.UtcNow;

        foreach (var file in ordered)
        {
            ct.ThrowIfCancellationRequested();
            await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            int read = 0;
            while (read < bsN)
            {
                int want = Math.Min(chunk.Length, bsN - read);
                int rn = await fs.ReadAsync(chunk, 0, want, ct);
                if (rn <= 0)
                    break;
                Buffer.BlockCopy(chunk, 0, ring, read, rn);
                read += rn;
            }
            if (read < bsN)
                continue; // shorter than one block: cannot hold any block
            head = 0;
            rolling.Start(ring, bsN);
            long winStart = 0;
            long fileLen = fs.Length;
            Log($"Scanning '{Path.GetFileName(file)}' ({fileLen / (1024 * 1024)} MB) for {stillMissing - recovered} missing block(s) at shifted offsets");

            int n;
            while (recovered < stillMissing && (n = await fs.ReadAsync(chunk, 0, chunk.Length, ct)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (wanted.TryGetValue(rolling.Crc, out var list))
                    {
                        foreach (int b in list)
                        {
                            if (present[b])
                                continue;
                            // CRC matched: confirm the whole window by MD5.
                            // The window is not contiguous in the ring, so hash
                            // the tail then the head. (Only done on the rare
                            // CRC hit, so the O(blockSize) cost is negligible.)
                            confirm.Reset();
                            confirm.Update(ring.AsSpan(head, bsN - head));
                            confirm.Update(ring.AsSpan(0, head));
                            if (verif.Entries[b].Hash.Equals(confirm.Final()))
                            {
                                present[b] = true;
                                offsets[b] = winStart;
                                recovered++;
                                Log($"Found missing block at offset {winStart} in '{Path.GetFileName(file)}'");
                            }
                        }
                    }
                    if (recovered >= stillMissing)
                        break;
                    byte dropped = ring[head];
                    ring[head] = chunk[i];
                    head++;
                    if (head == bsN)
                        head = 0;
                    rolling.Slide(dropped, chunk[i]);
                    winStart++;
                }
                scannedBytes += n;
                int percent = totalBytes > 0 ? (int)(10 * scannedBytes / totalBytes) : 10;
                ReportProgressThrottled(percent);
                var now = DateTime.UtcNow;
                if ((now - lastHeartbeat).TotalMilliseconds >= 5000)
                {
                    lastHeartbeat = now;
                    if (recovered < stillMissing)
                        Log($"  … {scannedBytes / (1024 * 1024)} MB scanned, {recovered} of {stillMissing} missing block(s) found so far");
                }
            }
        }
        return recovered;
    }

    /// <summary>
    /// True when <paramref name="file"/> is the expected part name with a
    /// numeric download suffix ("x.7z.001" -> "x.7z.001.1") or a trailing
    /// ".1"/".2" (a file manager's rename of the expected part). The shifted
    /// search uses this to also look at a renamed copy of the damaged part.
    /// </summary>
    private static bool IsRenameTwin(string file, string expected)
    {
        if (string.Equals(file, expected, StringComparison.OrdinalIgnoreCase))
            return true;
        if (file.StartsWith(expected + ".", StringComparison.OrdinalIgnoreCase))
        {
            int dot = file.LastIndexOf('.');
            if (dot > expected.Length && int.TryParse(file[(dot + 1)..], out _))
                return true;
        }
        if (expected.StartsWith(file + ".", StringComparison.OrdinalIgnoreCase))
        {
            int dot = expected.LastIndexOf('.');
            if (dot > file.Length && int.TryParse(expected[(dot + 1)..], out _))
                return true;
        }
        return false;
    }

    private static Task<Md5Hash> Md5OfAsync(string path, CancellationToken ct)
    {
        return Task.Run(() => Md5Context.HashFile(path), ct);
    }

    private static async Task ReadBlockZeroPaddedAsync(string path, int blockNumber, long blockSize, byte[] dest, CancellationToken ct)
    {
        await ReadRangeZeroPaddedAsync(path, (long)blockNumber * blockSize, blockSize, dest, ct);
    }

    /// <summary>
    /// Read up to <paramref name="blockSize"/> bytes at an arbitrary offset,
    /// zero-padding the tail when the file ends mid-block (the last block of
    /// a file is shorter and is hashed zero-padded).
    /// </summary>
    private static async Task ReadRangeZeroPaddedAsync(string path, long offset, long blockSize, byte[] dest, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        if (offset >= fs.Length)
        {
            Array.Clear(dest, 0, dest.Length);
            return;
        }
        fs.Position = offset;
        int read = await fs.ReadAsync(dest, ct);
        if (read < dest.Length)
            Array.Clear(dest, read, dest.Length - read);
    }

    private static async Task WriteBlockAsync(string path, long offset, byte[] data, long writeLen, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 81920, useAsync: true);
        if (fs.Length < offset + writeLen)
            fs.SetLength(offset + writeLen);
        fs.Position = offset;
        await fs.WriteAsync(data.AsMemory(0, (int)writeLen), ct);
    }
}
