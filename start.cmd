@echo off
"%~dp0MihomoProxyManager.exe" --project-root "%~dp0." %*
exit /b %errorlevel%