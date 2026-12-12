using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;

namespace DiskBurst;

/// <summary>Immutable file listing for one directory (swapped in atomically once listed).</summary>
public sealed class FileList
{
    public static readonly FileList Empty = new(Array.Empty<string>(), Array.Empty<long>());
    public readonly string[] Names;
    public readonly long[] Sizes;
    public FileList(string[] names, long[] sizes) { Names = names; Sizes = sizes; }
}

public sealed class DirNode
{
    public readonly int Id;
    public readonly string Name;
    public readonly DirNode? Parent;
    public readonly int Depth;

    // Replaced (never mutated) once this directory has been listed, so readers can snapshot safely.
    public DirNode[] Dirs = Array.Empty<DirNode>();
    public FileList Files = FileList.Empty;

    // Totals including all descendants; updated with Interlocked as the scan progresses.
    public long Size;
    public long FileCount;
    public long DirCount;

    public volatile bool Listed;
    public string? Error;

    public DirNode(int id, string name, DirNode? parent)
    {
        Id = id; Name = name; Parent = parent; Depth = parent == null ? 0 : parent.Depth + 1;
    }

    public string FullPath => Parent == null ? Name : Path.Join(Parent.FullPath, Name);
}

/// <summary>
/// Parallel directory scanner. Uses .NET's FileSystemEnumerable, which on Windows is a thin wrapper over
/// NtQueryDirectoryFile: file sizes and attributes come straight from the directory listing, so there is
/// no per-file stat/open. Directories are processed by a pool of dedicated threads (work-stealing LIFO stack),
/// which keeps many I/O requests in flight — the main reason this is much faster than a recursive walk.
/// </summary>
public sealed class Scan
{
    public DirNode Root { get; }
    public string RootPath { get; }
    public bool Running => _running;
    public long ElapsedMs => _sw.ElapsedMilliseconds;
    public int Threads { get; }
    public long Errors => Interlocked.Read(ref _errors);
    /// <summary>"mft" (raw NTFS table, admin only) or "walk" (parallel directory enumeration).</summary>
    public string Method { get; private set; } = "walk";
    /// <summary>Why the MFT reader wasn't used (or failed), shown in the UI.</summary>
    public string? MftNote { get; private set; }
    public string? Phase { get; private set; }
    public double Progress { get; private set; } = -1;
    private readonly string _mode;

