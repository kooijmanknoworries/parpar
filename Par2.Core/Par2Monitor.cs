using System.Text;

namespace Par2.Core;

/// <summary>
/// One repair in progress, for UI status bars: which set, which file of the
/// set is being written, and the percentage of the set completed.
/// </summary>
public sealed record RepairProgress(string SetId, int Percent, string? CurrentFile);

public sealed class MonitorOptions
{
    /// <summary>Seconds between directory scans. Default 5.</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>
    /// After a set's files are verified intact or fully repaired, delete the
    /// set's .par2 files so the download folder does not fill up. Default
    /// true.
    /// </summary>
    public bool RemoveParFilesAfterRepair { get; set; } = true;

    public bool Quiet { get; set; }

    public Action<string>? Log { get; set; } = Console.WriteLine;

    /// <summary>
    /// Called with <see cref="null"/> when no set is being repaired and with
    /// progress updates (percentage 0-100) while a set is repaired.
    /// </summary>
    public Action<RepairProgress?>? RepairProgress { get; set; }

    public void Report(string message, bool onlyWhenNotQuiet = false)
    {
        if (!Quiet || !onlyWhenNotQuiet)
            Log?.Invoke(message);
    }
}

/// <summary>
/// Watches a directory for PAR 2.0 recovery sets and automatically starts a
/// repair as soon as a set has enough recovery data.
///
/// Sets are processed one at a time, in order. A repair is attempted for each
/// set that is ready to be checked; if the set's files need repair but there
/// are not enough recovery blocks, the monitor says so and simply moves on to
/// the next set — it never blocks on one incomplete set. A set that still
/// needs repair is revisited on later scans as recovery files arrive. When a
/// set is verified or repaired, its .par2 files are removed (unless
/// <see cref="MonitorOptions.RemoveParFilesAfterRepair"/> is off).
/// </summary>
public sealed class Par2Monitor
{
    private sealed class SetState
    {
        public bool Attempted;
        public string? Fingerprint;
        public string? Announced;
        // Name -> last write time of each file as it was when we last
        // verified it, so our own repair writes do not count as a change.
        public Dictionary<string, DateTime> Verified = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly string _directory;
    private readonly MonitorOptions _opt;
    private readonly Dictionary<string, SetState> _state = new(StringComparer.Ordinal);

    public Par2Monitor(string directory, MonitorOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Directory is required.", nameof(directory));
        _directory = Path.GetFullPath(directory);
        _opt = options ?? new MonitorOptions();
    }

    /// <summary>Continuously monitor the directory until cancelled.</summary>
    public async Task MonitorAsync(CancellationToken ct = default)
    {
        _opt.Report($"Watching '{_directory}' every {Math.Max(1, _opt.IntervalSeconds)}s; " +
                    $"repairing sets as soon as enough recovery blocks are present (sets that are still incomplete are revisited on later scans).");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                _opt.Report($"Monitor error: {e.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _opt.IntervalSeconds)), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
        _opt.RepairProgress?.Invoke(null);
    }

    /// <summary>Run a single scan/repair cycle (returns when the scan is done).</summary>
    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        var scan = Par2Scanner.ScanDirectory(_directory);

        AnnounceScanSummary(scan);
        foreach (var bad in scan.Unreadable)
        {
            var key = Path.GetFileName(bad.Path);
            var st = GetFileState(key);
            if (st.Announced != bad.Reason)
            {
                st.Announced = bad.Reason;
                _opt.Report($"'{key}' is not a usable PAR 2 file: {bad.Reason}");
            }
        }
        // One stable summary per damaged volume (the scanner reports a line
        // per damaged packet; the volume stays damaged between scans, so the
        // summary must not depend on packet offsets or it would re-announce).
        foreach (var bad in scan.Damaged
                     .GroupBy(x => Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase))
        {
            int count = bad.Count();
            string first = bad.First().Reason;
            string detail = first.IndexOf("at offset", StringComparison.Ordinal) >= 0
                ? first[..first.IndexOf("at offset", StringComparison.Ordinal)]
                : first;
            string reason = count > 1 ? $"{count} damaged packet(s) ({detail})" : detail;
            var key = bad.Key;
            var st = GetFileState(key);
            if (st.Announced != reason)
            {
                st.Announced = reason;
                _opt.Report($"'{key}' has damaged data but was still used: {reason}");
            }
        }

        foreach (var set in scan.Sets)
        {
            ct.ThrowIfCancellationRequested();
            await ProcessSetAsync(set, ct);
        }
    }

    private readonly Dictionary<string, SetState> _fileState = new(StringComparer.OrdinalIgnoreCase);

    private SetState GetFileState(string name)
    {
        if (!_fileState.TryGetValue(name, out var state))
        {
            state = new SetState();
            _fileState[name] = state;
        }
        return state;
    }

    // One line per scan, logged only when the summary changes, so the user
    // always sees what the monitor is looking at and why it is (or is not)
    // waiting.
    private string? _lastSummary;

