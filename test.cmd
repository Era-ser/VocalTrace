@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "opts=/nologo /codepage:65001 /platform:x64 /optimize+ /target:exe /r:NAudio.dll /r:NVorbis.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll /r:System.IO.Compression.dll"
"%CSC%" %opts% /main:VocalTrace.AnalysisTests /out:AnalysisTests.exe src\*.cs tests\*.cs
if errorlevel 1 goto fail
if /i "%~1"=="--live" (
  AnalysisTests.exe --live
  if errorlevel 1 goto fail
  goto success
)
AnalysisTests.exe tests\audio_example.mp3 --long
if errorlevel 1 goto fail
if /i "%~1"=="--analysis" goto success
call build.cmd
if errorlevel 1 goto fail
"%CSC%" %opts% /out:StudioTests.exe tests\StudioTests.cs
if errorlevel 1 goto fail
StudioTests.exe tests\audio_example.mp3
if errorlevel 1 goto fail
:success
popd
exit /b 0
:fail
popd
exit /b 1
