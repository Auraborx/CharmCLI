@echo off
rem CharmCLI (Voxelight) cli28 test: builds, then reads the game's map list twice - one activity at a time (the old way) and side by side on all
rem threads (new) - and checks that both give the same file. Charm's settings must be on the game version you want to test.
rem Output: voxelight_tools\maps_one.json / maps_all.json, logs: list_one_log.txt / list_all_log.txt
set CHARM_DIR=
if exist "%~dp0charm_dir.txt" set /p CHARM_DIR=<"%~dp0charm_dir.txt"
if "%CHARM_DIR%"=="" set /p CHARM_DIR=Folder of your normal Charm.exe (the one with config.json): 
> "%~dp0charm_dir.txt" echo %CHARM_DIR%
cd /d "%~dp0.."
echo Building CharmCLI...
dotnet build Charm.sln -c Release -p:Platform=x64 > voxelight_tools\build_log.txt 2>&1
if errorlevel 1 (echo BUILD FAILED - tell Claude, it reads voxelight_tools\build_log.txt. & goto end)
echo Build OK.
rem (the exe the build just made - an older win-x64 copy also lies under Charm\bin)
set EXE=%CD%\Charm\bin\x64\Release\net8.0-windows\Charm.exe
echo Reading the map list one activity at a time...   started %time%
"%EXE%" -voxelight list -listthreads 1 -out "%~dp0maps_one.json" -charmconfig "%CHARM_DIR%\config.json" -oodle "%CHARM_DIR%\ThirdParty" > "%~dp0list_one_log.txt" 2>&1
echo    finished %time%  -  exit code %errorlevel%
findstr /c:"TIME" "%~dp0list_one_log.txt"
echo Reading the map list on all threads...   started %time%
"%EXE%" -voxelight list -out "%~dp0maps_all.json" -charmconfig "%CHARM_DIR%\config.json" -oodle "%CHARM_DIR%\ThirdParty" > "%~dp0list_all_log.txt" 2>&1
echo    finished %time%  -  exit code %errorlevel%
findstr /c:"TIME" "%~dp0list_all_log.txt"
set PYC=py -3
where py >NUL 2>&1 || set PYC=python
%PYC% "%~dp0compare_maps_json.py" "%~dp0maps_one.json" "%~dp0maps_all.json" > "%~dp0list_compare.txt" 2>&1
type "%~dp0list_compare.txt"
echo Tell Claude it is done (it reads the logs itself).
:end
echo.
pause
