using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskBurst;

/// <summary>
/// Reads the NTFS Master File Table straight from the raw volume (\\.\C:) and rebuilds the directory tree from it.
/// This is how WizTree / Everything get through whole drives in seconds: one big sequential read of a few GB
/// instead of hundreds of thousands of per-folder directory queries. Requires administrator rights.
/// </summary>
public static class MftReader
{
    private const int ChunkBytes = 8 * 1024 * 1024;
    private const int RootRecord = 5;

    private const byte FlagInUse = 1, FlagDir = 2, FlagHasName = 4;

    /// <summary>True when `path` is the root of an NTFS volume and we're elevated.</summary>
    public static bool CanUse(string path, out string reason)
    {
        reason = "";
        var root = Path.GetPathRoot(path);
        if (root == null || !string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
            || root.StartsWith(@"\\"))
        { reason = "MFT mode only scans whole local drives"; return false; }
        if (!Environment.IsPrivilegedProcess) { reason = "MFT mode needs administrator rights"; return false; }
        try
        {
            if (!string.Equals(new DriveInfo(root).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            { reason = "MFT mode needs an NTFS drive"; return false; }
        }
        catch (Exception ex) { reason = ex.Message; return false; }
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    private sealed class Extra(int baseIndex, string? name, int parent, ushort parentSeq, long size, bool hasSize)
    {
        public readonly int BaseIndex = baseIndex;
        public readonly string? Name = name;
        public readonly int Parent = parent;
        public readonly ushort ParentSeq = parentSeq;
        public readonly long Size = size;
        public readonly bool HasSize = hasSize;
    }

    private sealed class Table(int n)
    {
        public readonly string?[] Name = new string?[n];
        public readonly int[] Parent = new int[n];
        public readonly ushort[] ParentSeq = new ushort[n];
        public readonly ushort[] Seq = new ushort[n];
        public readonly long[] Size = new long[n];
        public readonly byte[] Flags = new byte[n];
        public readonly ConcurrentBag<Extra> Extras = new();
    }

    /// <summary>Reads the MFT of the drive `scan.RootPath` and fills `scan.Root` with the complete tree.</summary>
    public static void Populate(Scan scan, CancellationToken ct)
    {
        var letter = Path.GetPathRoot(scan.RootPath)!.TrimEnd('\\');
        using var h = CreateFileW(@"\\.\" + letter, 0x80000000 /*GENERIC_READ*/, 3 /*share r/w*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException($"Cannot open volume {letter} (error {Marshal.GetLastWin32Error()})");

        // ---- boot sector
        var boot = new byte[4096];
        RandomAccess.Read(h, boot, 0);
        if (System.Text.Encoding.ASCII.GetString(boot, 3, 8) != "NTFS    ") throw new IOException("Not an NTFS boot sector");
        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(0x0B));
        int spc = boot[0x0D];
        long clusterSize = (long)bytesPerSector * (spc <= 0x80 ? spc : 1 << (256 - spc));
        long mftLcn = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(0x30));
        sbyte cpr = (sbyte)boot[0x40];
        int recordSize = cpr > 0 ? (int)(cpr * clusterSize) : 1 << -cpr;

        // ---- record 0 ($MFT itself) tells us where the rest of the MFT lives
        var first = new byte[Math.Max(clusterSize, recordSize)];
        RandomAccess.Read(h, first, mftLcn * clusterSize);
        var rec0 = first.AsSpan(0, recordSize);
        if (!Fixup(rec0)) throw new IOException("Corrupt $MFT record");
        var (runs, mftBytes) = MftDataRuns(rec0);
        if (runs.Count == 0) throw new IOException("$MFT has no data runs");

        int total = (int)Math.Min(int.MaxValue - 1, mftBytes / recordSize);
        var t = new Table(total);
        scan.SetProgress("Reading MFT", 0);

        // ---- read sequentially, parse chunks in parallel
        int maxInFlight = Math.Clamp(Environment.ProcessorCount, 2, 16);
        using var gate = new SemaphoreSlim(maxInFlight);
        var tasks = new List<Task>();
        var pool = new ConcurrentBag<byte[]>();
        long recIndex = 0;
        foreach (var (lcn, clusters) in runs)
        {
            long extentBytes = clusters * clusterSize, pos = 0;
            while (pos < extentBytes && recIndex < total)
            {
                ct.ThrowIfCancellationRequested();
                int len = (int)Math.Min(ChunkBytes, extentBytes - pos);
                gate.Wait(ct);
                if (!pool.TryTake(out var buf)) buf = new byte[ChunkBytes];
                int read = RandomAccess.Read(h, buf.AsSpan(0, len), lcn * clusterSize + pos);
                int count = (int)Math.Min(read / recordSize, total - recIndex);
                int firstRec = (int)recIndex;
                tasks.Add(Task.Run(() =>
                {
                    try { for (int i = 0; i < count; i++) ParseRecord(buf.AsSpan(i * recordSize, recordSize), firstRec + i, t); }
                    finally { pool.Add(buf); gate.Release(); }
                }));
                recIndex += count;
                pos += len;
                scan.SetProgress("Reading MFT", (double)recIndex / total);
            }
        }
        Task.WaitAll(tasks.ToArray());

        // Attributes stored in extension records belong to their base record.
        foreach (var x in t.Extras)
        {
            int b = x.BaseIndex;
            if (b < 0 || b >= total) continue;
            if (x.Name != null && t.Name[b] == null) { t.Name[b] = x.Name; t.Parent[b] = x.Parent; t.ParentSeq[b] = x.ParentSeq; t.Flags[b] |= FlagHasName; }
            if (x.HasSize) t.Size[b] = x.Size;
        }

        scan.SetProgress("Building tree", 1);
        BuildTree(scan, t, total);
    }

    private static void BuildTree(Scan scan, Table t, int n)
    {
        // child linked lists
        var firstChild = new int[n];
        var next = new int[n];
        Array.Fill(firstChild, -1);
        for (int i = 0; i < n; i++)
        {
            if ((t.Flags[i] & (FlagInUse | FlagHasName)) != (FlagInUse | FlagHasName) || i == RootRecord) continue;
            int p = t.Parent[i];
            if (p < 0 || p >= n || t.Seq[p] != t.ParentSeq[i] || (t.Flags[p] & FlagDir) == 0) continue; // orphan / stale
            next[i] = firstChild[p];
            firstChild[p] = i;
        }

        // breadth-first: create DirNodes, attach file lists
        var root = scan.Root;
        var order = new List<(DirNode node, int rec)> { (root, RootRecord) };
        var names = new List<string>();
        var sizes = new List<long>();
        var dirs = new List<DirNode>();
        for (int qi = 0; qi < order.Count; qi++)
        {
            var (node, rec) = order[qi];
            names.Clear(); sizes.Clear(); dirs.Clear();
            for (int c = firstChild[rec]; c != -1; c = next[c])
            {
                if ((t.Flags[c] & FlagDir) != 0)
                {
                    var d = scan.NewNode(t.Name[c]!, node);
                    dirs.Add(d);
                    order.Add((d, c));
                }
                else
                {
                    names.Add(t.Name[c]!);
                    sizes.Add(t.Size[c]);
                }
            }
            long sum = 0;
            foreach (var s in sizes) sum += s;
            node.Size = sum;
            node.FileCount = names.Count;
            node.DirCount = dirs.Count;
            node.Files = new FileList(names.ToArray(), sizes.ToArray());
            node.Dirs = dirs.ToArray();
        }

        // roll totals up (children always come after their parent in BFS order)
        for (int i = order.Count - 1; i > 0; i--)
        {
            var c = order[i].node;
            var p = c.Parent!;
            p.Size += c.Size; p.FileCount += c.FileCount; p.DirCount += c.DirCount;
        }
        foreach (var (node, _) in order) node.Listed = true;
    }

    // ------------------------------------------------------------------ record parsing

    private static bool Fixup(Span<byte> r)
    {
        if (r.Length < 48 || r[0] != 'F' || r[1] != 'I' || r[2] != 'L' || r[3] != 'E') return false;
        int usaOfs = BinaryPrimitives.ReadUInt16LittleEndian(r[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(r[6..]);
        if (usaCount < 2 || usaOfs + usaCount * 2 > r.Length) return false;
        int stride = r.Length / (usaCount - 1);
        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(r[usaOfs..]);
        for (int i = 1; i < usaCount; i++)
        {
            int p = i * stride - 2;
            if (BinaryPrimitives.ReadUInt16LittleEndian(r[p..]) != usn) return false;
            r[p] = r[usaOfs + i * 2];
            r[p + 1] = r[usaOfs + i * 2 + 1];
        }
        return true;
    }

    private static void ParseRecord(Span<byte> r, int index, Table t)
    {
        if (!Fixup(r)) return;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(r[0x16..]);
        if ((flags & 1) == 0) return; // not in use
        ushort seq = BinaryPrimitives.ReadUInt16LittleEndian(r[0x10..]);
        long baseRef = BinaryPrimitives.ReadInt64LittleEndian(r[0x20..]) & 0xFFFFFFFFFFFF;
        bool isExtension = baseRef != 0;

        string? name = null; int nameNs = -1; int parent = -1; ushort parentSeq = 0;
        long size = 0; bool hasSize = false;

        int used = Math.Min((int)BinaryPrimitives.ReadUInt32LittleEndian(r[0x18..]), r.Length);
        int off = BinaryPrimitives.ReadUInt16LittleEndian(r[0x14..]);
        while (off + 16 <= used)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(r[off..]);
            if (type == 0xFFFFFFFF) break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(r[(off + 4)..]);
            if (len < 16 || off + len > used) break;
            byte nonResident = r[off + 8];
            byte attrNameLen = r[off + 9];

            if (type == 0x30 && nonResident == 0) // $FILE_NAME
            {
                int c = off + BinaryPrimitives.ReadUInt16LittleEndian(r[(off + 0x14)..]);
                if (c + 0x42 <= off + len)
                {
                    int nlen = r[c + 0x40];
                    byte ns = r[c + 0x41];
                    // Prefer the long (Win32/POSIX) name over the 8.3 DOS alias (namespace 2).
                    bool better = name == null || (nameNs == 2 && ns != 2);
                    if (better && c + 0x42 + nlen * 2 <= off + len)
                    {
                        long pref = BinaryPrimitives.ReadInt64LittleEndian(r[c..]);
                        parent = (int)(pref & 0xFFFFFFFFFFFF);
                        parentSeq = (ushort)(pref >> 48);
                        name = new string(MemoryMarshal.Cast<byte, char>(r.Slice(c + 0x42, nlen * 2)));
                        nameNs = ns;
                    }
                }
            }
            else if (type == 0x80 && attrNameLen == 0) // unnamed $DATA stream
            {
                if (nonResident == 0)
                {
                    size = BinaryPrimitives.ReadUInt32LittleEndian(r[(off + 0x10)..]);
                    hasSize = true;
                }
                else if (BinaryPrimitives.ReadInt64LittleEndian(r[(off + 0x10)..]) == 0) // lowest VCN 0 holds the sizes
                {
                    size = BinaryPrimitives.ReadInt64LittleEndian(r[(off + 0x30)..]);
                    hasSize = true;
                }
            }
            off += len;
        }

        if (isExtension)
        {
            if (name != null || hasSize)
                t.Extras.Add(new Extra((int)baseRef, name, parent, parentSeq, size, hasSize));
            return;
        }

        t.Seq[index] = seq;
        byte f = FlagInUse;
        if ((flags & 2) != 0) f |= FlagDir;
        if (name != null)
        {
            f |= FlagHasName;
            t.Name[index] = name;
            t.Parent[index] = parent;
            t.ParentSeq[index] = parentSeq;
        }
        if (hasSize) t.Size[index] = size;
        t.Flags[index] = f; // only the base record writes its own slot; extension data is merged afterwards
    }

    private static (List<(long lcn, long clusters)> runs, long realSize) MftDataRuns(Span<byte> r)
    {
        var runs = new List<(long, long)>();
        int used = Math.Min((int)BinaryPrimitives.ReadUInt32LittleEndian(r[0x18..]), r.Length);
        int off = BinaryPrimitives.ReadUInt16LittleEndian(r[0x14..]);
        while (off + 16 <= used)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(r[off..]);
            if (type == 0xFFFFFFFF) break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(r[(off + 4)..]);
            if (len < 16) break;
            if (type == 0x80 && r[off + 8] != 0 && r[off + 9] == 0)
            {
                long realSize = BinaryPrimitives.ReadInt64LittleEndian(r[(off + 0x30)..]);
                int p = off + BinaryPrimitives.ReadUInt16LittleEndian(r[(off + 0x20)..]);
                long lcn = 0;
                while (p < off + len && r[p] != 0)
                {
                    int lenBytes = r[p] & 0xF, offBytes = r[p] >> 4;
                    p++;
                    long clusters = 0;
                    for (int i = 0; i < lenBytes; i++) clusters |= (long)r[p + i] << (8 * i);
                    p += lenBytes;
                    if (offBytes == 0) continue; // sparse run (not expected in $MFT)
                    long delta = 0;
                    for (int i = 0; i < offBytes; i++) delta |= (long)r[p + i] << (8 * i);
                    if ((r[p + offBytes - 1] & 0x80) != 0) delta -= 1L << (8 * offBytes); // sign-extend
                    p += offBytes;
                    lcn += delta;
                    runs.Add((lcn, clusters));
                }
                return (runs, realSize);
            }
            off += len;
        }
        return (runs, 0);
    }
}