    private void AnnounceScanSummary(Par2Scanner.ScanResult scan)
    {
        // A damaged volume counts once: it is both in its set's files and in
        // the damaged list.
        var inSets = new HashSet<string>(
            scan.Sets.SelectMany(s => s.Files), StringComparer.OrdinalIgnoreCase);
        int parFiles = inSets.Count
            + scan.Unreadable.Count(u => !inSets.Contains(u.Path))
            + scan.Damaged.Count(u => !inSets.Contains(u.Path));

        int ready = 0, noMain = 0, noRecovery = 0;
        foreach (var set in scan.Sets)
        {
            if (!set.HasMain)
                noMain++;
            else if (set.Recovery.Count == 0)
                noRecovery++;
            else
                ready++;
        }

        string summary = $"Scan: {parFiles} .par2 file(s) found; " +
                         $"{ready} set(s) with main packet and recovery data, " +
                         $"{noRecovery} set(s) without recovery data yet, " +
                         $"{noMain} set(s) without a main packet yet.";
        if (_lastSummary != summary)
        {
            _lastSummary = summary;
            _opt.Report(summary);
        }
    }

    private string ShortId(string setId) => setId.Length >= 8 ? setId[..8] : setId;

    private SetState GetState(string setId)
    {
        if (!_state.TryGetValue(setId, out var state))
        {
            state = new SetState();
            _state[setId] = state;
        }
        return state;
    }

    private void Announce(SetState state, string key, string message)
    {
        if (state.Announced == key)
            return;
        state.Announced = key;
        _opt.Report(message);
    }

    private async Task ProcessSetAsync(RecoverySet set, CancellationToken ct)
    {
        if (!set.HasMain)
        {
            if (set.Recovery.Count > 0)
                Announce(GetState(set.SetId), $"nomain/{set.Recovery.Count}",
                    $"set {ShortId(set.SetId)}: has {set.Recovery.Count} recovery block(s) but no main packet yet; waiting for the set's main .par2 file");
            return;
        }

        if (set.Recovery.Count == 0)
        {
            Announce(GetState(set.SetId), "none", $"set {ShortId(set.SetId)}: no recovery data yet");
            return;
        }

        var state = GetState(set.SetId);

        // Check the set only when something changed since the last attempt
        // (recovery blocks arrived, a source file was modified, ...). A set
        // that still needs repair is simply revisited on the next scan where
        // its state changed; the monitor never waits on it.
        string fingerprint = ComputeFingerprint(set, state);
        if (state.Attempted && state.Fingerprint == fingerprint)
            return;

        state.Attempted = true;
        state.Fingerprint = fingerprint;

        // Only one set is repaired at a time, in order. The progress callback
        // identifies the set and how far its repair has come, so the UI can
        // show a progress bar that fills to 100% per set.
        var progress = new Progress<int>(p =>
            _opt.RepairProgress?.Invoke(new RepairProgress(set.SetId, p, null)));

        var repairer = new Par2Repairer(_opt.Log, _opt.Quiet);
        RepairReport report;
        try
        {
            _opt.RepairProgress?.Invoke(new RepairProgress(set.SetId, 0, null));
            report = await repairer.RunAsync(set, _directory, repair: true, ct, progress);
        }
        catch (Exception e)
        {
            _opt.Report($"set {ShortId(set.SetId)}: repair error: {e.Message}");
            return;
        }
        finally
        {
            _opt.RepairProgress?.Invoke(null);
        }

        switch (report.Status)
        {
            case RepairStatus.Ok:
                _opt.Report($"set {ShortId(set.SetId)}: all {report.SourceFileCount} file(s) verified OK");
                RememberVerified(state, report);
                state.Fingerprint = ComputeFingerprint(set, state);
                MaybeRemoveParFiles(set, state, verified: true);
                break;
            case RepairStatus.Repaired:
                foreach (var f in report.Files)
                    if (f.Problem != "ok")
                        _opt.Report($"set {ShortId(set.SetId)}: repaired '{f.Name}' ({f.Problem})");
                _opt.Report($"set {ShortId(set.SetId)}: {report.Message}");
                RememberVerified(state, report);
                state.Fingerprint = ComputeFingerprint(set, state);
                MaybeRemoveParFiles(set, state, verified: false);
                break;
            case RepairStatus.NotEnoughRecovery:
                _opt.Report($"set {ShortId(set.SetId)}: not enough recovery blocks yet ({report.RecoveryBlocksAvailable} of {set.RecoveryBlockCount} available, {report.MissingBlocks} source block(s) missing); moving on and waiting for more .par2 files");
                break;
            case RepairStatus.NoFiles:
                _opt.Report($"set {ShortId(set.SetId)}: {report.Message}");
                break;
            default:
                _opt.Report($"set {ShortId(set.SetId)}: {report.Message}");
                break;
        }
    }

