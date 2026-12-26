# Builds dist\PCBooster.exe with the C# compiler that ships with Windows (no SDK needed).
# Usage:  powershell -ExecutionPolicy RemoteSigned -File windows\build.ps1 [-Test]
# This file is kept ASCII-only so Windows PowerShell 5.1 reads it correctly without a BOM.
param([switch]$Test)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path $here -Parent
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fx 'csc.exe'
if (-not (Test-Path $csc)) { throw 'C# compiler not found. .NET Framework 4.8 (built into Windows 10/11) is required.' }

$version = (Get-Content (Join-Path $root 'VERSION') -TotalCount 1).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "VERSION must look like 1.2.3, found: $version" }

$obj = Join-Path $here 'obj'
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $obj, $dist | Out-Null

# Icon: drawn here so that no binary asset has to be maintained by hand.
$icon = Join-Path $obj 'app.ico'
Add-Type -AssemblyName System.Drawing
$images = foreach ($size in 16, 24, 32, 48, 64, 256) {
    $bmp = New-Object Drawing.Bitmap $size, $size
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $s = $size / 64.0
    $r = 14 * $s; $w = 63 * $s
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90); $path.AddArc($w - $r * 2, 0, $r * 2, $r * 2, 270, 90)
    $path.AddArc($w - $r * 2, $w - $r * 2, $r * 2, $r * 2, 0, 90); $path.AddArc(0, $w - $r * 2, $r * 2, $r * 2, 90, 90)
    $path.CloseFigure()
    $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(27, 36, 48))), $path)
    $track = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(84, 104, 128)), (7 * $s)
    $gauge = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(74, 158, 255)), (7 * $s)
    $needle = New-Object Drawing.Pen ([Drawing.Color]::White), (5 * $s)
    foreach ($p in $track, $gauge, $needle) { $p.StartCap = 'Round'; $p.EndCap = 'Round' }
    $g.DrawArc($track, 13 * $s, 15 * $s, 38 * $s, 38 * $s, 150, 240)
    $g.DrawArc($gauge, 13 * $s, 15 * $s, 38 * $s, 38 * $s, 150, 170)
    $g.DrawLine($needle, 32 * $s, 34 * $s, 42 * $s, 24 * $s)
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    [pscustomobject]@{ Size = $size; Data = $ms.ToArray() }
}
$out = New-Object IO.BinaryWriter ([IO.File]::Create($icon))
$out.Write([uint16]0); $out.Write([uint16]1); $out.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($i in $images) {
    $b = [byte]($i.Size % 256)
    $out.Write($b); $out.Write($b); $out.Write([byte]0); $out.Write([byte]0)
    $out.Write([uint16]1); $out.Write([uint16]32); $out.Write([uint32]$i.Data.Length); $out.Write([uint32]$offset)
    $offset += $i.Data.Length
}
foreach ($i in $images) { $out.Write([byte[]]$i.Data) }
$out.Close()

$info = Join-Path $obj 'AssemblyInfo.cs'
@"
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
[assembly: AssemblyTitle("PCBooster")]
[assembly: AssemblyProduct("PCBooster")]
[assembly: AssemblyVersion("$version.0")]
[assembly: AssemblyFileVersion("$version.0")]
[assembly: AssemblyInformationalVersion("$version")]
[assembly: TargetFramework(".NETFramework,Version=v4.7.2")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
"@ | Set-Content $info -Encoding UTF8

# The manifest carries the version too, so it is filled in here instead of being edited by hand.
$manifest = Join-Path $obj 'app.manifest'
$text = [IO.File]::ReadAllText((Join-Path $here 'src\app.manifest'))
if (-not $text.Contains('version="0.0.0.0"')) { throw 'app.manifest must contain version="0.0.0.0" as the placeholder.' }
[IO.File]::WriteAllText($manifest, $text.Replace('version="0.0.0.0"', "version=`"$version.0`""))

$refs = 'WPF\PresentationFramework.dll', 'WPF\PresentationCore.dll', 'WPF\WindowsBase.dll', 'System.Xaml.dll',
        'System.Management.dll', 'System.Web.Extensions.dll', 'System.Windows.Forms.dll' | ForEach-Object { '/r:' + (Join-Path $fx $_) }
$src = Join-Path $here 'src'
$common = @('/nologo', '/codepage:65001', '/platform:x64', '/optimize+', '/warnaserror+', '/utf8output',
    "/win32icon:$icon", "/win32manifest:$manifest", "/resource:$src\MainWindow.xaml,MainWindow.xaml",
    "/resource:$src\ConfirmDialog.xaml,ConfirmDialog.xaml", "/resource:$src\Theme.xaml,Theme.xaml", "/resource:$icon,app.ico") + $refs

# Starts the compiler without waiting, so that the program and its tests can be compiled at the same time.
function Start-Compile([string]$name, [string[]]$options) {
    $log = Join-Path $obj "$name.txt"
    $quoted = $common + $options | ForEach-Object { '"' + $_ + '"' }
    $p = Start-Process $csc -ArgumentList $quoted -NoNewWindow -PassThru -RedirectStandardOutput $log
    $null = $p.Handle   # keeps ExitCode available after the process ends
    [pscustomobject]@{ Process = $p; Log = $log }
}
function Wait-Compile($job, [string]$failure) {
    $job.Process.WaitForExit()
    Get-Content $job.Log -Encoding UTF8
    if ($job.Process.ExitCode -ne 0) { throw $failure }
}

$exe = Join-Path $dist 'PCBooster.exe'
$testExe = Join-Path $obj 'PCBooster.Tests.exe'
$main = Start-Compile 'build' @('/target:winexe', "/out:$exe", "$src\*.cs", $info)
if ($Test) { $tests = Start-Compile 'build-tests' @('/target:exe', '/main:PCBooster.Tests', "/out:$testExe", "$src\*.cs", "$here\tests\*.cs", $info) }
Wait-Compile $main 'Build failed.'
"Built $exe ($([math]::Round((Get-Item $exe).Length / 1KB)) KB, version $version)"

if ($Test) {
    Wait-Compile $tests 'Test build failed.'
    # Short path on purpose: deep folders would hit the 260-character limit. The parts are independent and run at the
    # same time, except "reads": it compares CPU totals, which the load of the other parts would distort, so it goes last.
    $work = Join-Path ([IO.Path]::GetTempPath()) 'PCBoosterTest'
    New-Item -ItemType Directory -Force $work | Out-Null
    $runs = @()
    foreach ($part in 'core', 'ui', 'look', 'small', 'reads') {
        if ($part -eq 'reads') { $runs | ForEach-Object { $_.Process.WaitForExit() } }
        $p = Start-Process $testExe -ArgumentList "`"$work`" $part" -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $work "$part.txt")
        $null = $p.Handle   # keeps ExitCode available after the process ends
        $runs += [pscustomobject]@{ Part = $part; Process = $p }
    }
    $p.WaitForExit()
    $runs | ForEach-Object {
        "== $($_.Part) ($([math]::Round(($_.Process.ExitTime - $_.Process.StartTime).TotalSeconds, 1)) s)"
        Get-Content (Join-Path $work "$($_.Part).txt") -Encoding UTF8
    }
    "Screenshots: $work\ui, $work\look, $work\small"
    if ($runs | Where-Object { $_.Process.ExitCode -ne 0 }) { throw 'Tests failed.' }
}
