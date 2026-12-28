@echo off
setlocal

set SRC=%~dp0proxychain.cs
set OUT=%~dp0proxychain.exe
set CSC=
for %%D in (Framework64 Framework) do (
    for /f "delims=" %%F in ('dir /b /o-n "%SystemRoot%\Microsoft.NET\%%D\v4.0.*" 2^>nul') do (
        if exist "%SystemRoot%\Microsoft.NET\%%D\%%F\csc.exe" (
            if not defined CSC set "CSC=%SystemRoot%\Microsoft.NET\%%D\%%F\csc.exe"
        )
    )
)

if not defined CSC (
    echo [!] Could not find the in-box C# compiler ^(csc.exe^) under
    echo     %SystemRoot%\Microsoft.NET\ - is the .NET Framework 4.x present?
    echo     ^(It ships with Windows 10/11; try "Turn Windows features on or off".^)
    pause
    exit /b 1
)

echo [*] compiler : %CSC%
echo [*] source   : %SRC%
echo [*] output   : %OUT%
echo.

"%CSC%" /nologo /optimize+ /platform:anycpu /target:exe /out:"%OUT%" "%SRC%"
if errorlevel 1 (
    echo.
    echo [!] Build failed.
    pause
    exit /b 1
)

echo.
echo [+] Built proxychain.exe
echo     Run it with:  proxychain.exe both
pause
endlocal
