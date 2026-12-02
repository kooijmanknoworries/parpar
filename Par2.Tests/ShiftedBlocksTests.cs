using Par2.Core;
using Xunit;

namespace Par2.Tests;

/// <summary>
/// A mid-file deletion shifts every later block earlier in the file, so the
/// damaged blocks are not at their canonical offsets. These tests confirm the
/// repairer finds the shifted blocks, reconstructs the truly-missing ones, and
/// reassembles the file so it matches the original exactly.
/// </summary>
public class ShiftedBlocksTests : IDisposable
{
    private readonly string _dir;

    public ShiftedBlocksTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "parpar_shifted_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private byte[] MakeData(int bytes, int seed)
    {
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        return data;
    }

    private RepairStatus _lastStatus;
    private List<string> _lastLog = new();

    private async Task RunRepairAsync()
    {
        var scan = Par2Scanner.ScanDirectory(_dir);
        var set = scan.Sets.Single();
        var log = new List<string>();
        var repairer = new Par2Repairer(log.Add, false);
        var report = await repairer.RunAsync(set, _dir, repair: true);
        _lastStatus = report.Status;
        _lastLog = log;
    }

    [Fact]
    public async Task RepairsFileWithMidFileDeletion()
    {
        int blockSize = 64;
        var original = MakeData(4096, 101);
        string dataFile = Path.Combine(_dir, "movie.mp4");
        File.WriteAllBytes(dataFile, original);

        var opt = new CreateOptions { BlockSize = blockSize, RecoveryBlockCount = 8, RecoveryFileCount = 8, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        // Delete a 200-byte chunk from the middle of the file. Everything
        // after the gap moves 200 bytes earlier; the blocks overlapping the
        // gap are truly lost.
        int gapStart = 2000, gapLen = 200;
        var damaged = new byte[original.Length - gapLen];
        Array.Copy(original, 0, damaged, 0, gapStart);
        Array.Copy(original, gapStart + gapLen, damaged, gapStart, original.Length - (gapStart + gapLen));
        File.WriteAllBytes(dataFile, damaged);

        await RunRepairAsync();

        Assert.Equal(RepairStatus.Repaired, _lastStatus);
        Assert.Equal(original, File.ReadAllBytes(dataFile));
    }

    [Fact]
    public async Task RepairsFileWithMidFileDeletion_LargerSet()
    {
        // Closer to the real-world case: ~2 MB file, 1 KB blocks, delete ~2.5 KB
        // from the middle; enough recovery blocks to cover the truly-missing ones.
        int blockSize = 1024;
        var original = MakeData(2097152, 202);
        string dataFile = Path.Combine(_dir, "big.mp4");
        File.WriteAllBytes(dataFile, original);

        var opt = new CreateOptions { BlockSize = blockSize, RecoveryBlockCount = 128, RecoveryFileCount = 16, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        int gapStart = 1000000, gapLen = 2500;
        var damaged = new byte[original.Length - gapLen];
        Array.Copy(original, 0, damaged, 0, gapStart);
        Array.Copy(original, gapStart + gapLen, damaged, gapStart, original.Length - (gapStart + gapLen));
        File.WriteAllBytes(dataFile, damaged);

        await RunRepairAsync();

        Assert.Equal(RepairStatus.Repaired, _lastStatus);
        Assert.Equal(original, File.ReadAllBytes(dataFile));
    }

    [Fact]
    public async Task ScansLargeFileQuicklyAndLogsProgress()
    {
        // Regression test for the O(filesize * blockSize) slide: the old
        // per-byte Buffer.BlockCopy of the whole window took ~23 s per MB of
        // file at 1 MB block size, i.e. ~3.5 minutes for the 16 MB file below.
        // The ring-buffer slide is O(1) per byte, so this must finish in a few
        // seconds. It also verifies the scan announces what it is doing, so a
        // long scan is never silent.
        int blockSize = 1 << 20; // 1 MB blocks: the worst case for the old code
        var original = MakeData(16 << 20, 304);
        string dataFile = Path.Combine(_dir, "big.mkv");
        File.WriteAllBytes(dataFile, original);

        var opt = new CreateOptions { BlockSize = blockSize, RecoveryBlockCount = 32, RecoveryFileCount = 4, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        int gapStart = 8 * (1 << 20), gapLen = blockSize / 2;
        var damaged = new byte[original.Length - gapLen];
        Array.Copy(original, 0, damaged, 0, gapStart);
        Array.Copy(original, gapStart + gapLen, damaged, gapStart, original.Length - (gapStart + gapLen));
        File.WriteAllBytes(dataFile, damaged);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await RunRepairAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60),
            $"shifted-block scan took {sw.Elapsed.TotalSeconds:F1}s (the O(filesize*blocksize) slide is back)");
        Assert.Equal(RepairStatus.Repaired, _lastStatus);
        Assert.Equal(original, File.ReadAllBytes(dataFile));
        Assert.Contains(_lastLog, l => l.Contains("shifted offsets"));
    }

    [Fact]
    public async Task InPlaceOverwriteStillWorksForAlignedDamage()
    {
        // Regression guard: a simple in-place overwrite (no mid-file deletion)
        // must still be patched in place, not rebuilt.
        int blockSize = 64;
        var original = MakeData(2048, 303);
        string dataFile = Path.Combine(_dir, "d.bin");
        File.WriteAllBytes(dataFile, original);

        var opt = new CreateOptions { BlockSize = blockSize, RecoveryBlockCount = 4, RecoveryFileCount = 4, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        // Flip bytes in two blocks (overwritten, not deleted).
        var damaged = (byte[])original.Clone();
        damaged[3 * blockSize + 5] ^= 0xFF;
        damaged[9 * blockSize + 9] ^= 0x55;
        File.WriteAllBytes(dataFile, damaged);

        await RunRepairAsync();

        Assert.Equal(RepairStatus.Repaired, _lastStatus);
        Assert.Equal(original, File.ReadAllBytes(dataFile));
    }

    [Fact]
    public void RollingCrc32MatchesCrc32()
    {
        int N = 97; // odd window, to avoid accidental alignment
        var data = new byte[N + 5000];
        new Random(5).NextBytes(data);

        var rolling = new RollingCrc32(N);
        rolling.Start(data, N);
        for (int pos = 0; pos < data.Length - N + 1; pos++)
        {
            uint actual = Crc32.Update(0xFFFFFFFF, data.AsSpan(pos, N)) ^ 0xFFFFFFFF;
            Assert.Equal(actual, rolling.Crc);
            if (pos < data.Length - N)
                rolling.Slide(data[pos], data[pos + N]);
        }
    }
}
