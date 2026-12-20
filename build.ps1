# Builds W4Volume.exe with the .NET Framework compiler that ships with Windows (no SDK needed).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$wm = 'C:\Windows\System32\WinMetadata'
if (-not (Test-Path .\W4Volume.ico)) { & .\make-icon.ps1 }
& "$fw\csc.exe" /nologo /platform:x64 /optimize /target:winexe /out:W4Volume.exe `
    /win32icon:W4Volume.ico /resource:W4Volume.ico,W4Volume.ico `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
    /r:"$wm\Windows.Media.winmd" /r:"$wm\Windows.Foundation.winmd" /r:"$wm\Windows.Storage.winmd" `
    /r:"$fw\System.Runtime.dll" `
    W4Volume.cs
if ($LASTEXITCODE -ne 0) { throw "build failed" }
"built W4Volume.exe"
