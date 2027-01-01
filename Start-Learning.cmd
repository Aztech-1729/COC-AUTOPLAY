@echo off
setlocal
cd /d "%~dp0"
set "COC_EVOLUTION=1"
set "COC_EVOLUTION_SHARE=1"
set "PATH=%LOCALAPPDATA%\Programs\Orca\resources\bin;%USERPROFILE%\.local\bin;%PATH%"
dotnet build dotnet\CocAutoplay.sln -m:1 --verbosity quiet || exit /b 1
start "CoC learning monitor" python -m scripts.watch_learning --agents --train
dotnet dotnet\src\CocAutoplay.App\bin\Debug\net10.0\CocAutoplay.App.dll
endlocal
