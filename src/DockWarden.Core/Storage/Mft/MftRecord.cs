using System.Buffers.Binary;
using System.Text;

namespace DockWarden.Core.Storage.Mft;

/// <summary>Low-level NTFS structures: fixups, data runs, and attributes of one file record. Read-only parsing.</summary>
public static class MftRecord
{
    public const uint AttrStandardInformation = 0x10, AttrFileName = 0x30, AttrData = 0x80, AttrReparsePoint = 0xC0, AttrEnd = 0xFFFFFFFF;
    public const ushort RecordInUse = 0x1, RecordIsDirectory = 0x2;
    public const ushort AttrFlagCompressed = 0x0001, AttrFlagSparse = 0x8000;
    public const byte NamespaceDos = 2;
    public const long RefMask = 0xFFFFFFFFFFFF;

    public static bool HasSignature(ReadOnlySpan<byte> rec) =>
        rec.Length >= 4 && rec[0] == (byte)'F' && rec[1] == (byte)'I' && rec[2] == (byte)'L' && rec[3] == (byte)'E';

    /// <summary>Restores the last two bytes of each sector from the update sequence array. False if the record is torn/corrupt.</summary>
    public static bool ApplyFixup(Span<byte> rec, int bytesPerSector)
    {
        if (rec.Length < 0x30) return false;
        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x04..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x06..]);
        if (usaCount < 2 || usaOffset + usaCount * 2 > rec.Length || (usaCount - 1) * bytesPerSector > rec.Length) return false;
        var usn = BinaryPrimitives.ReadUInt16LittleEndian(rec[usaOffset..]);
        for (var i = 1; i < usaCount; i++)
        {
            var pos = i * bytesPerSector - 2;
            if (BinaryPrimitives.ReadUInt16LittleEndian(rec[pos..]) != usn) return false;
            rec[pos] = rec[usaOffset + i * 2];
            rec[pos + 1] = rec[usaOffset + i * 2 + 1];
        }
        return true;
    }

    /// <summary>Decodes a non-resident attribute's run list. Lcn = -1 marks a sparse run.</summary>
    public static List<(long Lcn, long Clusters)> DecodeRuns(ReadOnlySpan<byte> s)
    {
        var runs = new List<(long, long)>();
        long lcn = 0;
        var p = 0;
        while (p < s.Length && s[p] != 0)
        {
            var h = s[p++];
            int lenSize = h & 0xF, offSize = h >> 4;
            if (lenSize == 0 || lenSize > 8 || offSize > 8 || p + lenSize + offSize > s.Length) throw new InvalidDataException("Bad data run");
            long len = 0;
            for (var i = 0; i < lenSize; i++) len |= (long)s[p + i] << (8 * i);
            p += lenSize;
            if (offSize == 0) { runs.Add((-1, len)); continue; }
            long off = 0;
            for (var i = 0; i < offSize; i++) off |= (long)s[p + i] << (8 * i);
            if ((s[p + offSize - 1] & 0x80) != 0 && offSize < 8) off |= -1L << (8 * offSize); // sign-extend
            p += offSize;
            lcn += off;
            runs.Add((lcn, len));
        }
        return runs;
    }

    /// <summary>Visits each attribute: (type, attribute span including header).</summary>
    public static void ForEachAttribute(ReadOnlySpan<byte> rec, AttributeVisitor visit)
    {
        int p = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x14..]);
        var end = Math.Min(rec.Length, (int)BinaryPrimitives.ReadUInt32LittleEndian(rec[0x18..]));
        while (p + 16 <= end)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(rec[p..]);
            if (type == AttrEnd) break;
            var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(rec[(p + 4)..]);
            if (len < 16 || p + len > end) break;
            visit(type, rec.Slice(p, len));
            p += len;
        }
    }

    public delegate void AttributeVisitor(uint type, ReadOnlySpan<byte> attr);

    public static bool IsNonResident(ReadOnlySpan<byte> a) => a[0x08] != 0;
    public static int NameLength(ReadOnlySpan<byte> a) => a[0x09];
    public static ushort Flags(ReadOnlySpan<byte> a) => BinaryPrimitives.ReadUInt16LittleEndian(a[0x0C..]);

    public static ReadOnlySpan<byte> ResidentValue(ReadOnlySpan<byte> a)
    {
        var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(a[0x10..]);
        int off = BinaryPrimitives.ReadUInt16LittleEndian(a[0x14..]);
        return off + len <= a.Length ? a.Slice(off, len) : ReadOnlySpan<byte>.Empty;
    }

    public static long StartingVcn(ReadOnlySpan<byte> a) => BinaryPrimitives.ReadInt64LittleEndian(a[0x10..]);
    public static long DataSize(ReadOnlySpan<byte> a) => BinaryPrimitives.ReadInt64LittleEndian(a[0x30..]);

    /// <summary>Space actually allocated for compressed/sparse streams (header field present only for those).</summary>
    public static long? CompressedSize(ReadOnlySpan<byte> a)
    {
        int runsOffset = BinaryPrimitives.ReadUInt16LittleEndian(a[0x20..]);
        if ((Flags(a) & (AttrFlagCompressed | AttrFlagSparse)) == 0 || runsOffset < 0x48 || a.Length < 0x48) return null;
        return BinaryPrimitives.ReadInt64LittleEndian(a[0x40..]);
    }

    public static string AttributeName(ReadOnlySpan<byte> a)
    {
        int len = a[0x09], off = BinaryPrimitives.ReadUInt16LittleEndian(a[0x0A..]);
        return len == 0 || off + len * 2 > a.Length ? "" : Encoding.Unicode.GetString(a.Slice(off, len * 2));
    }

    public const string WofStream = "WofCompressedData";

    public static ReadOnlySpan<byte> Runs(ReadOnlySpan<byte> a)
    {
        int off = BinaryPrimitives.ReadUInt16LittleEndian(a[0x20..]);
        return off < a.Length ? a[off..] : ReadOnlySpan<byte>.Empty;
    }

    public static (long ParentRef, string Name, byte Namespace) ReadFileName(ReadOnlySpan<byte> value)
    {
        var parent = BinaryPrimitives.ReadInt64LittleEndian(value) & RefMask;
        int chars = value[0x40];
        var ns = value[0x41];
        var name = 0x42 + chars * 2 <= value.Length ? Encoding.Unicode.GetString(value.Slice(0x42, chars * 2)) : "";
        return (parent, name, ns);
    }
}
