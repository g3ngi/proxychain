@echo off
setlocal
cd /d "%~dp0"

where go >nul 2>&1
if errorlevel 1 (
    echo [!] Go was not found. Install it from https://go.dev/dl/ and try again.
    pause
    exit /b 1
)

set CGO_ENABLED=0
set GOOS=windows
go build -trimpath -ldflags "-s -w" -o proxychain.exe proxychain.go
if errorlevel 1 goto failed
echo [+] Built proxychain.exe (Windows)

set GOOS=linux
go build -trimpath -ldflags "-s -w" -o proxychain proxychain.go
if errorlevel 1 goto failed
echo [+] Built proxychain (Linux)

echo.
echo     Run it with:  proxychain.exe both
pause
exit /b 0

:failed
echo [!] Build failed.
pause
exit /b 1