    private readonly List<DirNode> _nodes = new();
    private readonly object _nodesLock = new();
    private readonly ConcurrentStack<DirNode> _work = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _sw = new();
    private volatile bool _running;
    private int _pending;
    private long _errors;

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,          // include hidden + system files (default skips them!)
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,        // fewer kernel round-trips per directory
    };

    /// <param name="mode">"auto" (MFT when possible), "mft" or "walk".</param>
    public Scan(string rootPath, int threads = 0, string mode = "auto")
    {
        _mode = mode;
        RootPath = Path.GetFullPath(rootPath);
        Root = NewNode(RootPath, null);
        Threads = threads > 0 ? threads : Math.Clamp(Environment.ProcessorCount * 2, 4, 48);
    }

    public DirNode? Get(int id)
    {
        lock (_nodesLock) return id >= 0 && id < _nodes.Count ? _nodes[id] : null;
    }

    public int NodeCount { get { lock (_nodesLock) return _nodes.Count; } }

    internal DirNode NewNode(string name, DirNode? parent)
    {
        lock (_nodesLock)
        {
            var n = new DirNode(_nodes.Count, name, parent);
            _nodes.Add(n);
            return n;
        }
    }

    public void Cancel() => _cts.Cancel();

    internal void SetProgress(string phase, double progress) { Phase = phase; Progress = progress; }

    public Task Start()
    {
        _running = true;
        _sw.Start();

        bool tryMft = _mode != "walk";
        string reason = "";
        if (tryMft && !MftReader.CanUse(RootPath, out reason))
        {
            tryMft = false;
            if (_mode == "mft" || reason.Contains("administrator")) MftNote = reason;
        }
        if (!tryMft) return StartWalk();

        Method = "mft";
        return Task.Run(async () =>
        {
            try
            {
                MftReader.Populate(this, _cts.Token);
                Phase = null; Progress = -1;
                _sw.Stop();
                _running = false;
            }
            catch (OperationCanceledException) { _sw.Stop(); _running = false; }
            catch (Exception ex)
            {
                // Anything unexpected in the raw reader: fall back to the normal scanner.
                MftNote = "MFT read failed, used normal scan: " + ex.Message;
                Method = "walk";
                Phase = null; Progress = -1;
                Root.Dirs = Array.Empty<DirNode>(); Root.Files = FileList.Empty;
                Root.Size = Root.FileCount = Root.DirCount = 0; Root.Listed = false;
                await StartWalk();
            }
        });
    }

    private Task StartWalk()
    {
        _pending = 1;
        _work.Push(Root);
        _signal.Release();

        var done = new TaskCompletionSource();
        int alive = Threads;
        for (int i = 0; i < Threads; i++)
        {
            var t = new Thread(() =>
            {
                try { Worker(); }
                finally
                {
                    if (Interlocked.Decrement(ref alive) == 0)
                    {
                        _sw.Stop();
                        _running = false;
                        done.TrySetResult();
                    }
                }
            })
            { IsBackground = true, Name = $"scan-{i}", Priority = ThreadPriority.BelowNormal };
            t.Start();
        }
        return done.Task;
    }

    private void Worker()
    {
        var ct = _cts.Token;
        while (true)
        {
            _signal.Wait();
            if (ct.IsCancellationRequested || Volatile.Read(ref _pending) == 0)
            {
                _signal.Release(); // cascade the wake-up so every worker exits
                return;
            }
            if (!_work.TryPop(out var dir)) continue;

            int added = ListDirectory(dir);
            if (added > 0)
            {
                Interlocked.Add(ref _pending, added);
                _signal.Release(added);
            }
            if (Interlocked.Decrement(ref _pending) == 0)
                _signal.Release(); // finished: wake everyone up so they can exit
        }
    }

    private readonly record struct Entry(string Name, long Length, bool IsDir, bool IsReparse);

    private int ListDirectory(DirNode dir)
    {
        var path = dir.FullPath;
        var dirs = new List<DirNode>();
        var names = new List<string>();
        var sizes = new List<long>();
        long total = 0;

        try
        {
            var en = new FileSystemEnumerable<Entry>(path,
                (ref FileSystemEntry e) => new Entry(
                    e.FileName.ToString(),
                    e.Length,
                    e.IsDirectory,
                    (e.Attributes & FileAttributes.ReparsePoint) != 0),
                Options);

            foreach (var e in en)
            {
                if (e.IsDir)
                {
                    // Junctions / symlinks would double count or loop: skip them like other disk analyzers.
                    if (e.IsReparse) continue;
                    dirs.Add(NewNode(e.Name, dir));
                }
                else
                {
                    names.Add(e.Name);
                    sizes.Add(e.Length);
                    total += e.Length;
                }
            }
        }
        catch (Exception ex)
        {
            dir.Error = ex.Message;
            Interlocked.Increment(ref _errors);
        }

        // Children first, then sizes: a reader may see a listed node with not-yet-added totals, never the opposite.
        dir.Files = new FileList(names.ToArray(), sizes.ToArray());
        dir.Dirs = dirs.ToArray();

        int fileCount = names.Count, dirCount = dirs.Count;
        for (var n = dir; n != null; n = n.Parent)
        {
            if (total != 0) Interlocked.Add(ref n.Size, total);
            if (fileCount != 0) Interlocked.Add(ref n.FileCount, fileCount);
            if (dirCount != 0) Interlocked.Add(ref n.DirCount, dirCount);
        }
        dir.Listed = true;

        // Push in reverse so the stack pops them in natural order (depth-first keeps the working set small).
        for (int i = dirs.Count - 1; i >= 0; i--) _work.Push(dirs[i]);
        return dirs.Count;
    }
}
