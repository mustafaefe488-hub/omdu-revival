@echo off
rem ======================================================================
rem  OMDU-HD Pilot: makes 2x HD textures for a few game packages.
rem  Double-click to run. Everything goes into one folder (D:\OMDU-HD).
rem  Original game files are backed up before they are changed.
rem ======================================================================
setlocal EnableExtensions
chcp 65001 >nul
title OMDU-HD Pilot

rem ---------------- settings (edit here) --------------------------------
set "GAME_DIR=D:\SteamLibrary\steamapps\common\OrcsMustDieUnchained"

rem Hero package for the pilot: put its file name here (e.g. SomeHero.upk).
rem While it is empty only the Baths map is done.
set "HERO_PACKAGE="

rem Packages for the pilot (file names or patterns, separated by spaces)
set "PILOT_PACKAGES=PvE_Baths*.upk %HERO_PACKAGE%"

rem 1 = run the 1x SpongeBC1 deblock model before the 4x model, 0 = off
set "USE_DEBLOCK=0"
rem ----------------------------------------------------------------------

if exist "D:\" (set "HD_ROOT=D:\OMDU-HD") else (set "HD_ROOT=%~dp0OMDU-HD")
set "PIPE_DIR=%~dp0."
set "TOOLS_DIR="
if exist "%~dp0..\tools\omdu_tex.py" set "TOOLS_DIR=%~dp0..\tools"
if exist "%~dp0tools\omdu_tex.py" set "TOOLS_DIR=%~dp0tools"
if exist "%~dp0omdu_tex.py" set "TOOLS_DIR=%~dp0."
set "PY=%HD_ROOT%\python\python.exe"
set "WORK=%HD_ROOT%\work"
set "EXPORT_DIR=%WORK%\export"
set "BACKUP_DIR=%HD_ROOT%\backup"
set "PYTHONUTF8=1"

echo.
echo  ==============================================
echo     OMDU-HD Pilot - HD doku paketi (2x)
echo  ==============================================
echo  Oyun klasoru : %GAME_DIR%
echo  Calisma yeri : %HD_ROOT%
echo  Paketler     : %PILOT_PACKAGES%
echo.

if not exist "%GAME_DIR%\" (
  echo HATA: Oyun klasoru bulunamadi. Bu dosyanin en ustundeki GAME_DIR satirini duzeltin.
  goto :fail
)
if not defined TOOLS_DIR (
  echo HATA: omdu_tex.py bulunamadi. tools klasoru bu dosyanin yaninda olmali.
  goto :fail
)
if "%HERO_PACKAGE%"=="" (
  echo Not: Kahraman paketi henuz secilmedi, sadece Baths haritasi yapilacak.
  echo.
)
call :check_game || goto :fail

rem ---------------- 1. setup -------------------------------------------
if not exist "%HD_ROOT%\" mkdir "%HD_ROOT%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup.ps1" -Root "%HD_ROOT%" -ToolsDir "%TOOLS_DIR%" -PipelineDir "%PIPE_DIR%"
if errorlevel 1 goto :fail

rem ---------------- 2. export ------------------------------------------
echo.
echo [1/4] Dokular oyundan cikariliyor...
set "OLD_PKGS="
if exist "%EXPORT_DIR%\packages.txt" set /p OLD_PKGS=<"%EXPORT_DIR%\packages.txt"
if exist "%EXPORT_DIR%\manifest.json" if "%OLD_PKGS%"=="%PILOT_PACKAGES%" (
  echo Daha once cikarilmis, atlaniyor.
  goto :upscale
)
"%PY%" "%TOOLS_DIR%\omdu_tex.py" export "%GAME_DIR%" --out "%EXPORT_DIR%" --fresh --scan-duplicates %PILOT_PACKAGES%
if errorlevel 1 (
  echo HATA: Dokular cikarilamadi.
  goto :fail
)
> "%EXPORT_DIR%\packages.txt" echo %PILOT_PACKAGES%

rem ---------------- 3. upscale -----------------------------------------
:upscale
echo.
echo [2/4] Dokular buyutuluyor (GPU). Bu uzun surebilir; yarida kalirsa
echo       tekrar calistirin, kaldigi yerden devam eder.
set "DEBLOCK_ARG="
if "%USE_DEBLOCK%"=="1" set "DEBLOCK_ARG=--deblock"
"%PY%" "%PIPE_DIR%\upscale.py" --manifest "%EXPORT_DIR%\manifest.json" --work "%WORK%" --models "%HD_ROOT%\models" --texconv "%HD_ROOT%\bin\texconv.exe" %DEBLOCK_ARG%
if errorlevel 1 goto :upscale_failed

rem ---------------- 4. preview -----------------------------------------
echo.
echo [3/4] Once/sonra onizlemesi tarayicida aciliyor...
"%PY%" "%PIPE_DIR%\preview.py" --work "%WORK%"
echo.
echo Onizlemeye bakin. Begendiyseniz E, vazgecmek icin H.
choice /C EH /N /M "Devam? (E/H) "
if errorlevel 2 (
  echo.
  echo Iptal edildi. Oyun dosyalarina dokunulmadi.
  goto :end
)

rem ---------------- 5. inject ------------------------------------------
call :check_game || goto :fail
echo.
echo [4/4] HD dokular oyuna yaziliyor (orijinaller yedekleniyor)...
"%PY%" "%TOOLS_DIR%\omdu_tex.py" inject "%GAME_DIR%" --manifest "%EXPORT_DIR%\manifest.json" --dds-dir "%WORK%\dds" --backup-dir "%BACKUP_DIR%"
if errorlevel 1 (
  echo HATA: Dokular oyuna yazilamadi. Geri almak icin OMDU-HD-GeriAl.bat calistirin.
  goto :fail
)
echo.
echo  ==============================================
echo   TAMAM! HD dokular yuklendi.
echo   Oyunu acip Baths haritasina bakabilirsiniz.
echo   Yedekler: %BACKUP_DIR%
echo   Eski haline donmek icin: OMDU-HD-GeriAl.bat
echo  ==============================================
goto :end

rem ---------------- helpers ---------------------------------------------
:check_game
tasklist /FI "IMAGENAME eq SpitfireGame.exe" /NH 2>nul | find /I "SpitfireGame.exe" >nul
if errorlevel 1 exit /b 0
echo HATA: Oyun su anda acik (SpitfireGame.exe). Lutfen once oyunu kapatin, sonra tekrar calistirin.
exit /b 1

:upscale_failed
echo HATA: Buyutme basarisiz. Ayrinti icin bu dosyaya bakin:
echo %WORK%\upscale.log

:fail
echo.
echo Islem durdu. Oyun dosyalarina bir sey yazilmadiysa oyun eskisi gibi calisir.
:end
echo.
pause
endlocal
