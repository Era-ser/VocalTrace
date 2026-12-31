@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo Install .NET Framework 4.8 for x64 Windows.
  popd
  exit /b 1
)
if not exist "NAudio.dll" goto missing_deps
if not exist "NVorbis.dll" goto missing_deps
rem Compile before replacing the working copy. Leave any existing backup alone.
set "stage=build-%RANDOM%-%RANDOM%"
mkdir "%stage%" || goto fail
"%CSC%" /nologo /codepage:65001 /platform:x64 /optimize+ /target:winexe /win32manifest:src\app.manifest /win32icon:src\VocalTrace.ico /out:"%stage%\VocalTrace.exe" /r:NAudio.dll /r:NVorbis.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll /r:System.IO.Compression.dll src\*.cs
if errorlevel 1 (
  rmdir "%stage%" 2>nul
  goto fail
)
move /y "%stage%\VocalTrace.exe" "VocalTrace.exe" >nul
if errorlevel 1 (
  echo Close VocalTrace and run build.cmd again. Compiled copy in %stage%.
  goto fail
)
rmdir "%stage%"
popd
exit /b 0
:missing_deps
echo Missing NAudio.dll or NVorbis.dll. Run: powershell -ExecutionPolicy Bypass -File tools\setup_deps.ps1
:fail
popd
exit /b 1
