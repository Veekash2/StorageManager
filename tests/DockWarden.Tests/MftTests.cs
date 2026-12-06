using System.Buffers.Binary;
using System.Text;
using DockWarden.Core.Storage;
using DockWarden.Core.Storage.Mft;

namespace DockWarden.Tests;

/// <summary>Builds NTFS file records byte by byte (header, attributes, update-sequence fixups).</summary>
internal sealed class RecordBuilder
{
    private readonly List<byte[]> _attrs = [];
    public ushort Flags { get; set; } = MftRecord.RecordInUse;
    public long BaseRef { get; set; }

    public static long Ft(int year, int month, int day) => new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

    public RecordBuilder Dir() { Flags |= MftRecord.RecordIsDirectory; return this; }

    public RecordBuilder Si(long fileTime, uint attributes = 0)
    {
        var v = new byte[0x48];
        BinaryPrimitives.WriteInt64LittleEndian(v.AsSpan(0x08), fileTime);
        BinaryPrimitives.WriteUInt32LittleEndian(v.AsSpan(0x20), attributes);
        _attrs.Add(Resident(MftRecord.AttrStandardInformation, v));
        return this;
    }

    public RecordBuilder Fn(long parent, string name, byte ns = 1)
    {
        var v = new byte[0x42 + name.Length * 2];
        BinaryPrimitives.WriteInt64LittleEndian(v, parent | (3L << 48)); // sequence number in the top bits must be masked off
        v[0x40] = (byte)name.Length;
        v[0x41] = ns;
        Encoding.Unicode.GetBytes(name).CopyTo(v, 0x42);
        _attrs.Add(Resident(MftRecord.AttrFileName, v));
        return this;
    }

    public RecordBuilder DataResident(int length, string? streamName = null)
    {
        _attrs.Add(Resident(MftRecord.AttrData, new byte[length], streamName));
        return this;
    }

    public RecordBuilder DataNonResident(long dataSize, long? allocated = null, long? compressed = null, ushort flags = 0,
        long startVcn = 0, byte[]? runs = null, string? streamName = null)
    {
        runs ??= [0x11, 0x01, 0x30, 0x00];
        var headerLen = compressed is null ? 0x40 : 0x48;
        var nameLen = streamName?.Length ?? 0;
        var runsOffset = Align(headerLen + nameLen * 2);
        var a = new byte[Align(runsOffset + runs.Length)];
        Header(a, MftRecord.AttrData, nonResident: true, nameLen, headerLen, flags);
        if (streamName is not null) Encoding.Unicode.GetBytes(streamName).CopyTo(a, headerLen);
        BinaryPrimitives.WriteInt64LittleEndian(a.AsSpan(0x10), startVcn);
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(0x20), (ushort)runsOffset);
        BinaryPrimitives.WriteInt64LittleEndian(a.AsSpan(0x28), allocated ?? dataSize);
        BinaryPrimitives.WriteInt64LittleEndian(a.AsSpan(0x30), dataSize);
        BinaryPrimitives.WriteInt64LittleEndian(a.AsSpan(0x38), dataSize);
        if (compressed is { } c) BinaryPrimitives.WriteInt64LittleEndian(a.AsSpan(0x40), c);
        runs.CopyTo(a, runsOffset);
        _attrs.Add(a);
        return this;
    }

    public RecordBuilder Reparse(uint tag)
    {
        var v = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(v, tag);
        _attrs.Add(Resident(MftRecord.AttrReparsePoint, v));
        return this;
    }

    private static int Align(int n) => (n + 7) & ~7;

    private static void Header(byte[] a, uint type, bool nonResident, int nameLen, int nameOffset, ushort flags = 0)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(a, type);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(4), (uint)a.Length);
        a[8] = (byte)(nonResident ? 1 : 0);
        a[9] = (byte)nameLen;
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(0x0A), (ushort)nameOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(0x0C), flags);
    }

    private static byte[] Resident(uint type, byte[] value, string? name = null)
    {
        var nameLen = name?.Length ?? 0;
        var valueOffset = Align(0x18 + nameLen * 2);
        var a = new byte[Align(valueOffset + value.Length)];
        Header(a, type, nonResident: false, nameLen, 0x18);
        if (name is not null) Encoding.Unicode.GetBytes(name).CopyTo(a, 0x18);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(0x10), (uint)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(0x14), (ushort)valueOffset);
        value.CopyTo(a, valueOffset);
        return a;
    }

    public byte[] Build(int recordSize = 1024, int sector = 512, ushort usn = 7)
    {
        var r = new byte[recordSize];
        "FILE"u8.CopyTo(r);
        var usaCount = 1 + recordSize / sector;
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x04), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x06), (ushort)usaCount);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x14), 0x38);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x16), Flags);
        BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(0x20), BaseRef == 0 ? 0 : BaseRef | (1L << 48));
        var p = 0x38;
        foreach (var a in _attrs) { a.CopyTo(r, p); p += a.Length; }
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(p), MftRecord.AttrEnd);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(0x18), (uint)(p + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(0x1C), (uint)recordSize);
        // Protect: move each sector's last two bytes into the update sequence array, stamp the USN there.
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x30), usn);
        for (var i = 1; i < usaCount; i++)
        {
            var pos = i * sector - 2;
            r[0x30 + i * 2] = r[pos];
            r[0x30 + i * 2 + 1] = r[pos + 1];
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(pos), usn);
        }
        return r;
    }
}

