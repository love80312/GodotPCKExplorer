@echo off
setlocal

for /f "tokens=* USEBACKQ" %%F IN (`"C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe" -latest -property installationPath`) DO (
    set "VS_PATH=%%F"
)
if not defined VS_PATH (
    echo Visual Studio with C++ build tools was not found.
    exit /b 1
)
if not exist "%VS_PATH%\VC\Auxiliary\Build\vcvarsall.bat" (
    echo Visual Studio C++ build environment was not found.
    exit /b 1
)
call "%VS_PATH%\VC\Auxiliary\Build\vcvarsall.bat" x64
if errorlevel 1 exit /b %errorlevel%

set TargetPlatformVersion=10.0
set PlatformToolset=v143

echo ------- Build Windows x64 -------
msbuild mbedTLS_AES.sln /t:mbedTLS_AES /p:Configuration=Release;Platform=x64;WindowsTargetPlatformVersion=%TargetPlatformVersion%;PlatformToolset=%PlatformToolset% /m
if errorlevel 1 exit /b %errorlevel%

endlocal
