using Par2.Core;
using Xunit;

namespace Par2.Tests;

public class ScannerTests : IDisposable
{
    private readonly string _dir;

    public ScannerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "parpar_scanner_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static void MakeFile(string dir, string name, int bytes, int seed)
    {
        // Random (non-periodic) content, like a real download: a periodic
        // sequence would let the shifted-block scan "find" a damaged block's
        // bytes recurring elsewhere in the file.
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(Path.Combine(dir, name), data);
    }

    private static void DamageBlocks(byte[] original, int blockSize, params int[] blockIndexes)
    {
        foreach (int b in blockIndexes)
        {
            int pos = b * blockSize + blockSize / 2;
            if (pos < original.Length)
            {
                original[pos] ^= 0xFF;
                original[(pos + 1) % original.Length] ^= 0x55;
            }
        }
    }

    /// <summary>Find the offset and length of the first recovery packet in a .par2 file.</summary>
    private static (long Offset, int Length) FirstRecoveryPacket(string path)
    {
        var data = File.ReadAllBytes(path);
        long offset = 0;
        while (offset + Par2Format.HeaderSize <= data.Length)
        {
            var packet = Par2Packet.TryParse(data, (int)offset, (int)(data.Length - offset));
            Assert.True(packet != null, "expected a PAR 2 packet at " + offset);
            if (packet!.Kind == Par2PacketKind.Recovery)
                return (offset, (int)packet.Length);
            offset += (int)packet.Length;
        }
        throw new Exception("no recovery packet found in " + path);
    }

    /// <summary>Flip bytes in the body of a packet, so its hash no longer matches.</summary>
    private static void CorruptPacketBody(string path, long offset, int length)
    {
        var data = File.ReadAllBytes(path);
        int at = (int)(offset + Par2Format.HeaderSize + length / 2);
        data[at] ^= 0xFF;
        data[at + 1] ^= 0x55;
        File.WriteAllBytes(path, data);
    }