internal sealed class MemoryVolume(byte[] image) : IVolumeReader
{
    public byte[] Image { get; } = image;
    public void Read(long offset, Span<byte> buffer) => Image.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
}

public class MftTests
{
    private const int Cluster = 4096, RecordSize = 1024;
    private static readonly long T1 = RecordBuilder.Ft(2026, 3, 4);

    /// <summary>32-record MFT split over two runs (LCN 4 and LCN 20) on a small fake NTFS volume.</summary>
    private static MemoryVolume Volume(Action<Dictionary<int, byte[]>>? tweak = null)
    {
        var recs = new Dictionary<int, byte[]>
        {
            [0] = new RecordBuilder().Si(T1).Fn(5, "$MFT").DataNonResident(32 * RecordSize, runs: [0x11, 0x04, 0x04, 0x11, 0x04, 0x10, 0x00]).Build(),
            [5] = new RecordBuilder().Dir().Si(T1).Fn(5, ".").Build(),
            [16] = new RecordBuilder().Dir().Si(T1).Fn(5, "Users").Build(),
            [17] = new RecordBuilder().Si(T1).Fn(16, "big.bin").DataNonResident(5_000_000_000).Build(),
            [18] = new RecordBuilder().Si(T1).Fn(16, "small.txt").DataResident(100).Build(),
            [19] = new RecordBuilder().Si(T1).Fn(16, "sparse.vhdx").DataNonResident(100_000_000_000, compressed: 1_000_000_000, flags: MftRecord.AttrFlagSparse).Build(),
            [20] = new RecordBuilder().Si(T1).Fn(16, "hardlink.dll").Fn(21, "hardlink.dll").DataNonResident(300_000_000).Build(),
            [21] = new RecordBuilder().Dir().Si(T1).Fn(5, "Other").Build(),
            [22] = new RecordBuilder().Dir().Si(T1).Fn(5, "Link").Reparse(0xA0000003).Build(),
            [23] = new RecordBuilder().Si(T1).Fn(21, "split.iso").Build(),
            [24] = new RecordBuilder { BaseRef = 23 }.DataNonResident(2_000_000_000).Build(),
            [25] = new RecordBuilder { Flags = 0 }.Si(T1).Fn(16, "deleted.tmp").DataNonResident(1_000_000_000).Build(),
            [26] = new RecordBuilder().Si(T1).Fn(16, "LONGFI~1.TXT", MftRecord.NamespaceDos).Fn(16, "longfilename.txt").DataResident(10).Build(),
            [27] = new RecordBuilder().Si(T1, FileAttr.RecallOnDataAccess).Fn(16, "cloud.zip").DataNonResident(900_000_000).Build(),
            [28] = Corrupt(new RecordBuilder().Si(T1).Fn(16, "torn.bin").DataNonResident(7_000_000_000).Build()),
            [29] = new RecordBuilder().Si(T1).Fn(30, "orphan.bin").DataNonResident(4_000_000_000).Build(),
            [30] = new RecordBuilder().Si(T1).Fn(21, "notes.txt").DataNonResident(1_000_000_000, streamName: "Zone.Identifier").DataResident(5).Build(),
        };
        tweak?.Invoke(recs);

        var image = new byte[40 * Cluster];
        "NTFS    "u8.CopyTo(image.AsSpan(3));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x0B), 512);
        image[0x0D] = 8;
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x30), 4);
        image[0x40] = unchecked((byte)(sbyte)-10); // 2^10 = 1024-byte records
        foreach (var (i, bytes) in recs)
        {
            var offset = i < 16 ? 4 * Cluster + i * RecordSize : 20 * Cluster + (i - 16) * RecordSize;
            bytes.CopyTo(image, offset);
        }
        return new MemoryVolume(image);
    }

    private static byte[] Corrupt(byte[] r) { r[510] ^= 0xFF; return r; }

    private static FlatTable Table() => new MftScanner(Volume()).Scan();

    [Fact]
    public void Reads_the_split_table_and_builds_the_tree()
    {
        var table = Table();
        Assert.Equal(32, table.Count);
        Assert.Equal(1, table.Errors); // the torn record

        var r = table.BuildTree(@"C:\");
        Assert.True(r.FromFileTable);
        var root = r.Root;
        Assert.Equal(@"C:\", root.FullPath);
        var users = StorageTree.Find(root, @"C:\Users")!;
        Assert.Equal(
            ["big.bin", "sparse.vhdx", "hardlink.dll", "small.txt", "longfilename.txt", "cloud.zip"],
            users.Files.Select(f => f.Name).ToArray());
        Assert.Equal(5_000_000_000 + 1_000_000_000 + 300_000_000 + 100 + 10, users.Size);

        var other = StorageTree.Find(root, @"C:\Other")!;
        Assert.Equal(["split.iso", "notes.txt"], other.Files.Select(f => f.Name).ToArray()); // hard link counted once (in Users)
        Assert.Equal(2_000_000_000 + 5, other.Size); // extension-record data; named stream ignored

        Assert.True(StorageTree.Find(root, @"C:\Link")!.IsLink);
        Assert.Contains(root.Files, f => f.Name == "$MFT" && f.Size == 32 * RecordSize);
        Assert.Equal(users.Size + other.Size + 32 * RecordSize, root.Size);
        Assert.DoesNotContain(StorageTree.Search(root, "deleted"), _ => true);
        Assert.DoesNotContain(StorageTree.Search(root, "orphan"), _ => true);
        Assert.DoesNotContain(StorageTree.Search(root, "torn"), _ => true);
        Assert.Empty(StorageTree.Search(root, "LONGFI~1"));
    }

    [Fact]
    public void Sizes_dates_cloud_and_largest_files()
    {
        var r = Table().BuildTree(@"C:\");
        var big = r.TopFiles[0];
        Assert.Equal(@"C:\Users\big.bin", big.FullPath);
        Assert.Equal(new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc).Ticks, big.File.LastWriteUtcTicks);
        Assert.Equal(1_000_000_000, r.TopFiles.Single(f => f.File.Name == "sparse.vhdx").File.Size); // allocated, not 100 GB
        Assert.Equal(1, r.CloudOnlyFiles);
        Assert.Equal(900_000_000, r.CloudOnlyBytes);
        Assert.True(StorageTree.Find(r.Root, @"C:\Users")!.Files.Single(f => f.Name == "cloud.zip").CloudOnly);
        Assert.Contains(r.Extensions, e => e.Extension == ".vhdx" && e.Category == FileCategories.DiskImage);
    }

    [Fact]
    public void Windows_compressed_files_count_their_compressed_stream()
    {
        var vol = Volume(r => r[31] = new RecordBuilder().Si(T1).Fn(5, "kernel.dll")
            .DataNonResident(8_000_000, compressed: 0, flags: MftRecord.AttrFlagSparse)        // empty sparse shell
            .DataNonResident(3_000_000, streamName: MftRecord.WofStream).Build());               // real compressed bytes
        var r = new MftScanner(vol).Scan().BuildTree(@"C:\");
        Assert.Equal(3_000_000, r.Root.Files.Single(f => f.Name == "kernel.dll").Size);
    }

    [Fact]
    public void Extended_attribute_flag_is_not_mistaken_for_cloud_only()
    {
        // 0x40000 on disk = FILE_ATTRIBUTE_EA (e.g. Smart App Control tags), numerically equal to RecallOnOpen.
        var vol = Volume(r => r[31] = new RecordBuilder().Si(T1, 0x40020).Fn(5, "tagged.txt").DataNonResident(3_701_026).Build());
        var r = new MftScanner(vol).Scan().BuildTree(@"C:\");
        var f = r.Root.Files.Single(x => x.Name == "tagged.txt");
        Assert.False(f.CloudOnly);
        Assert.Equal(3_701_026, f.Size);
    }

    [Fact]
    public void Save_and_load_round_trip()
    {
        var t = Table();
        using var ms = new MemoryStream();
        t.Save(ms);
        ms.Position = 0;
        var back = FlatTable.Load(ms);
        Assert.Equal(t.Errors, back.Errors);
        var a = t.BuildTree(@"C:\");
        var b = back.BuildTree(@"C:\");
        Assert.Equal(a.Root.Size, b.Root.Size);
        Assert.Equal(a.Root.FileCount, b.Root.FileCount);
        Assert.Equal(a.TopFiles.Select(f => f.FullPath), b.TopFiles.Select(f => f.FullPath));
    }

    [Fact]
    public void Folder_subtree_from_a_full_table()
    {
        var r = Table().BuildTree(@"C:\", @"C:\users");
        Assert.Equal(@"C:\Users", r.Root.FullPath);
        Assert.Null(r.Root.Parent);
        Assert.Equal(6, r.Root.FileCount);
        Assert.Equal(@"C:\Users\big.bin", r.TopFiles[0].FullPath);
        Assert.Throws<DirectoryNotFoundException>(() => Table().BuildTree(@"C:\", @"C:\Nope"));
    }

    [Fact]
    public void Rejects_non_ntfs_and_broken_mft_record()
    {
        var notNtfs = Volume();
        "FAT32   "u8.CopyTo(notNtfs.Image.AsSpan(3));
        Assert.Throws<NotSupportedException>(() => new MftScanner(notNtfs).Scan());

        var broken = Volume(r => r[0] = Corrupt(r[0]));
        Assert.Throws<InvalidDataException>(() => new MftScanner(broken).Scan());
    }

    [Fact]
    public void Cancellation_stops_the_read()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new MftScanner(Volume()).Scan(cts.Token));
    }

    [Fact]
    public void Data_runs_decode_relative_negative_and_sparse()
    {
        var runs = MftRecord.DecodeRuns([0x11, 0x04, 0x10, 0x11, 0x02, 0xF8, 0x01, 0x05, 0x21, 0x03, 0x00, 0x01, 0x00]);
        Assert.Equal([(16L, 4L), (8L, 2L), (-1L, 5L), (264L, 3L)], runs);
        Assert.Throws<InvalidDataException>(() => MftRecord.DecodeRuns([0x31, 0x01]));
    }

    [Fact]
    public void Fixup_restores_bytes_and_detects_torn_writes()
    {
        var rec = new RecordBuilder().Si(T1).Fn(5, "x").Build();
        Assert.True(MftRecord.ApplyFixup(rec, 512));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(510))); // original zero bytes restored
        Assert.False(MftRecord.ApplyFixup(Corrupt(new RecordBuilder().Build()), 512));
    }
}
