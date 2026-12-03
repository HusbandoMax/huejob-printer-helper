@echo off
rem Builds the HueJob printer helper with the C# compiler that comes with Windows
rem (part of the .NET Framework 4 that Windows 10 and 11 already have).
rem
rem   build.cmd          bin\HueJobPrinterHelper.exe: watches the printers, checks the
rem                      AMS, sounds the alarm, and pauses before the first layer and
rem                      resumes when the spools are confirmed.
rem   build.cmd listen   the same, but it never pauses or resumes a printer.
setlocal
set DEFINE=/define:PRINTER_CONTROL
if /i "%~1"=="listen" set DEFINE=
if not exist "%~dp0bin" mkdir "%~dp0bin"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /win32icon:"%~dp0huejob.ico" %DEFINE% ^
  /out:"%~dp0bin\HueJobPrinterHelper.exe" ^
  /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll ^
  /reference:System.Security.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll ^
  /lib:"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF" /reference:PresentationCore.dll /reference:WindowsBase.dll ^
  /resource:"%~dp0sounds.json",sounds.json /resource:"%~dp0colours.json",colours.json ^
  "%~dp0HueJobPrinterHelper.cs"
exit /b %ERRORLEVEL%
