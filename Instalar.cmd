@echo off
rem Monta o Nexora neste PC, a partir do codigo aberto, com o compilador C# que ja vem no Windows.
rem Nao baixa nada, nao pede administrador e nao mexe no antivirus.
setlocal
title Instalar o Nexora
cd /d "%~dp0"
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "DEST=%LOCALAPPDATA%\Programs\Nexora"
if not "%~1"=="" set "DEST=%~1"

if not exist "src\App.cs" (
  echo Extraia o arquivo ZIP inteiro antes de abrir o instalador:
  echo botao direito no ZIP, "Extrair tudo", e abra o Instalar.cmd da pasta nova.
  goto erro
)
if not exist "%FW%\csc.exe" (
  echo Nao encontrei o .NET Framework 4.8 neste Windows.
  goto erro
)
if not exist "%DEST%" mkdir "%DEST%"

echo Montando o Nexora...
"%FW%\csc.exe" /nologo /optimize+ /codepage:65001 /target:winexe "/out:%DEST%\Nexora.montado.exe" ^
  "/lib:%FW%,%FW%\WPF" /r:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Security.dll,System.Web.Extensions.dll,System.Xaml.dll,PresentationFramework.dll,PresentationCore.dll,WindowsBase.dll ^
  /win32icon:src\nexora.ico /win32manifest:src\app.manifest /resource:src\nexora.ico,nexora.ico /resource:src\MainWindow.xaml,MainWindow.xaml src\*.cs
if errorlevel 1 goto erro
if not exist "%DEST%\Nexora.montado.exe" (
  echo O arquivo sumiu logo depois de montado. O antivirus deve ter bloqueado.
  goto erro
)

:trocar
move /y "%DEST%\Nexora.montado.exe" "%DEST%\Nexora.exe" >nul 2>&1
if not errorlevel 1 goto pronto
if not exist "%DEST%\Nexora.montado.exe" (
  echo O antivirus deve ter bloqueado o arquivo.
  goto erro
)
if not "%~1"=="" goto erro
echo.
echo O Nexora esta aberto. Feche-o: botao direito no icone perto do relogio, Sair.
pause
goto trocar

:pronto
echo Pronto: %DEST%\Nexora.exe
if not "%~1"=="" exit /b 0
rem Atalho no menu Iniciar.
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs')+'\Nexora.lnk'); $s.TargetPath=$env:DEST+'\Nexora.exe'; $s.Save()"
start "" "%DEST%\Nexora.exe"
if errorlevel 1 goto erro
echo O Nexora foi aberto e esta no menu Iniciar.
pause
exit /b 0

:erro
echo.
echo A instalacao nao terminou.
if "%~1"=="" pause
exit /b 1
