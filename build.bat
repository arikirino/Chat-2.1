@echo off
setlocal
cd /d "%~dp0"
dotnet build ChatTwo\ChatTwo.csproj -c Release
if errorlevel 1 (
    echo Build failed.
    exit /b 1
)
echo.
echo Build succeeded! Output is in:
echo   %~dp0ChatTwo\bin\Release\Chat21.dll
echo   %~dp0ChatTwo\bin\Release\Chat21\latest.zip
echo.
echo To load in FFXIV: Dalamud Settings ^> Experimental ^> Dev Plugin Locations ^> add %~dp0ChatTwo\bin\Release\Chat21.dll
endlocal