    /// <summary>Remove the set's .par2 files after a successful verify/repair.</summary>
    private void MaybeRemoveParFiles(RecoverySet set, SetState state, bool verified)
    {
        if (!_opt.RemoveParFilesAfterRepair)
            return;
        state.Announced = null; // re-announce if the set reappears
        int removed = 0;
        foreach (var file in set.Files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch
            {
                // the file is locked or gone; leave it for a later scan
            }
        }
        if (removed > 0)
            _opt.Report($"set {ShortId(set.SetId)}: {(verified ? "verified, " : "repaired, ")}removed {removed} .par2 file(s)");
        else
            _opt.Report($"set {ShortId(set.SetId)}: .par2 files already gone");
    }

    // A fingerprint of the things that could affect the outcome of a repair:
    // the available/expected recovery counts and, for each file in the set,
    // the identity (size, and last write time) of the file the repairer would
    // match — using the same matching order as the repairer (name, then a
    // numeric-suffix twin of the right size, then a single same-size file).
    // Unrelated files (such as this tool's own log) are deliberately excluded
    // so that ordinary logging does not cause the set to be re-processed.
    //
    // A file whose last write time is one we verified ourselves (recorded in
    // state.Verified after a successful repair/verify) counts as unchanged,
    // even though the repair itself rewrote it; a re-downloaded file gets a
    // new write time and is therefore re-examined.
    private string ComputeFingerprint(RecoverySet set, SetState state)
    {
        var sb = new StringBuilder();
        sb.Append(set.Recovery.Count).Append(':').Append(set.RecoveryBlockCount).Append(':');
        // Which recovery exponents are still missing (a volume with a damaged
        // packet in it contributes only some of its blocks, and the set stays
        // waiting for the rest). Including them in the fingerprint keeps the
        // set from being re-processed on every scan while nothing changes.
        if (set.RecoveryBlockCount > set.Recovery.Count)
        {
            for (int e = 0; e < set.RecoveryBlockCount; e++)
                if (!set.Recovery.ContainsKey(e))
                    sb.Append(e).Append(',');
            sb.Append('|');
        }
        try
        {
            if (Directory.Exists(_directory))
            {
                var byName = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
                var bySize = new Dictionary<long, List<FileInfo>>();
                var bySuffix = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);
                foreach (string f in Directory.EnumerateFiles(_directory))
                {
                    if (f.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var info = new FileInfo(f);
                    if (!info.Exists)
                        continue;
                    byName[info.Name] = info;
                    if (!bySize.TryGetValue(info.Length, out var list))
                        bySize[info.Length] = list = new List<FileInfo>();
                    list.Add(info);
                    int dot = info.Name.LastIndexOf('.');
                    if (dot > 0 && int.TryParse(info.Name[(dot + 1)..], out _))
                    {
                        string stem = info.Name[..dot];
                        if (!bySuffix.TryGetValue(stem, out var suff))
                            bySuffix[stem] = suff = new List<FileInfo>();
                        suff.Add(info);
                    }
                }

                void FilePart(FileInfo? fi)
                {
                    if (fi == null)
                    {
                        sb.Append('-');
                        return;
                    }
                    bool known = state.Verified.TryGetValue(fi.Name, out var seen) && seen == fi.LastWriteTimeUtc;
                    sb.Append(fi.Length).Append(known ? 'g' : 'c');
                }

                foreach (var desc in set.Descriptions.OrderBy(d => d.FileName, StringComparer.Ordinal))
                {
                    sb.Append(desc.FileName).Append('#');
                    if (byName.TryGetValue(desc.FileName, out var named))
                    {
                        FilePart(named);
                    }
                    else if (bySuffix.TryGetValue(desc.FileName, out var suff))
                    {
                        FilePart(suff.FirstOrDefault(fi => fi.Length == (long)desc.FileLength));
                    }
                    else if (bySize.TryGetValue((long)desc.FileLength, out var sized))
                    {
                        FilePart(sized.Count == 1 ? sized[0] : null);
                        if (sized.Count > 1)
                            sb.Append('!').Append(sized.Count);
                    }
                    else
                    {
                        FilePart(null);
                    }
                    sb.Append(';');
                }

                // The presence of the set's own .par2 files matters: a set
                // whose volumes were removed (after a successful repair) or
                // re-added by the downloader must be re-examined.
                foreach (var par2 in set.Files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    sb.Append(Path.GetFileName(par2)).Append(File.Exists(par2) ? 1 : 0).Append(',');
            }
        }
        catch
        {
            // ignore transient directory errors
        }
        return sb.ToString();
    }

    // Record the state of the files as we just verified them, so our own
    // repair writes do not look like a change on the next scan.
    private void RememberVerified(SetState state, RepairReport report)
    {
        foreach (var f in report.Files)
        {
            if (f.Path == null)
                continue;
            try
            {
                state.Verified[Path.GetFileName(f.Path)] = new FileInfo(f.Path).LastWriteTimeUtc;
            }
            catch
            {
                // file vanished; ignore
            }
        }
    }
}
