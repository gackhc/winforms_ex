@echo off
setlocal
cd /d "%~dp0"
if not exist bin\Release mkdir bin\Release
"%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /codepage:65001 /optimize+ /warnaserror+ /target:exe /out:bin\Release\exSimulator.exe Program.cs Protocol.cs Device.cs Simulation.cs VirtualPorts.cs
exit /b %errorlevel%
