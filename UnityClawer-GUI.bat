@echo off
setlocal
title UnityClawer GUI
cd /d "%~dp0"

set "PORT=5099"
set "URL=http://127.0.0.1:%PORT%"
set "GUIDLL=src\UnityClawer.Gui\bin\Release\net10.0\UnityClawer.Gui.dll"

echo ================================================
echo   UnityClawer - APK code ripper
echo ================================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 goto nodotnet

rem Neu GUI da chay san thi chi mo lai trinh duyet.
netstat -ano | findstr /C:":%PORT%" | findstr /C:"LISTENING" >nul 2>&1
if not errorlevel 1 (
    echo GUI dang chay san - dang mo trinh duyet...
    start "" "%URL%"
    rem 'ping' thay cho 'timeout' vi timeout loi khi stdin bi redirect.
    ping -n 3 127.0.0.1 >nul 2>&1
    exit /b 0
)

rem Build moi lan chay. Neu khong co gi doi thi mat vai giay; neu co doi thi tranh
rem duoc truong hop GUI chay ban cu va bo qua cac thay doi vua sua.
echo Dang kiem tra ban build...
dotnet build UnityClawer.slnx -c Release --nologo -v q
if errorlevel 1 goto builderr
echo Build xong.
echo.

echo Dia chi   : %URL%
echo Trinh duyet se tu mo sau vai giay.
echo Dong cua so nay de TAT GUI.
echo.

rem Mo trinh duyet sau khi server kip khoi dong.
start /min powershell -NoProfile -Command "Start-Sleep -Seconds 4; Start-Process '%URL%'"

dotnet run --project src\UnityClawer.Gui\UnityClawer.Gui.csproj -c Release --no-build

echo.
echo GUI da dung.
pause
exit /b 0

:nodotnet
echo [LOI] Khong tim thay 'dotnet' trong PATH.
echo Hay cai .NET SDK 10 roi chay lai file nay.
echo.
pause
exit /b 1

:builderr
echo.
echo [LOI] Build that bai. Xem thong bao loi o tren.
echo.
pause
exit /b 1
