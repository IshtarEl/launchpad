@echo off
setlocal
set ROOT=%~dp0..
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
set CSC=%FW%\csc.exe
if not exist "%ROOT%\dist" mkdir "%ROOT%\dist"
if not exist "%ROOT%\build\Launchpad.exe" (
  call "%ROOT%\tools\build.cmd" || exit /b 1
)

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /out:"%ROOT%\dist\LaunchpadSetup.exe" ^
  /win32manifest:"%ROOT%\build\app.manifest" ^
  /win32icon:"%ROOT%\assets\app.ico" ^
  /resource:"%ROOT%\build\Launchpad.exe",payload.exe ^
  /resource:"%ROOT%\README.md",readme.md ^
  /resource:"%ROOT%\assets\app.ico",app.ico ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  "%ROOT%\installer\Setup.cs"
if errorlevel 1 (echo SETUP BUILD FAILED & exit /b 1)
echo Built %ROOT%\dist\LaunchpadSetup.exe
endlocal
