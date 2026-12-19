using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace BackstagePass.SongBrowser.Core;

/// <summary>One file entry of a .sng container's file index.</summary>
public sealed class SngEntry
{
    public string Name;          // relative path inside the song folder, '/' separated
    public ulong Length;         // contentsLen
    public ulong Offset;         // contentsIndex: absolute byte offset from the start of the .sng
}

/// <summary>
/// Reader/writer for the .sng container (spec: github.com/mdsitton/SngFileFormat, README "SNG File Specification").
/// Layout (little endian): "SNGPKG" | uint32 version | byte[16] xorMask |
/// uint64 metadataLen | uint64 metadataCount | { int32 keyLen, key, int32 valueLen, value }* |
/// uint64 fileMetaLen | uint64 fileCount | { byte nameLen, name, uint64 contentsLen, uint64 contentsIndex }* |
/// uint64 fileDataLen | masked file bytes. File byte i is unmasked with xorMask[i % 16] ^ (byte)i.
/// </summary>
public sealed class SngPackage
{
    public static readonly byte[] Magic = Encoding.ASCII.GetBytes("SNGPKG");
    public const int HeaderSize = 6 + 4 + 16;
    const int MaxMetadataPairs = 10_000, MaxFiles = 10_000, MaxStringBytes = 1 << 20;

    public uint Version;
    public byte[] XorMask = new byte[16];
    /// <summary>Metadata pairs in file order (keys may repeat in theory; the last one wins when building song.ini).</summary>
    public List<KeyValuePair<string, string>> Metadata = new();
    public List<SngEntry> Files = new();
    public ulong FileDataOffset;  // first byte after the fileDataLen field
    public ulong FileDataLength;

    /// <summary>Parses header, metadata and file index and validates every entry against the stream length.
    /// Throws <see cref="InvalidDataException"/> on anything malformed. File data is not read.</summary>
    public static SngPackage Read(Stream s)
    {
        if (!s.CanSeek) throw new ArgumentException("stream must be seekable");
        long total = s.Length;
        var r = new BinaryReader(s, Encoding.UTF8, leaveOpen: true);
        s.Position = 0;
        var p = new SngPackage();

        if (total < HeaderSize + 24) throw new InvalidDataException("file too small to be a .sng");
        var magic = r.ReadBytes(6);
        if (!magic.SequenceEqual(Magic)) throw new InvalidDataException("not a .sng file (missing SNGPKG header)");
        p.Version = r.ReadUInt32();
        if (p.Version != 1) throw new InvalidDataException($"unsupported .sng version {p.Version}");
        p.XorMask = r.ReadBytes(16);

        // metadata section
        ulong metaLen = r.ReadUInt64();
        long metaStart = s.Position;
        if (metaLen < 8 || metaLen > (ulong)(total - metaStart)) throw new InvalidDataException("bad metadata length");
        ulong metaCount = r.ReadUInt64();
        if (metaCount > MaxMetadataPairs) throw new InvalidDataException("too many metadata entries");
        long metaEnd = metaStart + (long)metaLen;
        for (ulong i = 0; i < metaCount; i++)
        {
            var key = ReadLenString(r, s, metaEnd);
            var value = ReadLenString(r, s, metaEnd);
            p.Metadata.Add(new(key, value));
        }
        if (s.Position != metaEnd) throw new InvalidDataException("metadata section length mismatch");

        // file index section
        ulong idxLen = r.ReadUInt64();
        long idxStart = s.Position;
        if (idxLen < 8 || idxLen > (ulong)(total - idxStart)) throw new InvalidDataException("bad file index length");
        ulong fileCount = r.ReadUInt64();
        if (fileCount > MaxFiles) throw new InvalidDataException("too many files");
        long idxEnd = idxStart + (long)idxLen;
        for (ulong i = 0; i < fileCount; i++)
        {
            if (s.Position + 1 > idxEnd) throw new InvalidDataException("file index truncated");
            int nameLen = r.ReadByte();
            if (s.Position + nameLen + 16 > idxEnd) throw new InvalidDataException("file index truncated");
            var name = Encoding.UTF8.GetString(r.ReadBytes(nameLen));
            ulong len = r.ReadUInt64(), off = r.ReadUInt64();
            p.Files.Add(new SngEntry { Name = name, Length = len, Offset = off });
        }
        if (s.Position != idxEnd) throw new InvalidDataException("file index section length mismatch");

        // file data section
        if (s.Position + 8 > total) throw new InvalidDataException("file data section missing");
        p.FileDataLength = r.ReadUInt64();
        p.FileDataOffset = (ulong)s.Position;
        if (p.FileDataLength > (ulong)total - p.FileDataOffset) throw new InvalidDataException("file data truncated (download incomplete?)");
        ulong dataEnd = p.FileDataOffset + p.FileDataLength;
        foreach (var f in p.Files)
        {
            if (f.Offset < p.FileDataOffset || f.Offset > dataEnd || f.Length > dataEnd - f.Offset)
                throw new InvalidDataException($"file '{f.Name}' points outside the data section");
        }
        return p;
    }

