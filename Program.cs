using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DiskBurst;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

// The first argument that isn't an option is a folder to scan right away (that's what the context menu passes).
string[] valueOptions = { "--port", "--bench", "--mode", "--threads", "--token" };
var startPath = Installer.CleanPathArg(args.Where((a, i) => !a.StartsWith("--") && (i == 0 || !valueOptions.Contains(args[i - 1]))).FirstOrDefault());

// ---------- install / uninstall / CLI modes ----------
if (args.Contains("--install") || Installer.IsSetupExe) { Installer.Install(args.Contains("--quiet")); return; }
if (args.Contains("--uninstall")) { Installer.Uninstall(args.Contains("--quiet")); return; }
if (args.Contains("--register-menu")) { Installer.RegisterMenu(Environment.ProcessPath!); return; }
if (args.Contains("--unregister-menu")) { Installer.UnregisterMenu(); return; }

// Benchmark mode: DiskBurst --bench C:\ [--mode auto|mft|walk] [--threads N]
if (Arg("--bench") is string benchPath)
{
    Installer.AttachParentConsole();
    var s = new Scan(benchPath, int.Parse(Arg("--threads") ?? "0"), Arg("--mode") ?? "auto");
    await s.Start();
    Console.WriteLine($"[{s.Method}] {s.RootPath}: {s.Root.FileCount:N0} files, {s.Root.DirCount:N0} dirs, " +
                      $"{s.Root.Size / 1e9:F2} GB in {s.ElapsedMs:N0} ms ({s.Errors} errors)");
    if (s.MftNote != null) Console.WriteLine("note: " + s.MftNote);
    return;
}

if (args.Contains("--console")) Installer.AttachParentConsole();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var port = Arg("--port") ?? "0";
var openBrowser = !args.Contains("--no-browser");
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

var app = builder.Build();

// ---------- security ----------
// The API is only for the DiskBurst window. Without these checks, any web page open in a browser on this PC could
// find the port and call it (reading file names, starting scans, opening Explorer). So:
//  - every API call must carry a random per-run token, which only the window we open receives (in its URL);
//  - the Host header must be our own loopback address, which defeats DNS-rebinding;
//  - the UI refuses to be framed and only loads its own scripts.
var token = Arg("--token") ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var tokenBytes = Encoding.UTF8.GetBytes(token);
app.Use(async (ctx, next) =>
{
    var host = ctx.Request.Host.Host;
    if (host != "127.0.0.1" && host != "localhost")
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        var sent = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-DiskBurst-Token"].ToString());
        if (!CryptographicOperations.FixedTimeEquals(sent, tokenBytes))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    ctx.Response.Headers.XFrameOptions = "DENY";
    ctx.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});
// The UI is embedded in the exe, so the program is a single file.
var ui = new Microsoft.Extensions.FileProviders.EmbeddedFileProvider(typeof(Scan).Assembly, "wwwroot");
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = ui });
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = ui,
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

Scan? current = null;
var scanLock = new object();
if (startPath != null && Directory.Exists(startPath))
{
    current = new Scan(startPath);
    _ = current.Start();
}

// ---------- API ----------

// Disconnected network drives can block for a long time, so probe every drive in parallel with a timeout.
app.MapGet("/api/drives", async () =>
{
    var probes = DriveInfo.GetDrives().Select(d => Task.Run(() =>
    {
        if (!d.IsReady) return null;
        return new
        {
            name = d.Name,
            label = d.VolumeLabel,
            format = d.DriveFormat,
            type = d.DriveType.ToString(),
            total = d.TotalSize,
            free = d.AvailableFreeSpace,
        };
    })).ToArray();
    await Task.WhenAny(Task.WhenAll(probes), Task.Delay(1500));
    return probes.Where(t => t.IsCompletedSuccessfully && t.Result != null).Select(t => t.Result);
});

app.MapGet("/api/info", () => new { admin = Environment.IsPrivilegedProcess });

// Relaunch this program elevated (Windows shows the UAC prompt); the new instance opens its own window.
app.MapPost("/api/elevate", (IHostApplicationLifetime life) =>
{
    try
    {
        var exe = Environment.ProcessPath!;
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory });
    }
    catch (System.ComponentModel.Win32Exception) { return Results.BadRequest(new { error = "Elevation was cancelled." }); }
    _ = Task.Delay(500).ContinueWith(_ => life.StopApplication());
    return Results.Ok();
});

app.MapPost("/api/scan", (string path, int? threads, string? mode) =>
{
    if (!Directory.Exists(path)) return Results.BadRequest(new { error = $"Folder not found: {path}" });
    lock (scanLock)
    {
        current?.Cancel();
        current = new Scan(path, threads ?? 0, mode ?? "auto");
        _ = current.Start();
        return Results.Ok(new { root = current.Root.Id, path = current.RootPath, threads = current.Threads });
    }
});

