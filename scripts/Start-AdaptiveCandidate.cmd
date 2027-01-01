@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0"
if errorlevel 1 exit /b 1
set "candidate=%~dp0CheatL.exe"
set "engine=%~dp0engine\CheatL.GodotProbe.exe"
if not exist "%candidate%" exit /b 2
if not exist "%engine%" exit /b 3
if /i "%~1"=="--check" goto check
if /i "%~1"=="--choose-lang" goto choose_lang
start "" /d "%~dp0" "%candidate%" %*
exit /b %errorlevel%

:choose_lang
echo.
echo === TTC (Cheat L) Language Selection / 选择界面语言 ===
echo   1. 简体中文 (zh-CN) [Default]
echo   2. 繁體中文 (zh-TW)
echo   3. English (en-US)
echo   4. Русский (ru-RU)
echo   5. 日本語 (ja-JP)
echo   6. 한국어 (ko-KR)
echo   7. Español (es-ES)
echo.
set "choice=1"
set /p "choice=Select [1-7] (Enter = 1): "
set "lang=zh-CN"
if "%choice%"=="2" set "lang=zh-TW"
if "%choice%"=="3" set "lang=en-US"
if "%choice%"=="4" set "lang=ru-RU"
if "%choice%"=="5" set "lang=ja-JP"
if "%choice%"=="6" set "lang=ko-KR"
if "%choice%"=="7" set "lang=es-ES"
> "%~dp0language.txt" echo %lang%
start "" /d "%~dp0" "%candidate%" --lang=%lang%
exit /b %errorlevel%

:check
setlocal EnableDelayedExpansion
echo CANDIDATE=!candidate!
echo ENGINE=!engine!
exit /b 0
