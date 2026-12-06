using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace DockWarden.Core.Storage.Mft;

/// <summary>Reads a volume (raw, read-only). Offsets and lengths are sector multiples.</summary>
public interface IVolumeReader
{
    void Read(long offset, Span<byte> buffer);
}

/// <summary>
/// Reads the whole NTFS master file table of a volume in one sequential pass (like WizTree) and returns a flat table
/// of every file and folder: name, parent, size, modified time. Needs admin for a real volume. Never writes.
/// </summary>
public sealed class MftScanner(IVolumeReader volume)
{
    private const int ChunkBytes = 4 << 20;

    /// <summary>Diagnostics: raw bytes of one record (after fixup), plus the parsed row.</summary>
    public (byte[] Raw, string Parsed) Inspect(long recordNumber)
    {
        var table = Scan();
        var (geom, runs) = Geometry();
        long vcnByte = recordNumber * geom.RecordSize, skipped = 0;
        foreach (var (lcn, clusters) in runs)
        {
            var bytes = clusters * geom.ClusterSize;
            if (vcnByte < skipped + bytes)
            {
                var raw = new byte[geom.RecordSize];
                volume.Read(lcn * geom.ClusterSize + (vcnByte - skipped), raw);
                MftRecord.ApplyFixup(raw, 512);
                var i = (int)recordNumber;
                var attrs = new System.Text.StringBuilder();
                MftRecord.ForEachAttribute(raw, (type, at) => attrs.Append($" [type=0x{type:X} len={at.Length} nonres={at[8]} namelen={at[9]} flags=0x{MftRecord.Flags(at):X}" +
                    (at[8] != 0 ? $" vcn={MftRecord.StartingVcn(at)} runsOff={BinaryPrimitives.ReadUInt16LittleEndian(at[0x20..])} alloc={BinaryPrimitives.ReadInt64LittleEndian(at[0x28..])} data={MftRecord.DataSize(at)}" : $" vlen={MftRecord.ResidentValue(at).Length}") + "]"));
                return (raw, $"name={table.Names[i]} parent={table.Parent[i]} flags={table.Flags[i]} size={table.Size[i]} extra={table.Extra[i]} " +
                             $"base={BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(0x20)) & MftRecord.RefMask} hdrflags={BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(0x16))}" +
                             $" runs={runs.Count} runBytes={runs.Sum(r => r.Clusters) * geom.ClusterSize} sector={geom.SectorSize} cluster={geom.ClusterSize} rec={geom.RecordSize} ATTRS{attrs}");
            }
            skipped += bytes;
        }
        throw new ArgumentOutOfRangeException(nameof(recordNumber),
            $"record {recordNumber}, table count {table.Count}, geom {geom}, runs {runs.Count}: " +
            string.Join(" ", runs.Take(20).Select(r => $"({r.Lcn},{r.Clusters})")) + $" total clusters {runs.Sum(r => r.Clusters)}");
    }

