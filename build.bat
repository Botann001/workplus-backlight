@echo off
setlocal
set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERROR] csc.exe .NET Framework 4.x tidak ditemukan di %CSC%
    exit /b 1
)

echo Mengompilasi WorkplusBacklight.exe ...
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ ^
    /win32icon:"%~dp0assets\app.ico" ^
    /out:"%~dp0WorkplusBacklight.exe" ^
    /r:System.dll ^
    /r:System.Drawing.dll ^
    /r:System.Management.dll ^
    /r:System.ServiceProcess.dll ^
    /r:System.Windows.Forms.dll ^
    "%~dp0src\HardwareInfo.cs" ^
    "%~dp0src\PawnIoEc.cs" ^
    "%~dp0src\PawnIoLpcIo.cs" ^
    "%~dp0src\WasapiLoopback.cs" ^
    "%~dp0src\BeatEngine.cs" ^
    "%~dp0src\MainForm.cs" ^
    "%~dp0src\Program.cs"

if errorlevel 1 (
    echo [GAGAL] Kompilasi gagal.
    exit /b 1
)

echo [SUKSES] WorkplusBacklight.exe berhasil dibuat.
exit /b 0
