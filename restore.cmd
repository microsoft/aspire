@ECHO OFF
SETLOCAL
PowerShell -NoProfile -NoLogo -ExecutionPolicy ByPass -Command "$ErrorActionPreference = 'Stop'; [System.Threading.Thread]::CurrentThread.CurrentCulture = ''; [System.Threading.Thread]::CurrentThread.CurrentUICulture = ''; & '%~dp0\eng\build.ps1' -restore %*; exit $LASTEXITCODE"
