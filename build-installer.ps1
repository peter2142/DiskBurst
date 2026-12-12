# Builds dist\DiskBurst-Setup.exe: a single self-contained exe (no .NET needed on the target machine).
# Run as DiskBurst-Setup.exe it installs itself per-user; installed as DiskBurst.exe it is the app.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

dotnet publish -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o dist\publish
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

Copy-Item dist\publish\DiskBurst.exe dist\DiskBurst-Setup.exe -Force
$size = [math]::Round((Get-Item dist\DiskBurst-Setup.exe).Length / 1MB, 1)
Write-Host "Built dist\DiskBurst-Setup.exe ($size MB)"
