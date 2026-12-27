@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion

:: 设置项目根目录
set "ROOT_DIR=%~dp0.."
set "PUBLISH_DIR=%ROOT_DIR%\publish"
set "DIST_DIR=%ROOT_DIR%\dist"

:: 从 Directory.Build.props 自动探测目标框架版本
set "TFM=net10.0"
echo 检测到目标框架: %TFM%

:: 创建输出目录
if not exist "%DIST_DIR%" mkdir "%DIST_DIR%"

:: 清理发布目录
if exist "%PUBLISH_DIR%" rmdir /s /q "%PUBLISH_DIR%"
mkdir "%PUBLISH_DIR%"

:: ========== 编译 EasyCon2.CLI ==========
set "PROJ_NAME=EasyCon2.CLI"
set "PROJ_DIR=%ROOT_DIR%\src\%PROJ_NAME%"

echo 正在编译 "%PROJ_NAME%"...
if exist "%PROJ_DIR%\bin" rmdir /s /q "%PROJ_DIR%\bin"
if exist "%PROJ_DIR%\obj" rmdir /s /q "%PROJ_DIR%\obj"

dotnet publish "%PROJ_DIR%\%PROJ_NAME%.csproj" --nologo -c Release -r win-x64 -f %TFM% -p:PublishSingleFile=true --self-contained false -o "%PUBLISH_DIR%"
if errorlevel 1 (
    echo 错误: 编译 "%PROJ_NAME%" 失败
    if "%CI%"=="" pause
    exit /b 1
)

:: ========== 编译 EasyCon2.Avalonia ==========
set "PROJ_NAME=EasyCon2.Avalonia"
set "PROJ_DIR=%ROOT_DIR%\src\%PROJ_NAME%"

echo 正在编译 "%PROJ_NAME%"...
if exist "%PROJ_DIR%\bin" rmdir /s /q "%PROJ_DIR%\bin"
if exist "%PROJ_DIR%\obj" rmdir /s /q "%PROJ_DIR%\obj"

dotnet publish "%PROJ_DIR%\%PROJ_NAME%.csproj" --nologo -c Release -r win-x64 -f %TFM% -p:PublishSingleFile=true --self-contained false -o "%PUBLISH_DIR%"
if errorlevel 1 (
    echo 错误: 编译 "%PROJ_NAME%" 失败
    if "%CI%"=="" pause
    exit /b 1
)

:: ========== 重命名文件 ==========
echo 正在重命名文件...

:: 获取Git提交ID
for /f %%i in ('git -C "%ROOT_DIR%" rev-parse --short HEAD') do set "COMMIT_ID=%%i"

if exist "%PUBLISH_DIR%\EasyCon2.Avalonia.exe" ren "%PUBLISH_DIR%\EasyCon2.Avalonia.exe" "EasyCon2.Avalonia.!COMMIT_ID!.exe"
if exist "%PUBLISH_DIR%\EasyCon2.CLI.exe" ren "%PUBLISH_DIR%\EasyCon2.CLI.exe" "ezcon.exe"

:: ========== 复制额外文件 ==========
echo 正在复制额外文件...

:: 复制固件文件（从 assets/fw）
if exist "%ROOT_DIR%\assets\fw" xcopy /e /y /q "%ROOT_DIR%\assets\fw\*" "%PUBLISH_DIR%\Firmware\"
if not exist "%PUBLISH_DIR%\Firmware" mkdir "%PUBLISH_DIR%\Firmware"

:: 复制更新说明
if exist "%ROOT_DIR%\assets\更新说明.txt" copy /y "%ROOT_DIR%\assets\更新说明.txt" "%PUBLISH_DIR%\更新说明.txt"

:: 删除调试文件
if exist "%PUBLISH_DIR%\*.pdb" del /q "%PUBLISH_DIR%\*.pdb"

:: 在全新的暂存目录验证，避免旧 dist 中的 DLL 掩盖漏包。
if not exist "%PUBLISH_DIR%\MaaFramework.dll" exit /b 1
"%PUBLISH_DIR%\ezcon.exe" maa doctor
if errorlevel 1 (
    echo 错误: Maa 运行时自检失败
    exit /b 1
)

:: ========== 移动到dist目录 ==========
echo 正在移动到dist文件夹...

robocopy "%PUBLISH_DIR%" "%DIST_DIR%\publish" /move /e
set "ROBOCOPY_EXIT_CODE=!ERRORLEVEL!"
if !ROBOCOPY_EXIT_CODE! GEQ 8 (
    echo 错误: 复制发布文件失败，Robocopy 退出码 !ROBOCOPY_EXIT_CODE!
    exit /b !ROBOCOPY_EXIT_CODE!
)
if exist "%PUBLISH_DIR%" rmdir /s /q "%PUBLISH_DIR%"

echo 构建完成!
echo 输出目录: "%DIST_DIR%\publish"
if "%CI%"=="" pause
exit /b 0