app.MapPost("/api/cancel", () => { current?.Cancel(); return Results.Ok(); });

app.MapGet("/api/status", () =>
{
    var s = current;
    if (s == null) return Results.Ok(new { active = false });
    long free = 0, total = 0;
    try { var di = new DriveInfo(Path.GetPathRoot(s.RootPath)!); free = di.AvailableFreeSpace; total = di.TotalSize; } catch { }
    return Results.Ok(new
    {
        active = true,
        running = s.Running,
        path = s.RootPath,
        elapsedMs = s.ElapsedMs,
        files = Interlocked.Read(ref s.Root.FileCount),
        dirs = Interlocked.Read(ref s.Root.DirCount),
        bytes = Interlocked.Read(ref s.Root.Size),
        errors = s.Errors,
        threads = s.Threads,
        method = s.Method,
        note = s.MftNote,
        phase = s.Phase,
        progress = s.Progress,
        driveFree = free,
        driveTotal = total,
    });
});

// Returns the subtree under `id` to `depth` levels. Items smaller than `minFrac` of the focus are merged into
// one "(n smaller items)" slice per directory, so the payload stays small even for multi-million-file drives.
app.MapGet("/api/tree", (int? id, int? depth, double? minFrac) =>
{
    var s = current;
    if (s == null) return Results.NotFound();
    var node = s.Get(id ?? 0) ?? s.Root;
    long focusSize = Math.Max(1, Interlocked.Read(ref node.Size));
    long min = (long)(focusSize * Math.Clamp(minFrac ?? 0.0015, 0, 1));
    int d = Math.Clamp(depth ?? 6, 1, 12);

    var ancestors = new JsonArray();
    for (var a = node; a != null; a = a.Parent)
        ancestors.Insert(0, new JsonObject { ["id"] = a.Id, ["name"] = a.Name });

    return Results.Ok(new JsonObject
    {
        ["running"] = s.Running,
        ["path"] = node.FullPath,
        ["ancestors"] = ancestors,
        ["tree"] = Build(node, d, min),
    });
});

app.MapPost("/api/reveal", (int id, string? file) =>
{
    var node = current?.Get(id);
    if (node == null) return Results.NotFound();
    var path = file == null ? node.FullPath : Path.Join(node.FullPath, file);
    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    return Results.Ok();
});

static JsonObject Build(DirNode n, int depth, long min)
{
    var o = new JsonObject
    {
        ["id"] = n.Id,
        ["name"] = n.Name,
        ["size"] = Interlocked.Read(ref n.Size),
        ["files"] = Interlocked.Read(ref n.FileCount),
        ["dirs"] = Interlocked.Read(ref n.DirCount),
    };
    if (!n.Listed) o["pending"] = true;
    if (n.Error != null) o["error"] = n.Error;
    if (depth <= 0) return o;

    var dirs = n.Dirs;     // snapshot (arrays are swapped, never mutated)
    var files = n.Files;
    var kids = new JsonArray();
    long otherSize = 0; int otherCount = 0;

    var sortedDirs = dirs.Select(c => (c, size: Interlocked.Read(ref c.Size))).OrderByDescending(x => x.size);
    foreach (var (c, size) in sortedDirs)
    {
        if (size >= min && size > 0) kids.Add(Build(c, depth - 1, min));
        else if (size > 0 || !c.Listed) { otherSize += size; otherCount++; }
    }

    var idx = Enumerable.Range(0, files.Sizes.Length).OrderByDescending(i => files.Sizes[i]);
    foreach (var i in idx)
    {
        long size = files.Sizes[i];
        if (size >= min && size > 0) kids.Add(new JsonObject { ["name"] = files.Names[i], ["size"] = size, ["file"] = true });
        else { otherSize += size; otherCount++; }
    }
    if (otherCount > 0 && otherSize > 0)
        kids.Add(new JsonObject { ["name"] = $"{otherCount:N0} smaller items", ["size"] = otherSize, ["other"] = true, ["count"] = otherCount });
    if (kids.Count > 0) o["children"] = kids;
    return o;
}

// ---------- start + open browser ----------

await app.StartAsync();
var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/?t=" + token;
Console.WriteLine($"DiskBurst running at {url}  (Ctrl+C to quit)");
AppWindow? window = null;
var life = app.Services.GetRequiredService<IHostApplicationLifetime>();
if (!openBrowser) { /* --no-browser: just serve */ }
else if (args.Contains("--tab")) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
else
{
    window = AppWindow.Open(url);
    // Closing the window quits DiskBurst.
    if (window != null)
        _ = Task.Run(async () =>
        {
            try { await window.WaitForCloseAsync(life.ApplicationStopping); life.StopApplication(); }
            catch (OperationCanceledException) { }
        });
}

await app.WaitForShutdownAsync();
window?.Close();
