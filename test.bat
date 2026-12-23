@echo off
rem Builds src + tests with the C# compiler that ships with Windows and runs the judgement tests. No network needed.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
set "OUT=%TEMP%\PingWatch-tests.exe"
"%CSC%" /nologo /target:exe /platform:anycpu /codepage:65001 /main:PingWatch.Tests /out:"%OUT%" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll /recurse:"%~dp0src\*.cs" /recurse:"%~dp0tests\*.cs"
if errorlevel 1 exit /b 1
"%OUT%"
set "RESULT=%ERRORLEVEL%"
del "%OUT%" >nul 2>&1
exit /b %RESULT%
