@echo off
rem CharmCLI (Voxelight) cli16: builds CharmCLI, then points Voxelight at this build (setting charm_cli in %LOCALAPPDATA%\Voxelight\config\voxelight_ui.json).
rem Close Voxelight first.  To go back to the downloaded CharmCLI, delete the "charm_cli" line from that file (or ask Claude).
cd /d "%~dp0.."
echo Building CharmCLI...
dotnet build Charm.sln -c Release -p:Platform=x64 > voxelight_tools\build_log.txt 2>&1
if errorlevel 1 (echo BUILD FAILED - tell Claude, it reads voxelight_tools\build_log.txt. & goto end)
echo Build OK.
set PYC=py -3
where py >NUL 2>&1 || set PYC=python
%PYC% -c "import json,os;p=os.path.join(os.environ['LOCALAPPDATA'],'Voxelight','config','voxelight_ui.json');c=json.load(open(p,encoding='utf-8'));c['charm_cli']=os.path.abspath(r'Charm\bin\x64\Release\net8.0-windows\Charm.exe');json.dump(c,open(p,'w',encoding='utf-8'),indent=1);print('Voxelight now uses',c['charm_cli'])"
echo Done. Start Voxelight with try_new_voxelight.bat, then Maps - Add from the game (the list is read again by itself).
:end
echo.
pause
