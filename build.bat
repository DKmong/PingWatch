@echo off
rem Builds dist\PingWatch.exe with the C# compiler that ships with Windows (.NET Framework 4.x). No install needed.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%~dp0dist" mkdir "%~dp0dist"
rem anycpu: 64-bit Windows runs it as 64-bit, which the per-program network tracking (src\NetUsage.cs) needs.
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /out:"%~dp0dist\PingWatch.exe" /win32icon:"%~dp0src\app.ico" /win32manifest:"%~dp0src\app.manifest" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll /recurse:"%~dp0src\*.cs"
exit /b %ERRORLEVEL%
