@echo off
rem Opens Patch Studio, building it from source the first time.
rem   install-patched-bongocat.bat             Open the app
rem   install-patched-bongocat.bat --rebuild   Build again from source, then open the app
rem   install-patched-bongocat.bat <command>   Run a command, for example: patch, restore, status, play, help
setlocal
set "APP=%~dp0dist\BongoCatPatchStudio.exe"
if /I "%~1"=="--rebuild" goto :build
if exist "%APP%" goto :run

:build
where dotnet.exe >nul 2>&1
if errorlevel 1 (
    echo Building from source needs the .NET 10 SDK: https://dotnet.microsoft.com/download
    echo You can also download BongoCatPatchStudio.exe from the project's releases page.
    pause
    exit /b 1
)
dotnet publish "%~dp0src\PatchStudio\PatchStudio.csproj" -c Release -p:PublishProfile=Portable -o "%~dp0dist" --nologo
if errorlevel 1 (
    echo Patch Studio could not be built. Close it if it is open, then see the output above.
    pause
    exit /b 1
)

:run
if "%~1"=="" goto :open
if /I "%~1"=="--rebuild" goto :open
start "" /b /wait "%APP%" %*
exit /b %ERRORLEVEL%

:open
start "" "%APP%"
exit /b 0
