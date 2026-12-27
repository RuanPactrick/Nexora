# Compila o Nexora com o compilador que já vem no Windows. Use -Testes para rodar os testes também.
param([switch]$Testes)
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$src = Join-Path $PSScriptRoot 'src'
$ico = Join-Path $src 'nexora.ico'
if (-not (Test-Path $ico)) {
    Add-Type -AssemblyName System.Drawing
    $pngs = foreach ($s in 16, 20, 24, 32, 48, 256) {
        $b = New-Object Drawing.Bitmap $s, $s
        $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $g.ScaleTransform($s / 32, $s / 32)
        $deep = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(109, 40, 217))
        $lilac = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(178, 124, 255))
        $g.FillRectangle($deep, 1, 6, 13, 15); $g.FillRectangle($lilac, 18, 6, 13, 15)
        $g.FillRectangle($deep, 4, 23, 7, 3); $g.FillRectangle($lilac, 21, 23, 7, 3)
        $pen = New-Object Drawing.Pen ([Drawing.Color]::White), 3
        $g.DrawLine($pen, 8, 13.5, 24, 13.5)
        $m = New-Object IO.MemoryStream; $b.Save($m, 'Png'); , @($s, $m.ToArray())
    }
    $o = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $o
    $w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$pngs.Count)
    $off = 6 + 16 * $pngs.Count
    foreach ($p in $pngs) {
        $d = [byte]($p[0] -band 255); $w.Write($d); $w.Write($d); $w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]32)
        $w.Write([int]$p[1].Length); $w.Write([int]$off); $off += $p[1].Length
    }
    foreach ($p in $pngs) { $w.Write([byte[]]$p[1]) }
    [IO.File]::WriteAllBytes($ico, $o.ToArray())
}
$refs = 'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Security.dll', 'System.Web.Extensions.dll', 'System.Xaml.dll',
    'WPF\PresentationFramework.dll', 'WPF\PresentationCore.dll', 'WPF\WindowsBase.dll' | ForEach-Object { "/r:$fw\$_" }
$core = Get-ChildItem $src -Filter *.cs | Where-Object Name -ne 'App.cs' | ForEach-Object FullName
$common = @('/nologo', '/optimize+', '/codepage:65001', '/warn:3') + $refs
& "$fw\csc.exe" @common /target:winexe "/out:$PSScriptRoot\Nexora.exe" "/win32icon:$ico" "/win32manifest:$src\app.manifest" `
    "/resource:$ico,nexora.ico" "/resource:$src\MainWindow.xaml,MainWindow.xaml" @core "$src\App.cs"
if ($LASTEXITCODE) { exit 1 }
'Nexora.exe pronto.'
if ($Testes) {
    & "$fw\csc.exe" @common /target:exe "/out:$PSScriptRoot\tests\Testes.exe" @core "$PSScriptRoot\tests\Tests.cs"
    if ($LASTEXITCODE) { exit 1 }
    # Grupos independentes (portas e pastas próprias), rodando ao mesmo tempo.
    $run = foreach ($g in 'logica', 'rede', 'arquivos', 'roteadores', 'mudanca', 'clipboard') {
        $p = Start-Process "$PSScriptRoot\tests\Testes.exe" $g -PassThru -NoNewWindow
        $null = $p.Handle; $p
    }
    $run | Wait-Process
    if ($run | Where-Object ExitCode -ne 0) { exit 1 }
}
