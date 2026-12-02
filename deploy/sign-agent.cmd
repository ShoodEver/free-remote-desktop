@echo off
rem AvantRD - signs the published agent (Main\publish\agent\Agent.Windows.exe) with SHA-256.
rem Plug in the EV token first. Windows asks for the token password.
setlocal
rem Your code signing certificate name (Subject), as signtool /n expects.
set "CERT_NAME=SOFTGATEWAY"
set "EXE=%~dp0..\publish\agent\Agent.Windows.exe"
if not exist "%EXE%" (
    echo Not found: %EXE%
    echo Publish Agent.Windows with the WinX64 profile first.
    pause
    exit /b 1
)

rem Newest x64 signtool.exe from the Windows SDK
set "SIGNTOOL="
for /f "delims=" %%F in ('dir /b /s /o:n "%ProgramFiles(x86)%\Windows Kits\10\bin\signtool.exe" 2^>nul ^| findstr /i "\\x64\\signtool.exe"') do set "SIGNTOOL=%%F"
if not defined SIGNTOOL (
    echo signtool.exe not found. Install the Windows SDK - Visual Studio Installer, Individual components, Windows 11 SDK.
    pause
    exit /b 1
)
echo Using: %SIGNTOOL%
echo.

"%SIGNTOOL%" sign /n "%CERT_NAME%" /fd sha256 /tr http://timestamp.digicert.com /td sha256 "%EXE%"
if errorlevel 1 (
    echo.
    echo SIGNING FAILED
    pause
    exit /b 1
)

echo.
"%SIGNTOOL%" verify /pa "%EXE%"
echo.
pause
