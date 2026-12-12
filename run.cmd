@echo off
setlocal

:: Prefer modern PowerShell 7+ (pwsh) if available, otherwise fall back to Windows PowerShell 5.1
where /q pwsh
if %ERRORLEVEL% equ 0 (
    set "PS_EXE=pwsh"
) else (
    set "PS_EXE=powershell"
)

%PS_EXE% -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" %*
exit /b %ERRORLEVEL%