@echo off
rem CharmCLI (Voxelight) cli29 test: the map list in a FIXED ORDER with FIXED NAMES.  Builds CharmCLI, reads the game's map list three times (one
rem activity at a time, then twice side by side) and checks that the three files are byte for byte the same; then lists which names changed
rem against the list the cli28 test read (maps_before.json).  Charm's settings must be on Destiny 1: Rise of Iron.
set CHARM_DIR=
if exist "%~dp0charm_dir.txt" set /p CHARM_DIR=<"%~dp0charm_dir.txt"
if "%CHARM_DIR%"=="" set /p CHARM_DIR=Folder of your normal Charm.exe (the one with config.json): 
> "%~dp0charm_dir.txt" echo %CHARM_DIR%
cd /d "%~dp0.."
if exist "%~dp0maps_all.json" if not exist "%~dp0maps_before.json" copy /y "%~dp0maps_all.json" "%~dp0maps_before.json" >NUL
echo Building CharmCLI...
dotnet build Charm.sln -c Release -p:Platform=x64 > voxelight_tools\build_log.txt 2>&1
if errorlevel 1 (echo BUILD FAILED - tell Claude, it reads voxelight_tools\build_log.txt. & goto end)
echo Build OK.
rem (the exe the build just made - an older win-x64 copy also lies under Charm\bin)
set EXE=%CD%\Charm\bin\x64\Release\net8.0-windows\Charm.exe
set ARGS=-charmconfig "%CHARM_DIR%\config.json" -oodle "%CHARM_DIR%\ThirdParty"
echo Reading the map list one activity at a time...
"%EXE%" -voxelight list -listthreads 1 -out "%~dp0maps_one.json" %ARGS% > "%~dp0list_one_log.txt" 2>&1
findstr /c:"TIME" "%~dp0list_one_log.txt"
echo Reading the map list side by side...
"%EXE%" -voxelight list -out "%~dp0maps_all.json" %ARGS% > "%~dp0list_all_log.txt" 2>&1
findstr /c:"TIME" "%~dp0list_all_log.txt"
echo Reading the map list side by side again...
"%EXE%" -voxelight list -out "%~dp0maps_all2.json" %ARGS% > "%~dp0list_all2_log.txt" 2>&1
findstr /c:"TIME" "%~dp0list_all2_log.txt"
set PYC=py -3
where py >NUL 2>&1 || set PYC=python
%PYC% "%~dp0check_list_fixed.py" "%~dp0maps_one.json" "%~dp0maps_all.json" "%~dp0maps_all2.json" "%~dp0maps_before.json" > "%~dp0list_fixed_check.txt" 2>&1
type "%~dp0list_fixed_check.txt"
echo Tell Claude it is done (it reads list_fixed_check.txt and the logs itself).
:end
echo.
pause
