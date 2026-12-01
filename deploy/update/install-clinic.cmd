@echo off
rem First install of ClinicHub with PostgreSQL on this computer (database, server, site, nightly backup).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-clinic.ps1"
