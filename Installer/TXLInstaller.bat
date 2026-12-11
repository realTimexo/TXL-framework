@echo off
setlocal EnableExtensions EnableDelayedExpansion
title TXL Setup - Terse eXtensible Language Installer

:: Switch to UTF-8 for crisp box-drawing & block ASCII art
for /f "tokens=2 delims=:." %%A in ('chcp') do set "ORIG_CP=%%A"
chcp 65001 >nul 2>&1

:: Initialize ANSI Escape Character
set "ESC="
for /f %%A in ('echo prompt $E ^| cmd') do set "ESC=%%A"

:: Official TXL Website Color Palette (from website/assets/site.css)
set "RESET=%ESC%[0m"
set "BOLD=%ESC%[1m"
set "BG_INK=%ESC%[48;2;7;17;31m"
set "BLUE=%ESC%[38;2;67;183;238m"
set "BLUE_DARK=%ESC%[38;2;29;141;197m"
set "LIME=%ESC%[38;2;192;232;121m"
set "WARM=%ESC%[38;2;242;180;107m"
set "PAPER=%ESC%[38;2;241;244;246m"
set "MUTED=%ESC%[38;2;167;182;200m"
set "LINE=%ESC%[38;2;52;73;99m"
set "ERR=%ESC%[38;2;248;113;113m"

