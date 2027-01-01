@echo off
setlocal
set ROOT=%~dp0..
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
set CSC=%FW%\csc.exe
set WINMD=%WINDIR%\System32\WinMetadata
set OUT=%ROOT%\build\Launchpad.exe
if not exist "%ROOT%\build" mkdir "%ROOT%\build"

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /out:"%OUT%" ^
  /win32manifest:"%ROOT%\build\app.manifest" ^
  /win32icon:"%ROOT%\assets\app.ico" ^
  /resource:"%ROOT%\assets\bg-default.jpg",bg-default.jpg ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /lib:"%FW%" /r:System.Runtime.dll ^
  /r:"%WINMD%\Windows.Foundation.winmd" ^
  /r:"%WINMD%\Windows.Media.winmd" ^
  /r:"%WINMD%\Windows.Storage.winmd" ^
  "%ROOT%\src\Native.cs" "%ROOT%\src\Settings.cs" "%ROOT%\src\Ui.cs" "%ROOT%\src\AppLibrary.cs" ^
  "%ROOT%\src\Media.cs" "%ROOT%\src\Weather.cs" "%ROOT%\src\Lyrics.cs" "%ROOT%\src\LiveBackdrop.cs" ^
  "%ROOT%\src\NowPlayingLayer.cs" "%ROOT%\src\LaunchpadForm.cs" "%ROOT%\src\WallpaperAudio.cs" ^
  "%ROOT%\src\Program.cs"
if errorlevel 1 (echo BUILD FAILED & exit /b 1)
echo Built %OUT%
endlocal
