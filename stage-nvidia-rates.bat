@echo off
setlocal
cd /d "%~dp0"
echo ======================================================================
echo  Staging Refresh Rates for NVIDIA Laptop GPU
echo ======================================================================
echo.

taskkill /f /im "PHN16S-71-98RF Refresh Rate Enabler.exe" 2>nul
if exist "dist\PHN16S-71-98RF Refresh Rate Enabler.exe" (
    copy /y "dist\PHN16S-71-98RF Refresh Rate Enabler.exe" ".\PHN16S-71-98RF Refresh Rate Enabler.exe" >nul 2>&1
    set "EXE_PATH=.\dist\PHN16S-71-98RF Refresh Rate Enabler.exe"
) else (
    set "EXE_PATH=.\PHN16S-71-98RF Refresh Rate Enabler.exe"
)

"%EXE_PATH%" --stage --force --restart
if %ERRORLEVEL% EQU 0 (
    echo.
    echo ======================================================================
    echo  [SUCCESS] Refresh rates successfully staged and driver reloaded!
    echo  Check Windows Settings ^> System ^> Display ^> Advanced display.
    echo ======================================================================
) else (
    echo.
    echo ======================================================================
    echo  [ERROR] Staging failed or administrator approval was declined.
    echo ======================================================================
)
echo.
pause