    [Fact]
    public async Task DamagedVolumeStillContributesItsIntactPackets()
    {
        // 32 source blocks, 4 recovery blocks in 2 files. The first volume
        // holds exponents 0-1; corrupt one of its packets. Three source blocks
        // are damaged, so 3 recovery blocks are needed: the set is repairable
        // only if the intact packet of the damaged volume is salvaged.
        MakeFile(_dir, "data.bin", 2048, 7);
        var dataFile = Path.Combine(_dir, "data.bin");
        var backup = File.ReadAllBytes(dataFile);

        var opt = new CreateOptions { BlockSize = 64, RecoveryBlockCount = 4, RecoveryFileCount = 2, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        string volume = Directory.GetFiles(_dir, "*.par2")
            .First(f => !f.EndsWith("set.par2", StringComparison.OrdinalIgnoreCase));
        var (offset, length) = FirstRecoveryPacket(volume);
        CorruptPacketBody(volume, offset, length);

        // Damage three distinct source blocks.
        var damaged = (byte[])backup.Clone();
        DamageBlocks(damaged, 64, 3, 11, 21);
        File.WriteAllBytes(dataFile, damaged);

        var log = new List<string>();
        var mon = new Par2Monitor(_dir, new MonitorOptions { Log = log.Add });
        await mon.RunOnceAsync();

        // The intact packets after the corruption were collected, the repair
        // succeeded, and the volume's damage was reported.
        Assert.Equal(backup, File.ReadAllBytes(dataFile));
        Assert.Contains(log, l => l.Contains("repaired"));
        Assert.Contains(log, l => l.Contains(Path.GetFileName(volume)) && l.Contains("hash mismatch"));
    }

    [Fact]
    public async Task RenamedPartsAreMatchedAndRepaired()
    {
        // The parts of a split archive were renamed by the downloader:
        // a.bin -> a.bin.1, b.bin -> b.bin.2. One block of each is damaged.
        // Matching must fall back to the numeric-suffix twins and the set must
        // be repaired into the renamed files.
        MakeFile(_dir, "a.bin", 1280, 11);
        MakeFile(_dir, "b.bin", 1024, 13);
        var aFile = Path.Combine(_dir, "a.bin");
        var bFile = Path.Combine(_dir, "b.bin");
        var backupA = File.ReadAllBytes(aFile);
        var backupB = File.ReadAllBytes(bFile);

        var opt = new CreateOptions { BlockSize = 64, RecoveryBlockCount = 4, RecoveryFileCount = 1, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { aFile, bFile });

        File.Move(aFile, aFile + ".1");
        File.Move(bFile, bFile + ".2");
        var aRenamed = aFile + ".1";
        var bRenamed = bFile + ".2";

        var damA = (byte[])backupA.Clone();
        var damB = (byte[])backupB.Clone();
        DamageBlocks(damA, 64, 4);
        DamageBlocks(damB, 64, 9);
        File.WriteAllBytes(aRenamed, damA);
        File.WriteAllBytes(bRenamed, damB);

        var log = new List<string>();
        var mon = new Par2Monitor(_dir, new MonitorOptions { Log = log.Add });
        await mon.RunOnceAsync();

        Assert.Equal(backupA, File.ReadAllBytes(aRenamed));
        Assert.Equal(backupB, File.ReadAllBytes(bRenamed));
        Assert.Contains(log, l => l.Contains("repaired"));
    }

    [Fact]
    public async Task WaitingSetIsNotReprocessedWithoutChange()
    {
        // Three source blocks are damaged but only two recovery blocks are
        // available (one whole volume is still missing). The set cannot be
        // repaired yet; while nothing changes, the "not enough recovery
        // blocks" state must be reported once, not on every scan.
        MakeFile(_dir, "d.bin", 2048, 17);
        var dataFile = Path.Combine(_dir, "d.bin");
        var backup = File.ReadAllBytes(dataFile);

        var opt = new CreateOptions { BlockSize = 64, RecoveryBlockCount = 4, RecoveryFileCount = 2, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        // Hide the second recovery volume so only two of four blocks exist.
        string hidden = Directory.GetFiles(_dir, "*.par2")
            .Where(f => !f.EndsWith("set.par2", StringComparison.OrdinalIgnoreCase))
            .First();
        File.Move(hidden, hidden + ".hidden");

        var damaged = (byte[])backup.Clone();
        DamageBlocks(damaged, 64, 3, 11, 21);
        File.WriteAllBytes(dataFile, damaged);

        var log = new List<string>();
        var mon = new Par2Monitor(_dir, new MonitorOptions { Log = log.Add });
        await mon.RunOnceAsync();
        await mon.RunOnceAsync();
        await mon.RunOnceAsync();

        int reports = log.Count(l => l.Contains("not enough recovery blocks"));
        Assert.Equal(1, reports);
        Assert.NotEqual(backup, File.ReadAllBytes(dataFile)); // still damaged
    }

    private static List<(long Offset, int Length)> AllRecoveryPackets(string path)
    {
        var data = File.ReadAllBytes(path);
        var list = new List<(long, int)>();
        long offset = 0;
        while (offset + Par2Format.HeaderSize <= data.Length)
        {
            var packet = Par2Packet.TryParse(data, (int)offset, (int)(data.Length - offset));
            if (packet == null)
                break;
            if (packet.Kind == Par2PacketKind.Recovery)
                list.Add((offset, (int)packet.Length));
            offset += (int)packet.Length;
        }
        return list;
    }

    [Fact]
    public async Task WaitsWhenMoreRecoveryNeededAndReprocessesOnlyOnChange()
    {
        // All four recovery blocks are needed (four source blocks damaged) but
        // both packets of the first volume are corrupted, leaving only two.
        // The monitor must wait; once the volume is replaced by the intact one
        // the set is repaired on the next scan.
        MakeFile(_dir, "w.bin", 2560, 23);
        var dataFile = Path.Combine(_dir, "w.bin");
        var backup = File.ReadAllBytes(dataFile);

        var opt = new CreateOptions { BlockSize = 64, RecoveryBlockCount = 4, RecoveryFileCount = 2, Quiet = true, Log = _ => { } };
        await Par2Writer.CreateAsync(opt, Path.Combine(_dir, "set.par2"), new[] { dataFile });

        string volume = Directory.GetFiles(_dir, "*.par2")
            .First(f => !f.EndsWith("set.par2", StringComparison.OrdinalIgnoreCase));
        string volumeIntact = volume + ".intact";
        File.Copy(volume, volumeIntact);
        foreach (var (offset, length) in AllRecoveryPackets(volume))
            CorruptPacketBody(volume, offset, length);

        var damaged = (byte[])backup.Clone();
        DamageBlocks(damaged, 64, 2, 7, 15, 26);
        File.WriteAllBytes(dataFile, damaged);

        var log = new List<string>();
        var mon = new Par2Monitor(_dir, new MonitorOptions { Log = log.Add });
        await mon.RunOnceAsync();
        Assert.Contains(log, l => l.Contains("not enough recovery blocks"));
        Assert.NotEqual(backup, File.ReadAllBytes(dataFile)); // still damaged

        // Restore the intact volume: the state changed, the set must be repaired.
        File.Delete(volume);
        File.Move(volumeIntact, volume);

        await mon.RunOnceAsync();
        Assert.Equal(backup, File.ReadAllBytes(dataFile));
        Assert.Contains(log, l => l.Contains("repaired"));
    }
}
