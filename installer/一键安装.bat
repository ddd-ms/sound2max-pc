@echo off
chcp 65001 >nul
setlocal
set "INSTALL_DIR=%LOCALAPPDATA%\Sound2Max"

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install.ps1" -InstallDir "%INSTALL_DIR%"
if errorlevel 1 (
    echo.
    echo 安装未完成或已取消，请按任意键退出...
    pause >nul
    exit /b 1
)

if exist "%INSTALL_DIR%\Sound2Max.exe" (
    start "" "%INSTALL_DIR%\Sound2Max.exe" --tray
)

echo.
echo 已启动托盘程序！按任意键关闭此窗口...
pause >nul
