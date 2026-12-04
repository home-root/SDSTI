@echo off
setlocal EnableExtensions EnableDelayedExpansion
title Stellar Drive Server Thread Integration 1.9.2

echo.
echo  =====================================================
echo    Stellar Drive Server Thread Integration 1.9.2
echo  =====================================================
echo.
set "STELLARDRIVE_DIR=%~1"
if not defined STELLARDRIVE_DIR set /p "STELLARDRIVE_DIR=Stellar Drive server installation directory: "
if not defined STELLARDRIVE_DIR (
  echo [ERROR] No server directory supplied.
  exit /b 1
)
for %%I in ("%STELLARDRIVE_DIR%") do set "STELLARDRIVE_DIR=%%~fI"
set "MELON=%STELLARDRIVE_DIR%\MelonLoader\net472\MelonLoader.dll"
if not exist "%MELON%" (
  echo [ERROR] MelonLoader reference not found: "%MELON%"
  exit /b 1
)

set "SHIP_WORKERS=%~2"
if not defined SHIP_WORKERS set "SHIP_WORKERS=6"
if "%SHIP_WORKERS%"=="" goto :invalid_workers
if not "%SHIP_WORKERS:~3,1%"=="" goto :invalid_workers
for /f "delims=0123456789" %%A in ("%SHIP_WORKERS%") do goto :invalid_workers
if not "%SHIP_WORKERS:~2,1%"=="" (
  set /a "SHIP_WORKERS_NUM=1%SHIP_WORKERS%-1000" 2>nul
) else if not "%SHIP_WORKERS:~1,1%"=="" (
  set /a "SHIP_WORKERS_NUM=1%SHIP_WORKERS%-100" 2>nul
) else (
  set /a "SHIP_WORKERS_NUM=1%SHIP_WORKERS%-10" 2>nul
)
if errorlevel 1 goto :invalid_workers
if %SHIP_WORKERS_NUM% LSS 1 goto :invalid_workers
if %SHIP_WORKERS_NUM% GTR 256 goto :invalid_workers
set "SHIP_WORKERS=%SHIP_WORKERS_NUM%"

set "ROOT=%~dp0"
(
  echo namespace StellarDrive.ServerThreadIntegration
  echo {
  echo     internal static class BuildSettings
  echo     {
  echo         internal const int ShipPhysicsWorkers = %SHIP_WORKERS%;
  echo     }
  echo }
) > "%ROOT%src\BuildSettings.g.cs"
if errorlevel 1 (
  echo [ERROR] Could not write build settings.
  exit /b 1
)

set "MSBUILD="
where msbuild.exe >nul 2>nul && set "MSBUILD=msbuild.exe"
if not defined MSBUILD (
  set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
  if exist "!VSWHERE!" (
    for /f "usebackq tokens=*" %%I in (`"!VSWHERE!" -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe`) do if not defined MSBUILD set "MSBUILD=%%I"
  )
)
if not defined MSBUILD where dotnet.exe >nul 2>nul && set "MSBUILD=dotnet"
if not defined MSBUILD (
  echo [ERROR] MSBuild or the .NET SDK was not found.
  echo Install Visual Studio Build Tools with .NET desktop build tools, or install the .NET SDK.
  exit /b 1
)

set "PROJECT=%ROOT%StellarDrive.ServerThreadIntegration.csproj"
if /I "!MSBUILD!"=="dotnet" (
  dotnet msbuild "%PROJECT%" /restore /t:Rebuild /p:Configuration=Release "/p:StellarDriveDir=%STELLARDRIVE_DIR%" /v:minimal
) else (
  "!MSBUILD!" "%PROJECT%" /restore /t:Rebuild /p:Configuration=Release "/p:StellarDriveDir=%STELLARDRIVE_DIR%" /v:minimal
)
if errorlevel 1 goto :failed
if not exist "%ROOT%bin\Release\StellarDrive.ServerThreadIntegration.dll" goto :failed
if not exist "%ROOT%dist" mkdir "%ROOT%dist"
copy /y "%ROOT%bin\Release\StellarDrive.ServerThreadIntegration.dll" "%ROOT%dist\StellarDrive.ServerThreadIntegration.dll" >nul
if errorlevel 1 goto :failed

echo.
echo [SUCCESS] dist\StellarDrive.ServerThreadIntegration.dll
echo Requested and started ship-rotation worker threads: %SHIP_WORKERS% (no CPU-count cap).
echo DedicatedServer and Unity Job System worker settings are unchanged.
echo Copy the single DLL into the server Mods folder.
echo ComputePhysicsForces and ComputeRotation remain on the game thread; only detached numeric per-part rotation torque is parallelised. Rigidbody updates and PhysX stay on the server thread.
echo.
exit /b 0
:invalid_workers
echo [ERROR] Worker count must be a whole number from 1 to 256.
exit /b 1
:failed
echo.
echo [ERROR] Build failed. No successful DLL is being reported.
exit /b 1
