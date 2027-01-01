@echo off
setlocal
set ROOT=%~dp0..\..\..
set VCVARS=%VCVARS64%
if "%VCVARS%"=="" if exist "%ROOT%\.tools\vsbuildtools\VC\Auxiliary\Build\vcvars64.bat" set VCVARS=%ROOT%\.tools\vsbuildtools\VC\Auxiliary\Build\vcvars64.bat
if "%VCVARS%"=="" if exist "%ProgramFiles%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" set VCVARS=%ProgramFiles%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat
if "%VCVARS%"=="" if exist "%ProgramFiles%\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" set VCVARS=%ProgramFiles%\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat
if not exist "%VCVARS%" (echo Missing vcvars64.bat. Set VCVARS64 env var or install VS Build Tools. & exit /b 1)
call "%VCVARS%" >nul
if errorlevel 1 exit /b 1
cl /nologo /O2 /MT /W4 /WX /LD "%~dp0unity_inproc_probe.cpp" /Fe:"%~dp0CheatL.UnityProbe.dll" /Fo:"%TEMP%\unity_inproc_probe.obj" /link /NOIMPLIB /NOEXP kernel32.lib
set ERR=%ERRORLEVEL%
del /q "%TEMP%\unity_inproc_probe.obj" "%~dp0CheatL.UnityProbe.lib" "%~dp0CheatL.UnityProbe.exp" 2>nul
exit /b %ERR%
