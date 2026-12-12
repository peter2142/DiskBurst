<img src="assets/DiskBurstLogo.png" alt="DiskBurst logo" width="120" align="right">

# DiskBurst

A fast disk space visualizer for Windows with an interactive sunburst chart that fills in live while it scans.

![DiskBurst showing C:\Program Files](docs/screenshot.png)

- **Fast.** Folders are listed in parallel, and file sizes come straight from the folder listing, with no separate
  lookup per file. Run as administrator, it reads a whole NTFS drive's file table directly, the way WizTree and
  Everything do.
- **Live.** The chart is drawn while the scan runs.
- **Interactive.** Click to zoom in and out with animated transitions, hover for details, and right-click to show an
  item in Explorer.
- **Integrated.** "Analyze with DiskBurst" appears when you right-click a folder or drive in Explorer.
- **Self-contained.** One exe, per-user install, no admin rights or .NET needed.

Inspired by [SpaceRadar](https://github.com/zz85/space-radar).

## Install

Download `DiskBurst-Setup.exe` from the [Releases](../../releases) page and run it. It installs for your user only:

- `%LOCALAPPDATA%\Programs\DiskBurst\DiskBurst.exe` and a Start menu shortcut
- **"Analyze with DiskBurst"** when right-clicking a folder, empty space inside a folder, or a drive. On Windows 11
  it's under "Show more options". File managers that show the Windows context menu, such as Arke, list it there too.
- An entry in Settings › Apps for uninstalling

The setup exe isn't code-signed, so Windows SmartScreen may warn about an unknown publisher the first time.
Choose "More info" › "Run anyway".

Silent install: `DiskBurst-Setup.exe --quiet`. Silent uninstall: `DiskBurst.exe --uninstall --quiet`.

## Using it

- Pick a drive on the start screen or type a folder path. You can also start DiskBurst from the right-click menu, or
  run `DiskBurst.exe "D:\Photos"`.
- Click a ring segment (or a row in the list) to zoom in. Click the centre, press Backspace/Esc, or use the mouse back
  button to go up.
- Hover for path, size and share. Right-click a segment (or ↗ in the list) to show it in Explorer.
- Closing the window quits DiskBurst.

### Fast mode (MFT, admin only)

When DiskBurst runs as administrator and you scan a **whole NTFS drive**, it reads the drive's Master File Table
directly from the volume, instead of listing folder by folder, and rebuilds the tree in memory. Use "Restart as
administrator" on the start screen, or start it from an elevated terminal. Folder scans, non-NTFS drives and any read
error fall back to the normal scan. The status bar shows `MFT` or `walk`.

MFT mode is newer and less tested than the normal scan. If its results look wrong, please open an issue with the output
of:

```powershell
DiskBurst.exe --bench C:\ --mode mft | Out-Host
DiskBurst.exe --bench C:\ --mode walk | Out-Host
```

### What gets counted

- Sizes are file sizes (not space used on disk).
- Junctions and symbolic links are skipped, so nothing is counted twice or loops.
- In the normal scan, a file with several hard links is counted once per link. In MFT mode it's counted once, and
  NTFS system files (`$MFT`, `$LogFile`, …) appear at the drive root.

## Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download) on Windows.

```powershell
dotnet run -c Release                # run the app
.\build-installer.ps1                # build dist\DiskBurst-Setup.exe (self-contained, ~45 MB)
```

Options: `--tab` (open in a normal browser tab instead of an app window), `--no-browser`, `--port N`, `--console`
(show the server log in the terminal), `--bench <path> [--mode auto|mft|walk] [--threads N]` (time a scan without the UI).

### How it works

| File | What it does |
|---|---|
| `Scanner.cs` | Parallel scanner: dedicated threads pull folders from a shared stack; `FileSystemEnumerable` (backed by `NtQueryDirectoryFile`) returns sizes with each listing. Totals roll up to parent folders as each folder finishes, so the chart can be drawn mid-scan. |
| `MftReader.cs` | Admin fast path: reads the raw NTFS Master File Table sequentially, parses records in parallel, and rebuilds the tree. |
| `Program.cs` | Local web server (ASP.NET Core, bound to 127.0.0.1) with a small JSON API. The UI only fetches the subtree in view, 6 levels deep, merging tiny items into "N smaller items". |
| `wwwroot/` | The UI: a canvas sunburst in plain JavaScript, no dependencies. Embedded in the exe. |
| `AppWindow.cs` | Opens the UI in a standalone Edge (or Chrome) app window and quits when it closes. |
| `Installer.cs` | Self-install, context menu registration, uninstall. |
| `assets/`, `tools/make-icon.py` | Logo sources (PNG + PSD). The script builds `DiskBurst.ico` and the window icon: the plain logo up to 32 px, the "DB" logo above. |

**Security:** the local server only answers requests that carry a random per-run token (given only to the window
DiskBurst opens) and whose Host is the loopback address. Other web pages in your browser can't use it, including
through DNS rebinding.

## License

[MIT](LICENSE). The self-contained build bundles the .NET runtime, which is also MIT-licensed
([.NET third-party notices](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT)).
