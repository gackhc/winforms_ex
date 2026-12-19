@echo off
setlocal
cd /d "%~dp0"
if not exist bin\Release\exSimulator.exe call build.cmd
if not exist bin\Release\exSimulator.exe exit /b 1
bin\Release\exSimulator.exe
if errorlevel 1 pause
