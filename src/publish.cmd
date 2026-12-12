@echo off
setlocal enabledelayedexpansion
echo.
echo ============================================
echo    OSTream - release publisher
echo ============================================
set "SOLUTION=OSTream.slnx"
set "PROJECT=Frontend\OSTream.Frontend.csproj"
set "PUBLISH_DIR=publish"
set "ERROR_COUNT=0"
cd /d "%~dp0"

set "PUBLISHED="

:ask_systems
echo.
echo Select systems to publish:
echo   1. win-x86
echo   2. win-x64
echo   3. linux-x64
echo   4. linux-arm64
echo Enter numbers (e.g. 1 3), or leave blank or enter 0 for all:
set "ANSWER="
set /p ANSWER=
if "%ANSWER%"=="" goto :select_all
if "%ANSWER%"=="0" goto :select_all
set "ANS=!ANSWER:,= !"
set "F1=0" & set "F2=0" & set "F3=0" & set "F4=0"
for %%t in (!ANS!) do (
    set "TOK=%%t"
    if "!TOK!"=="1" (set "F1=1") else if "!TOK!"=="2" (set "F2=1") else if "!TOK!"=="3" (set "F3=1") else if "!TOK!"=="4" (set "F4=1") else (
        echo [ERROR] Invalid selection: !TOK!
        goto :ask_systems
    )
)
set "ANY=0"
if "!F1!"=="1" set "ANY=1"
if "!F2!"=="1" set "ANY=1"
if "!F3!"=="1" set "ANY=1"
if "!F4!"=="1" set "ANY=1"
if "%ANY%"=="0" goto :ask_systems
goto :prepare

:select_all
set "F1=1" & set "F2=1" & set "F3=1" & set "F4=1"

:prepare
if exist "%PUBLISH_DIR%" (
    echo [INFO] Cleaning previous publish output...
    rmdir /s /q "%PUBLISH_DIR%"
)
echo [INFO] Building all projects in Release...
dotnet build "%SOLUTION%" -c Release --nologo --verbosity minimal
if errorlevel 1 (
    echo.
    echo [ERROR] Release build failed. Nothing was published.
    set /a ERROR_COUNT+=1
    goto :Finish
)

:publish_selected
if "!F1!"=="1" call :Publish "1"
if "!F2!"=="1" call :Publish "2"
if "!F3!"=="1" call :Publish "3"
if "!F4!"=="1" call :Publish "4"
goto :after_publishes

:Publish
set "NUM=%~1"
if "%NUM%"=="1" set "RUNTIME=win-x86"
if "%NUM%"=="2" set "RUNTIME=win-x64"
if "%NUM%"=="3" set "RUNTIME=linux-x64"
if "%NUM%"=="4" set "RUNTIME=linux-arm64"
set "OUTPUT=%PUBLISH_DIR%\%RUNTIME%"
echo.
echo ============================================
echo   Publishing %RUNTIME%  (self-contained: true)
echo ============================================
set "PROPS=-p:PublishSingleFile=true -p:PublishTrimmed=false -p:DebugType=none -p:DebugSymbols=false -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true"
dotnet publish "%PROJECT%" -c Release -r %RUNTIME% --self-contained true !PROPS! -o "%OUTPUT%" --nologo --verbosity minimal
if errorlevel 1 (
    echo [ERROR] %RUNTIME% failed.
    set /a ERROR_COUNT+=1
    goto :eof
)
echo [SUCCESS] %RUNTIME% -^> %OUTPUT%
set "PUBLISHED=!PUBLISHED! %RUNTIME%"
goto :eof

:after_publishes
call :find_7z
if not defined SEVENZ goto :Finish
call :PackageOutputs
goto :Finish

:find_7z
set "SEVENZ="
if defined SEVENZ_CMD set "SEVENZ=%SEVENZ_CMD%"
if "%SEVENZ%"=="" (
    for /f "usebackq delims=" %%i in (`where 7z 2^>nul`) do (
        if not defined SEVENZ set "SEVENZ=%%i"
    )
)
if "%SEVENZ%"=="" if exist "%ProgramFiles%\7-Zip\7z.exe" set "SEVENZ=%ProgramFiles%\7-Zip\7z.exe"
if "%SEVENZ%"=="" if exist "%ProgramFiles(x86)%\7-Zip\7z.exe" set "SEVENZ=%ProgramFiles(x86)%\7-Zip\7z.exe"
if "%SEVENZ%"=="" if exist "C:\Program Files\7-Zip\7z.exe" set "SEVENZ=C:\Program Files\7-Zip\7z.exe"
if "%SEVENZ%"=="" (
    echo [ERROR] 7-Zip not found. Install 7-Zip or set SEVENZ_CMD to override.
    set /a ERROR_COUNT+=1
)
goto :eof

:PackageOutputs
if not defined PUBLISHED goto :eof
for %%R in (!PUBLISHED!) do call :Package "%%R"
goto :eof

:Package
set "RUNTIME=%~1"
set "SRC=%PUBLISH_DIR%\%RUNTIME%"
set "OUT=%~dp0%PUBLISH_DIR%\%RUNTIME%.7z"
if not exist "%SRC%" (
    echo [ERROR] %RUNTIME%: output folder not found: %SRC%
    set /a ERROR_COUNT+=1
    goto :eof
)
set "FILES="
for %%F in ("%SRC%\*") do set "FILES=!FILES! "%%~nxF
if "%FILES%"=="" (
    echo [ERROR] %RUNTIME%: no files to package in %SRC%
    set /a ERROR_COUNT+=1
    goto :eof
)
echo.
echo ============================================
echo   Packaging %RUNTIME% -^> %OUT%
echo ============================================
pushd "%SRC%" >nul
"%SEVENZ%" a -t7z -mx=9 "%OUT%" %FILES%
popd
if errorlevel 1 (
    echo [ERROR] Failed to create %OUT%
    set /a ERROR_COUNT+=1
    goto :eof
)
"%SEVENZ%" t "%OUT%" >nul 2>&1
if errorlevel 1 (
    echo [ERROR] %OUT% failed integrity test
    set /a ERROR_COUNT+=1
    goto :eof
)
echo [OK] %OUT% integrity verified
rmdir /s /q "%SRC%"
echo [INFO] Removed %SRC%
goto :eof

:Finish
echo.
echo ============================================
if "%ERROR_COUNT%"=="0" (
    echo   PUBLISH COMPLETED SUCCESSFULLY
) else (
    echo   PUBLISH COMPLETED WITH ERRORS
    echo   Failed targets: %ERROR_COUNT%
)
echo ============================================
echo.
echo Output archives:
for %%F in ("%PUBLISH_DIR%\*.7z") do echo   %%~nxF  %%~zF bytes
echo.
exit /b %ERROR_COUNT%