    static string ReadLenString(BinaryReader r, Stream s, long end)
    {
        if (s.Position + 4 > end) throw new InvalidDataException("metadata truncated");
        int len = r.ReadInt32();
        if (len < 0 || len > MaxStringBytes || s.Position + len > end) throw new InvalidDataException("bad metadata string length");
        return Encoding.UTF8.GetString(r.ReadBytes(len));
    }

    /// <summary>Applies (or removes: XOR is symmetric) the mask to <paramref name="buf"/>, whose first byte is
    /// byte <paramref name="filePos"/> of the file.</summary>
    public static void Mask(byte[] mask, byte[] buf, int count, ulong filePos)
    {
        for (int i = 0; i < count; i++)
        {
            ulong pos = filePos + (ulong)i;
            buf[i] ^= (byte)(mask[pos % 16] ^ (byte)pos);
        }
    }

    /// <summary>Copies one file's unmasked contents to <paramref name="dest"/>.</summary>
    public void CopyFile(Stream sng, SngEntry e, Stream dest, CancellationToken ct = default)
    {
        sng.Position = (long)e.Offset;
        var buf = new byte[81920];
        ulong done = 0;
        while (done < e.Length)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min((ulong)buf.Length, e.Length - done);
            int n = sng.Read(buf, 0, want);
            if (n <= 0) throw new InvalidDataException($"unexpected end of file in '{e.Name}'");
            Mask(XorMask, buf, n, done);
            dest.Write(buf, 0, n);
            done += (ulong)n;
        }
    }

    public byte[] ReadFile(Stream sng, SngEntry e)
    {
        var ms = new MemoryStream();
        CopyFile(sng, e, ms);
        return ms.ToArray();
    }

    /// <summary>Writes a .sng (used by the tests; the plugin itself only reads).</summary>
    public static void Write(Stream o, IEnumerable<KeyValuePair<string, string>> metadata, IList<(string Name, byte[] Data)> files, byte[] xorMask)
    {
        if (xorMask == null || xorMask.Length != 16) throw new ArgumentException("xorMask must be 16 bytes");
        var w = new BinaryWriter(o, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(1u);
        w.Write(xorMask);

        var meta = new MemoryStream();
        var mw = new BinaryWriter(meta);
        var pairs = metadata.ToList();
        mw.Write((ulong)pairs.Count);
        foreach (var (k, v) in pairs)
        {
            var kb = Encoding.UTF8.GetBytes(k); var vb = Encoding.UTF8.GetBytes(v);
            mw.Write(kb.Length); mw.Write(kb); mw.Write(vb.Length); mw.Write(vb);
        }
        w.Write((ulong)meta.Length);
        w.Write(meta.ToArray());

        // file index: offsets are absolute, so compute the index size first
        long idxSize = 8;
        foreach (var f in files) idxSize += 1 + Encoding.UTF8.GetByteCount(f.Name) + 16;
        ulong dataStart = (ulong)(o.Position + 8 + idxSize + 8);
        w.Write((ulong)idxSize);
        w.Write((ulong)files.Count);
        ulong off = dataStart;
        foreach (var f in files)
        {
            var nb = Encoding.UTF8.GetBytes(f.Name);
            if (nb.Length > 255) throw new ArgumentException("file name too long");
            w.Write((byte)nb.Length); w.Write(nb);
            w.Write((ulong)f.Data.Length); w.Write(off);
            off += (ulong)f.Data.Length;
        }
        w.Write(off - dataStart);
        foreach (var f in files)
        {
            var copy = (byte[])f.Data.Clone();
            Mask(xorMask, copy, copy.Length, 0);
            w.Write(copy);
        }
        w.Flush();
    }
}
