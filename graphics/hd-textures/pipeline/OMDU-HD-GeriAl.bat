@echo off
rem ======================================================================
rem  OMDU-HD Geri Al: puts the original game files back from the backup.
rem ======================================================================
setlocal EnableExtensions
chcp 65001 >nul
title OMDU-HD Geri Al

set "GAME_DIR=D:\SteamLibrary\steamapps\common\OrcsMustDieUnchained"

if exist "D:\" (set "HD_ROOT=D:\OMDU-HD") else (set "HD_ROOT=%~dp0OMDU-HD")
set "TOOLS_DIR="
if exist "%~dp0..\tools\omdu_tex.py" set "TOOLS_DIR=%~dp0..\tools"
if exist "%~dp0tools\omdu_tex.py" set "TOOLS_DIR=%~dp0tools"
if exist "%~dp0omdu_tex.py" set "TOOLS_DIR=%~dp0."
set "PY=%HD_ROOT%\python\python.exe"
set "BACKUP_DIR=%HD_ROOT%\backup"
set "PYTHONUTF8=1"

echo.
echo  ==============================================
echo     OMDU-HD Geri Al - orijinal dokulara donus
echo  ==============================================
echo.

tasklist /FI "IMAGENAME eq SpitfireGame.exe" /NH 2>nul | find /I "SpitfireGame.exe" >nul
if not errorlevel 1 goto :game_running
if not exist "%PY%" goto :no_setup
if not defined TOOLS_DIR goto :no_tools
if not exist "%BACKUP_DIR%\" goto :no_backup

choice /C EH /N /M "Orijinal dosyalar geri yuklensin mi? (E/H) "
if errorlevel 2 goto :cancel

"%PY%" "%TOOLS_DIR%\omdu_tex.py" restore "%GAME_DIR%" --backup-dir "%BACKUP_DIR%"
if errorlevel 1 goto :restore_failed
echo.
echo TAMAM! Oyun orijinal dokulara dondu.
goto :end

:game_running
echo HATA: Oyun su anda acik (SpitfireGame.exe). Once oyunu kapatin.
goto :end
:no_setup
echo HATA: OMDU-HD kurulu degil (%PY% yok). Geri alinacak bir sey yok gibi.
goto :end
:no_tools
echo HATA: omdu_tex.py bulunamadi. tools klasoru bu dosyanin yaninda olmali.
goto :end
:no_backup
echo Yedek klasoru yok: %BACKUP_DIR%
echo Oyun dosyalari hic degistirilmemis gorunuyor.
goto :end
:restore_failed
echo HATA: Geri yukleme tamamlanamadi. Yedek klasorunu silmeyin: %BACKUP_DIR%
echo Steam ile "dosya butunlugu dogrula" YAPMAYIN: OMDU sunucu yamasini da siler.
goto :end
:cancel
echo Iptal edildi.
:end
echo.
pause
endlocal
