using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// ####################################################################
// Detects and repairs asset bundles whose AssetBundle object has
// m_Container entries pointing past the end of m_PreloadTable.
//
// Some bundle tools prune m_PreloadTable without renumbering the
// container's preloadIndex. Unity does not bounds check that range
// in release builds, so LoadAsset reads past the table and "preloads"
// random objects from memory. That can strip the scripts off pooled
// vanilla prefabs and crash the game later when they are cloned.
//
// This class has no Unity dependency so it can be tested on its own.
// It only reads the file. A repaired copy is returned as bytes (an
// uncompressed UnityFS archive) and never written back to disk.
// ####################################################################

public static class BundlePreloadRepair
{

    public class Result
    {
        // True when the bundle was parsed and every entry is in range
        public bool Valid;
        // Repaired bundle bytes (null unless entries were fixed)
        public byte[] Repaired;
        // Number of container entries that were out of range
        public int BadEntries;
        // Human readable reason when the bundle could not be checked
        public string Skipped;
    }

    class Block { public uint USize; public uint CSize; public ushort Flags; public long UOffset; public long COffset; }
    class Node { public long Offset; public long Size; public uint Flags; public string Path; }

    // ####################################################################
    // ####################################################################

    // Check a bundle on disk. Only reads the blocks that hold the
    // serialized files (the texture data in .resS is not touched),
    // unless a repair is needed, then the whole archive is read.
    public static Result Check(string path)
    {
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            return Check(fs);
        }
    }

    public static Result Check(Stream fs)
    {
        var res = new Result();
        var hdr = new BigReader(fs);
        string sig = hdr.CString();
        if (sig != "UnityFS") return Skip(res, "not a UnityFS archive (" + sig + ")");
        uint version = hdr.U32();
        string unityVersion = hdr.CString();
        string unityRevision = hdr.CString();
        long size = hdr.I64();
        uint cBiSize = hdr.U32();
        uint uBiSize = hdr.U32();
        uint flags = hdr.U32();
        // Bits we understand: compression, combined, info at end, padding
        if ((flags & ~0x2FFu) != 0) return Skip(res, "unsupported archive flags 0x" + flags.ToString("x"));
        if (version >= 7) hdr.Align(16);
        long afterHeader = fs.Position;

        byte[] biRaw;
        if ((flags & 0x80) != 0)
        {
            fs.Position = fs.Length - cBiSize;
            biRaw = hdr.Bytes((int)cBiSize);
            fs.Position = afterHeader;
        }
        else
        {
            biRaw = hdr.Bytes((int)cBiSize);
        }
        if ((flags & 0x200) != 0) hdr.Align(16);
        long dataStart = fs.Position;

        byte[] bi = Decompress(biRaw, (int)uBiSize, (int)(flags & 0x3F));
        if (bi == null) return Skip(res, "unsupported blocks info compression " + (flags & 0x3F));

        var br = new BigReader(new MemoryStream(bi));
        byte[] hash = br.Bytes(16);
        int blockCount = br.I32();
        var blocks = new List<Block>();
        long uoff = 0, coff = dataStart;
        for (int i = 0; i < blockCount; i++)
        {
            var b = new Block { USize = br.U32(), CSize = br.U32(), Flags = br.U16(), UOffset = uoff, COffset = coff };
            uoff += b.USize; coff += b.CSize;
            blocks.Add(b);
        }
        int nodeCount = br.I32();
        var nodes = new List<Node>();
        for (int i = 0; i < nodeCount; i++)
            nodes.Add(new Node { Offset = br.I64(), Size = br.I64(), Flags = br.U32(), Path = br.CString() });

        // Collect patches (absolute offset in uncompressed data -> value)
        var patches = new List<KeyValuePair<long, int>>();
        bool sawAssetBundle = false;
        foreach (var node in nodes)
        {
            if ((node.Flags & 4) == 0) continue; // not a serialized file
            byte[] sf = ReadRange(fs, blocks, node.Offset, node.Size);
            if (sf == null) return Skip(res, "unsupported block compression in " + node.Path);
            string why = CheckSerializedFile(sf, node.Offset, patches, ref res.BadEntries, ref sawAssetBundle);
            if (why != null) return Skip(res, why + " in " + node.Path);
        }
        if (!sawAssetBundle) return Skip(res, "no AssetBundle object found");
        if (patches.Count == 0) { res.Valid = true; return res; }

        // Rebuild the archive uncompressed with the patched values
        long total = uoff;
        if (total > int.MaxValue - 4096) return Skip(res, "archive too large to repair in memory");
        byte[] data = ReadRange(fs, blocks, 0, total);
        if (data == null) return Skip(res, "unsupported block compression");
        foreach (var kv in patches) WriteI32LE(data, kv.Key, kv.Value);

        res.Repaired = BuildArchive(version, unityVersion, unityRevision,
            flags, hash, blocks, nodes, data);
        return res;
    }

    static Result Skip(Result res, string why) { res.Skipped = why; return res; }

    // ####################################################################
    // SerializedFile parsing (format 17 and newer, Unity 2017.x+)
    // ####################################################################

    static string CheckSerializedFile(byte[] sf, long nodeOffset,
        List<KeyValuePair<long, int>> patches, ref int bad, ref bool sawAssetBundle)
    {
        var h = new BigReader(new MemoryStream(sf));
        h.U32(); h.U32();
        uint version = h.U32();
        long dataOffset = h.U32();
        if (version < 17) return "serialized file version " + version + " too old";
        bool big = h.U8() != 0;
        h.Bytes(3);
        if (version >= 22) { h.U32(); h.I64(); dataOffset = h.I64(); h.I64(); }

        var r = new EndianReader(sf, (int)h.Position, big);
        r.CString(); // unity version
        r.I32(); // target platform
        bool typeTree = r.U8() != 0;
        int typeCount = r.I32();
        if (typeCount < 0 || typeCount > 100000) return "bad type count";
        var classIds = new int[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            int classId = r.I32();
            classIds[i] = classId;
            r.U8(); // stripped
            short scriptIndex = r.I16();
            if (classId == 114) r.Skip(16); // script id
            r.Skip(16); // old type hash
            if (typeTree)
            {
                int nodes = r.I32();
                int strSize = r.I32();
                if (nodes < 0 || strSize < 0) return "bad type tree";
                r.Skip(nodes * (version >= 19 ? 32 : 24) + strSize);
                if (version >= 21) { int deps = r.I32(); if (deps < 0) return "bad type deps"; r.Skip(deps * 4); }
            }
        }

        int objectCount = r.I32();
        if (objectCount < 0 || objectCount > 10000000) return "bad object count";
        for (int i = 0; i < objectCount; i++)
        {
            r.Align(4);
            r.I64(); // path id
            long start = version >= 22 ? r.I64() : r.U32();
            uint size = r.U32();
            int typeIndex = r.I32();
            if (typeIndex < 0 || typeIndex >= typeCount) return "bad type index";
            if (classIds[typeIndex] != 142) continue; // AssetBundle
            sawAssetBundle = true;
            long objStart = dataOffset + start;
            if (objStart < 0 || objStart + size > sf.Length) return "AssetBundle object out of range";
            string why = CheckAssetBundle(sf, (int)objStart, (int)size, big,
                nodeOffset, patches, ref bad);
            if (why != null) return why;
        }
        return null;
    }

    // AssetBundle: m_Name, m_PreloadTable, m_Container, ...
    static string CheckAssetBundle(byte[] sf, int start, int size, bool big,
        long nodeOffset, List<KeyValuePair<long, int>> patches, ref int bad)
    {
        var r = new EndianReader(sf, start, big) { Base = start, Limit = start + size };
        int nameLen = r.I32();
        if (nameLen < 0 || nameLen > size) return "bad bundle name";
        r.Skip(nameLen); r.Align(4);
        int preloads = r.I32();
        if (preloads < 0 || preloads * 12L > size) return "bad preload table";
        var fileIds = new int[preloads];
        var pathIds = new long[preloads];
        for (int i = 0; i < preloads; i++) { fileIds[i] = r.I32(); pathIds[i] = r.I64(); }
        int entries = r.I32();
        if (entries < 0 || entries * 24L > size) return "bad container";
        for (int i = 0; i < entries; i++)
        {
            int keyLen = r.I32();
            if (keyLen < 0 || keyLen > size) return "bad container key";
            r.Skip(keyLen); r.Align(4);
            int at = r.Pos;
            int index = r.I32();
            int count = r.I32();
            int fileId = r.I32();
            long pathId = r.I64();
            if (index >= 0 && count >= 0 && (long)index + count <= preloads) continue;
            bad += 1;
            // Point the entry at the asset itself (as Unity would)
            int found = -1;
            for (int n = 0; n < preloads; n++)
                if (fileIds[n] == fileId && pathIds[n] == pathId) { found = n; break; }
            patches.Add(new KeyValuePair<long, int>(nodeOffset + at, found < 0 ? 0 : found));
            patches.Add(new KeyValuePair<long, int>(nodeOffset + at + 4, found < 0 ? 0 : 1));
        }
        return null;
    }

    // ####################################################################
    // Archive helpers
    // ####################################################################

    // Read uncompressed range [offset, offset+size) of the archive data
    static byte[] ReadRange(Stream fs, List<Block> blocks, long offset, long size)
    {
        var dst = new byte[size];
        long end = offset + size;
        foreach (var b in blocks)
        {
            long bEnd = b.UOffset + b.USize;
            if (bEnd <= offset || b.UOffset >= end) continue;
            fs.Position = b.COffset;
            var raw = new byte[b.CSize];
            ReadFully(fs, raw);
            byte[] plain = Decompress(raw, (int)b.USize, b.Flags & 0x3F);
            if (plain == null) return null;
            long from = Math.Max(offset, b.UOffset);
            long to = Math.Min(end, bEnd);
            Buffer.BlockCopy(plain, (int)(from - b.UOffset), dst, (int)(from - offset), (int)(to - from));
        }
        return dst;
    }

    static byte[] BuildArchive(uint version, string unityVersion, string unityRevision,
        uint flags, byte[] hash, List<Block> blocks, List<Node> nodes, byte[] data)
    {
        var bi = new MemoryStream();
        var w = new BigWriter(bi);
        w.Bytes(hash);
        w.I32(blocks.Count);
        foreach (var b in blocks) { w.U32(b.USize); w.U32(b.USize); w.U16((ushort)(b.Flags & ~0x3F)); }
        w.I32(nodes.Count);
        foreach (var n in nodes) { w.I64(n.Offset); w.I64(n.Size); w.U32(n.Flags); w.CString(n.Path); }
        byte[] biBytes = bi.ToArray();

        var outs = new MemoryStream(data.Length + biBytes.Length + 128);
        var o = new BigWriter(outs);
        o.CString("UnityFS");
        o.U32(version);
        o.CString(unityVersion);
        o.CString(unityRevision);
        long sizePos = outs.Position;
        o.I64(0);
        o.U32((uint)biBytes.Length);
        o.U32((uint)biBytes.Length);
        o.U32(flags & ~(0x3Fu | 0x80u | 0x200u));
        if (version >= 7) while (outs.Position % 16 != 0) outs.WriteByte(0);
        o.Bytes(biBytes);
        o.Bytes(data);
        long total = outs.Position;
        outs.Position = sizePos;
        o.I64(total);
        return outs.ToArray();
    }

    // compression: 0 none, 1 lzma (unsupported), 2/3 lz4
    static byte[] Decompress(byte[] src, int usize, int compression)
    {
        if (compression == 0) return src.Length == usize ? src : null;
        if (compression != 2 && compression != 3) return null;
        var dst = new byte[usize];
        Lz4Decode(src, dst);
        return dst;
    }

    static void Lz4Decode(byte[] src, byte[] dst)
    {
        int s = 0, d = 0;
        while (s < src.Length)
        {
            int token = src[s++];
            int lit = token >> 4;
            if (lit == 15) { int b; do { b = src[s++]; lit += b; } while (b == 255); }
            Buffer.BlockCopy(src, s, dst, d, lit);
            s += lit; d += lit;
            if (s >= src.Length) break;
            int off = src[s] | (src[s + 1] << 8);
            s += 2;
            int len = token & 15;
            if (len == 15) { int b; do { b = src[s++]; len += b; } while (b == 255); }
            len += 4;
            int m = d - off;
            if (off == 0 || m < 0) throw new InvalidDataException("bad lz4 offset");
            for (int i = 0; i < len; i++) dst[d++] = dst[m++];
        }
        if (d != dst.Length) throw new InvalidDataException("bad lz4 size");
    }

    static void ReadFully(Stream s, byte[] buf)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int n = s.Read(buf, got, buf.Length - got);
            if (n <= 0) throw new EndOfStreamException();
            got += n;
        }
    }

    static void WriteI32LE(byte[] buf, long at, int v)
    {
        buf[at] = (byte)v; buf[at + 1] = (byte)(v >> 8);
        buf[at + 2] = (byte)(v >> 16); buf[at + 3] = (byte)(v >> 24);
    }

    // ####################################################################
    // Readers and writers
    // ####################################################################

    class BigReader
    {
        readonly Stream s;
        public BigReader(Stream s) { this.s = s; }
        public long Position => s.Position;
        public byte[] Bytes(int n) { var b = new byte[n]; ReadFully(s, b); return b; }
        public byte U8() { int b = s.ReadByte(); if (b < 0) throw new EndOfStreamException(); return (byte)b; }
        public ushort U16() { var b = Bytes(2); return (ushort)(b[0] << 8 | b[1]); }
        public uint U32() { var b = Bytes(4); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
        public int I32() => (int)U32();
        public long I64() { long hi = U32(); long lo = U32(); return hi << 32 | lo; }
        public void Align(int n) { long p = s.Position; long a = (p + n - 1) / n * n; if (a != p) s.Position = a; }
        public string CString()
        {
            var sb = new List<byte>();
            for (int i = 0; i < 4096; i++) { byte b = U8(); if (b == 0) break; sb.Add(b); }
            return Encoding.UTF8.GetString(sb.ToArray());
        }
    }

    class EndianReader
    {
        readonly byte[] b; readonly bool big;
        public int Pos; public int Base; public int Limit;
        public EndianReader(byte[] b, int pos, bool big) { this.b = b; Pos = pos; this.big = big; Base = 0; Limit = b.Length; }
        void Need(int n) { if (n < 0 || Pos + n > Limit) throw new EndOfStreamException(); }
        public void Skip(int n) { Need(n); Pos += n; }
        public void Align(int n) { int rel = Pos - Base; int a = (rel + n - 1) / n * n; Skip(a - rel); }
        public byte U8() { Need(1); return b[Pos++]; }
        public short I16() { Need(2); int v = big ? (b[Pos] << 8 | b[Pos + 1]) : (b[Pos] | b[Pos + 1] << 8); Pos += 2; return (short)v; }
        public uint U32()
        {
            Need(4);
            uint v = big ? (uint)(b[Pos] << 24 | b[Pos + 1] << 16 | b[Pos + 2] << 8 | b[Pos + 3])
                         : (uint)(b[Pos] | b[Pos + 1] << 8 | b[Pos + 2] << 16 | b[Pos + 3] << 24);
            Pos += 4; return v;
        }
        public int I32() => (int)U32();
        public long I64()
        {
            long a = U32(), c = U32();
            return big ? (a << 32 | c) : (c << 32 | a);
        }
        public string CString()
        {
            int start = Pos;
            while (U8() != 0) { }
            return Encoding.UTF8.GetString(b, start, Pos - start - 1);
        }
    }

    class BigWriter
    {
        readonly Stream s;
        public BigWriter(Stream s) { this.s = s; }
        public void Bytes(byte[] b) => s.Write(b, 0, b.Length);
        public void U16(ushort v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
        public void U32(uint v) { U16((ushort)(v >> 16)); U16((ushort)v); }
        public void I32(int v) => U32((uint)v);
        public void I64(long v) { U32((uint)(v >> 32)); U32((uint)v); }
        public void CString(string v) { Bytes(Encoding.UTF8.GetBytes(v)); s.WriteByte(0); }
    }

}
