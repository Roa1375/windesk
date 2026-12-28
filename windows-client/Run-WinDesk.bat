@echo off
rem Fallback if WinDesk.exe is blocked: compile and run with Windows' own
rem .NET compiler through PowerShell. No compiler install needed.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -Path '%~dp0WinDesk.cs' -ReferencedAssemblies System.Windows.Forms,System.Drawing -CompilerOptions '/unsafe /target:winexe' -OutputAssembly '%~dp0WinDesk.exe'; Start-Process '%~dp0WinDesk.exe'"