:: Apply Deep Ink background (#07111f) across the console
echo %BG_INK%%PAPER%
cls

:: Configuration
set "REPO_URL=https://raw.githubusercontent.com/realTimexo/TXL-framework/main/Installer/install.ps1"
set "DOTNET_SCRIPT_URL=https://dot.net/v1/dotnet-install.ps1"
set "INSTALLER_SCRIPT=%TEMP%\install-txl-%RANDOM%.ps1"
set "DOTNET_SCRIPT=%TEMP%\dotnet-install-txl.ps1"
set "DOTNET_DIR=%USERPROFILE%\.dotnet"
set "TOOLS_DIR=%USERPROFILE%\.dotnet\tools"

:: Header Banner (TXL Brand Identity)
echo.
echo   %BLUE%%BOLD%████████╗██╗  ██╗██╗     %RESET%%BG_INK%   %PAPER%%BOLD%TXL · Terse eXtensible Language%RESET%%BG_INK%
echo   %BLUE%%BOLD%╚══██╔══╝╚██╗██╔╝██║     %RESET%%BG_INK%   %MUTED%Native Windows Desktop Compiler ^& CLI%RESET%%BG_INK%
echo   %BLUE_DARK%%BOLD%   ██║    ╚███╔╝ ██║     %RESET%%BG_INK%   %LINE%──────────────────────────────────────────────%RESET%%BG_INK%
echo   %BLUE_DARK%%BOLD%   ██║    ██╔██╗ ██║     %RESET%%BG_INK%   %BLUE%Website :%RESET%%BG_INK% %PAPER%https://txl.wuaze.com%RESET%%BG_INK%
echo   %BLUE%%BOLD%   ██║   ██╔╝ ██╗███████╗%RESET%%BG_INK%   %BLUE%GitHub  :%RESET%%BG_INK% %PAPER%github.com/realTimexo/TXL-framework%RESET%%BG_INK%
echo   %BLUE%%BOLD%   ╚═╝   ╚═╝  ╚═╝╚══════╝%RESET%%BG_INK%
echo.
echo   %LINE%============================================================================%RESET%%BG_INK%
echo.

:: Step 1: System & Environment Check
echo   %BLUE%%BOLD%[1/4]%RESET%%BG_INK% %PAPER%%BOLD%Checking system environment...%RESET%%BG_INK%

where powershell >nul 2>&1
if %ERRORLEVEL% neq 0 (
    echo         %ERR%[ERROR]%RESET%%BG_INK% %PAPER%PowerShell was not found on this system.%RESET%%BG_INK%
    goto :FAIL
)

echo         %MUTED%-^> User Profile  :%RESET%%BG_INK% %PAPER%%USERNAME%%RESET%%BG_INK%
echo         %MUTED%-^> Install Scope :%RESET%%BG_INK% %PAPER%Per-User (%TOOLS_DIR%)%RESET%%BG_INK%
echo         %MUTED%-^> Admin Rights  :%RESET%%BG_INK% %LIME%Not Required%RESET%%BG_INK%
echo.

:: Step 2: Verify or Pre-Install .NET 9 SDK (Bypasses PowerShell 5.1 HttpClient bug)
echo   %BLUE%%BOLD%[2/4]%RESET%%BG_INK% %PAPER%%BOLD%Verifying .NET 9 SDK prerequisite...%RESET%%BG_INK%

set "PATH=%DOTNET_DIR%;%TOOLS_DIR%;%PATH%"
set "HAS_NET9=0"

where dotnet >nul 2>&1
if %ERRORLEVEL% equ 0 (
    for /f "tokens=1" %%S in ('dotnet --list-sdks 2^>nul ^| findstr /B "9."') do (
        set "HAS_NET9=1"
    )
)

if "!HAS_NET9!"=="1" (
    echo         %LIME%[OK]%RESET%%BG_INK% %PAPER%.NET 9 SDK is already installed.%RESET%%BG_INK%
) else (
    echo         %WARM%[INFO]%RESET%%BG_INK% %PAPER%.NET 9 SDK not found. Installing per-user SDK...%RESET%%BG_INK%
    powershell -NoProfile -ExecutionPolicy Bypass -Command ^
        "$ProgressPreference = 'SilentlyContinue'; [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; " ^
        "$code = (Invoke-WebRequest -Uri '%DOTNET_SCRIPT_URL%' -UseBasicParsing).Content; " ^
        "$code = $code -replace '\$Task\.GetAwaiter\(\)\.GetResult\(\)', '($Task.Result)'; " ^
        "Set-Content -Path '%DOTNET_SCRIPT%' -Value $code -Encoding UTF8; " ^
        "& '%DOTNET_SCRIPT%' -Channel '9.0' -InstallDir '%DOTNET_DIR%' -Architecture 'x64' -NoPath"

    if %ERRORLEVEL% neq 0 (
        echo         %WARM%[WARN]%RESET%%BG_INK% %MUTED%Direct script failed, trying winget fallback...%RESET%%BG_INK%
        winget install Microsoft.DotNet.SDK.9 --silent --accept-package-agreements --accept-source-agreements >nul 2>&1
    )

    set "PATH=%DOTNET_DIR%;%ProgramFiles%\dotnet;%PATH%"
    for /f "tokens=1" %%S in ('dotnet --list-sdks 2^>nul ^| findstr /B "9."') do (
        set "HAS_NET9=1"
    )

    if "!HAS_NET9!"=="0" (
        echo         %ERR%[ERROR]%RESET%%BG_INK% %PAPER%Could not install .NET 9 SDK automatically.%RESET%%BG_INK%
        echo         %MUTED%Please install it manually from: https://dotnet.microsoft.com/download/dotnet/9.0%RESET%%BG_INK%
        goto :FAIL
    )
    echo         %LIME%[OK]%RESET%%BG_INK% %PAPER%.NET 9 SDK installed successfully.%RESET%%BG_INK%
)
echo.

:: Step 3: Download Official TXL Installer
echo   %BLUE%%BOLD%[3/4]%RESET%%BG_INK% %PAPER%%BOLD%Fetching TXL installer from GitHub...%RESET%%BG_INK%
echo         %MUTED%-^> Source:%RESET%%BG_INK% %BLUE%%REPO_URL%%RESET%%BG_INK%

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
    "$ProgressPreference = 'SilentlyContinue'; [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; " ^
    "Invoke-WebRequest -Uri '%REPO_URL%' -OutFile '%INSTALLER_SCRIPT%' -UseBasicParsing"

if not exist "%INSTALLER_SCRIPT%" (
    echo         %ERR%[ERROR]%RESET%%BG_INK% %PAPER%Failed to download install.ps1. Check your connection.%RESET%%BG_INK%
    goto :FAIL
)
echo         %LIME%[OK]%RESET%%BG_INK% %PAPER%Installer downloaded successfully.%RESET%%BG_INK%
echo.

:: Step 4: Execute TXL Compiler Setup
echo   %BLUE%%BOLD%[4/4]%RESET%%BG_INK% %PAPER%%BOLD%Installing TXL compiler ^& global CLI tool...%RESET%%BG_INK%
echo   %LINE%----------------------------------------------------------------------------%RESET%%BG_INK%
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%INSTALLER_SCRIPT%"
set "PS_EXIT=%ERRORLEVEL%"

echo.
echo   %LINE%----------------------------------------------------------------------------%RESET%%BG_INK%

if %PS_EXIT% neq 0 (
    echo         %ERR%[ERROR]%RESET%%BG_INK% %PAPER%TXL installation failed with exit code %PS_EXIT%.%RESET%%BG_INK%
    goto :FAIL
)

:: Cleanup & Verification
if exist "%INSTALLER_SCRIPT%" del /f /q "%INSTALLER_SCRIPT%" >nul 2>&1
if exist "%DOTNET_SCRIPT%" del /f /q "%DOTNET_SCRIPT%" >nul 2>&1

set "PATH=%DOTNET_DIR%;%TOOLS_DIR%;%PATH%"
where txl >nul 2>&1
if %ERRORLEVEL% equ 0 (
    for /f "delims=" %%V in ('txl --version 2^>nul') do set "TXL_VER=%%V"
    echo         %LIME%[OK]%RESET%%BG_INK% %PAPER%Active CLI verified:%RESET%%BG_INK% %LIME%%BOLD%!TXL_VER!%RESET%%BG_INK%
) else (
    echo         %WARM%[NOTE]%RESET%%BG_INK% %PAPER%Open a new terminal window so Windows reloads your User PATH.%RESET%%BG_INK%
)

echo.
echo   %LINE%============================================================================%RESET%%BG_INK%
echo   %LIME%%BOLD%  INSTALLATION COMPLETE%RESET%%BG_INK%
echo   %LINE%============================================================================%RESET%%BG_INK%
echo.
echo   %PAPER%%BOLD%Quick Start Commands%RESET%%BG_INK% %MUTED%(run inside any TXL project folder):%RESET%%BG_INK%
echo     %BLUE%txl --version%RESET%%BG_INK%   %MUTED%Check installed compiler version%RESET%%BG_INK%
echo     %BLUE%txl --check%RESET%%BG_INK%     %MUTED%Validate info.json and .txl source syntax%RESET%%BG_INK%
echo     %BLUE%txl --preview%RESET%%BG_INK%   %MUTED%Launch live native WPF window preview%RESET%%BG_INK%
echo     %BLUE%txl --build%RESET%%BG_INK%     %MUTED%Compile standalone Windows .exe into dist\%RESET%%BG_INK%
echo     %BLUE%txl --update%RESET%%BG_INK%    %MUTED%Self-update TXL CLI to the latest GitHub release%RESET%%BG_INK%
echo.
goto :END

:FAIL
if exist "%INSTALLER_SCRIPT%" del /f /q "%INSTALLER_SCRIPT%" >nul 2>&1
if exist "%DOTNET_SCRIPT%" del /f /q "%DOTNET_SCRIPT%" >nul 2>&1
echo.
echo   %LINE%============================================================================%RESET%%BG_INK%
echo   %ERR%%BOLD%  INSTALLATION ABORTED%RESET%%BG_INK%
echo   %LINE%============================================================================%RESET%%BG_INK%
echo   %MUTED%Check the error log above or download manually at:%RESET%%BG_INK%
echo   %BLUE%https://github.com/realTimexo/TXL-framework/releases%RESET%%BG_INK%
echo.

:END
echo   %MUTED%Press any key to close this window...%RESET%%BG_INK%
pause >nul
echo %RESET%
if defined ORIG_CP chcp %ORIG_CP% >nul 2>&1
endlocal
