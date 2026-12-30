@echo off
cd /d "%~dp0"
set "DOTNET=dotnet"
if exist "%ProgramFiles%\dotnet\dotnet.exe" set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
echo Building...
"%DOTNET%" publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
if errorlevel 1 (
    echo.
    echo Build failed. Send the text above.
    pause
    exit /b 1
)
echo.
echo Done! Program: dist\YoutubeDownloader.exe
pause