    private ((int RecordSize, int ClusterSize, int SectorSize) Geom, List<(long Lcn, long Clusters)> Runs) Geometry()
    {
        Span<byte> boot = stackalloc byte[512];
        volume.Read(0, boot);
        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot[0x0B..]);
        int spc = boot[0x0D];
        var clusterSize = bytesPerSector * (spc <= 0x80 ? spc : 1 << (256 - spc));
        var cpr = (sbyte)boot[0x40];
        var recordSize = cpr > 0 ? cpr * clusterSize : 1 << -cpr;
        var first = new byte[Math.Max(recordSize, bytesPerSector)];
        volume.Read(BinaryPrimitives.ReadInt64LittleEndian(boot[0x30..]) * clusterSize, first);
        MftRecord.ApplyFixup(first.AsSpan(0, recordSize), 512);
        List<(long, long)> runs = [];
        MftRecord.ForEachAttribute(first.AsSpan(0, recordSize), (type, a) =>
        {
            if (type == MftRecord.AttrData && MftRecord.NameLength(a) == 0 && MftRecord.IsNonResident(a) && MftRecord.StartingVcn(a) == 0) runs = MftRecord.DecodeRuns(MftRecord.Runs(a));
        });
        return ((recordSize, clusterSize, bytesPerSector), runs);
    }

    public FlatTable Scan(CancellationToken ct = default, Action<long, long>? progress = null)
    {
        var sw = Stopwatch.StartNew();
        Span<byte> boot = stackalloc byte[512];
        volume.Read(0, boot);
        if (Encoding.ASCII.GetString(boot.Slice(3, 8)) != "NTFS    ") throw new NotSupportedException("Not an NTFS volume.");
        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot[0x0B..]);
        int sectorsPerCluster = boot[0x0D];
        var clusterSize = bytesPerSector * (sectorsPerCluster <= 0x80 ? sectorsPerCluster : 1 << (256 - sectorsPerCluster));
        var mftLcn = BinaryPrimitives.ReadInt64LittleEndian(boot[0x30..]);
        var cpr = (sbyte)boot[0x40];
        var recordSize = cpr > 0 ? cpr * clusterSize : 1 << -cpr;
        if (bytesPerSector < 512 || recordSize < 512 || recordSize > 65536 || clusterSize <= 0) throw new NotSupportedException("Unexpected NTFS geometry.");

        // Record 0 is $MFT itself: its unnamed $DATA lists where the table lives.
        var first = new byte[Math.Max(recordSize, bytesPerSector)];
        volume.Read(mftLcn * clusterSize, first);
        var rec0 = first.AsSpan(0, recordSize);
        if (!MftRecord.HasSignature(rec0) || !MftRecord.ApplyFixup(rec0, bytesPerSector)) throw new InvalidDataException("$MFT record is unreadable.");
        List<(long Lcn, long Clusters)>? runs = null;
        long mftBytes = 0;
        MftRecord.ForEachAttribute(rec0, (type, a) =>
        {
            if (type != MftRecord.AttrData || MftRecord.NameLength(a) != 0 || !MftRecord.IsNonResident(a) || MftRecord.StartingVcn(a) != 0) return;
            mftBytes = MftRecord.DataSize(a);
            runs = MftRecord.DecodeRuns(MftRecord.Runs(a));
        });
        if (runs is null || mftBytes <= 0) throw new NotSupportedException("$MFT layout not supported (attribute list).");
        var runClusters = runs.Sum(r => r.Clusters);
        if (runClusters * clusterSize < mftBytes) throw new NotSupportedException("$MFT is split across records; use the normal scan.");

        var total = mftBytes / recordSize;
        var table = new FlatTable((int)total);
        var buf = new byte[ChunkBytes - ChunkBytes % Math.Max(recordSize, clusterSize)];
        long index = 0;
        var carry = 0;
        foreach (var (lcn, clusters) in runs)
        {
            if (lcn < 0) throw new NotSupportedException("Sparse $MFT run.");
            var runBytes = clusters * clusterSize;
            long pos = 0;
            while (pos < runBytes && index < total)
            {
                ct.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(buf.Length - carry, runBytes - pos);
                volume.Read(lcn * clusterSize + pos, buf.AsSpan(carry, toRead));
                pos += toRead;
                var avail = carry + toRead;
                var off = 0;
                while (avail - off >= recordSize && index < total)
                {
                    Parse(buf.AsSpan(off, recordSize), (int)index, bytesPerSector, table);
                    index++;
                    off += recordSize;
                }
                carry = avail - off;
                if (carry > 0) Buffer.BlockCopy(buf, off, buf, 0, carry);
                progress?.Invoke(index, total);
            }
        }
        table.Duration = sw.Elapsed;
        return table;
    }

    internal static void Parse(Span<byte> rec, int index, int bytesPerSector, FlatTable t)
    {
        if (!MftRecord.HasSignature(rec)) return;
        if (!MftRecord.ApplyFixup(rec, bytesPerSector)) { t.Errors++; return; }
        var hdrFlags = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x16..]);
        if ((hdrFlags & MftRecord.RecordInUse) == 0) return;
        var baseRef = BinaryPrimitives.ReadInt64LittleEndian(rec[0x20..]) & MftRecord.RefMask;
        var target = baseRef != 0 ? (int)baseRef : index;
        if ((uint)target >= (uint)t.Count) return;
        if (baseRef == 0)
        {
            t.Flags[target] |= FlatTable.InUse;
            if ((hdrFlags & MftRecord.RecordIsDirectory) != 0) t.Flags[target] |= FlatTable.Dir;
        }

        MftRecord.ForEachAttribute(rec, (type, a) =>
        {
            switch (type)
            {
                case MftRecord.AttrStandardInformation when !MftRecord.IsNonResident(a):
                {
                    var v = MftRecord.ResidentValue(a);
                    if (v.Length < 0x24) break;
                    t.LastWrite[target] = BinaryPrimitives.ReadInt64LittleEndian(v[0x08..]);
                    // On disk 0x40000 means "has extended attributes" (not RecallOnOpen), so only offline/recall-on-data-access count as cloud.
                    if ((BinaryPrimitives.ReadUInt32LittleEndian(v[0x20..]) & (FileAttr.Offline | FileAttr.RecallOnDataAccess)) != 0) t.Flags[target] |= FlatTable.CloudOnly;
                    break;
                }
                case MftRecord.AttrFileName when !MftRecord.IsNonResident(a):
                {
                    var v = MftRecord.ResidentValue(a);
                    if (v.Length < 0x42) break;
                    var (parent, name, ns) = MftRecord.ReadFileName(v);
                    // Keep the first long (non-DOS) name; extra hard links are ignored so the file counts once.
                    if (ns == MftRecord.NamespaceDos && t.Names[target] is not null) break;
                    if (t.Names[target] is not null && !t.DosName[target]) break;
                    t.Names[target] = name;
                    t.Parent[target] = (int)Math.Min(parent, int.MaxValue);
                    t.DosName[target] = ns == MftRecord.NamespaceDos;
                    break;
                }
                case MftRecord.AttrData when MftRecord.NameLength(a) == MftRecord.WofStream.Length && MftRecord.AttributeName(a) == MftRecord.WofStream:
                    // CompactOS/WOF: the unnamed stream is an empty sparse shell; the compressed bytes live here.
                    if (!MftRecord.IsNonResident(a)) t.Extra[target] = MftRecord.ResidentValue(a).Length;
                    else if (MftRecord.StartingVcn(a) == 0) t.Extra[target] = MftRecord.DataSize(a);
                    break;
                case MftRecord.AttrData when MftRecord.NameLength(a) == 0:
                    if (!MftRecord.IsNonResident(a)) t.Size[target] = MftRecord.ResidentValue(a).Length;
                    else if (MftRecord.StartingVcn(a) == 0) t.Size[target] = MftRecord.CompressedSize(a) ?? MftRecord.DataSize(a);
                    break;
                case MftRecord.AttrReparsePoint when !MftRecord.IsNonResident(a):
                {
                    var v = MftRecord.ResidentValue(a);
                    if (v.Length >= 4 && (BinaryPrimitives.ReadUInt32LittleEndian(v) & 0x20000000) != 0) t.Flags[target] |= FlatTable.Link;
                    break;
                }
            }
        });
    }
}
