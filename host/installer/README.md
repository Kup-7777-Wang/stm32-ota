# STM32 OTA Windows 安装包

在 Windows x64 打包机上安装 .NET 10 SDK（或支持 `net10.0-windows` 的较新 SDK）和 [Inno Setup 7.1 或更高版本](https://jrsoftware.org/inno-setup/downloads)。首次还原需要能访问项目配置的 NuGet 源。

从仓库根目录运行 PowerShell：

```powershell
.\host\installer\Build-Installer.ps1 -Version 1.0.5 -FirmwarePackage '.\IC1000-Firmware-1.0.1.otapkg'
```

`-Version` 默认为 `1.0.5`，同时用于上位机程序集和安装包。若编译器装在自定义位置，附加 `-IsccPath 'C:\Tools\Inno Setup 7\ISCC.exe'`。每次构建生成独立目录 `host\artifacts\installer\<版本>\<构建编号>\`，包含 `publish\` 和 `STM32-OTA-Setup.exe`，整个 `host\artifacts\` 由 Git 忽略。

发版验收后，将本次生成的 `STM32-OTA-Setup.exe` 复制到 `host/download/`，替换同名文件并提交。仓库首页通过这个固定路径提供单文件下载。

安装包内含 .NET 10 Windows x64 运行时，按当前 Windows 用户安装，默认目录为 `%LOCALAPPDATA%\Programs\STM32 OTA`。开始菜单包含上位机和卸载入口，桌面快捷方式可选。内置已验证的 `Firmware\Bundled.otapkg`，注册当前用户的 `.otapkg` 文件关联。串口使用目标机现有的 USB 转串口驱动。请参照[固件发布说明](FIRMWARE.md)制作和更新固件包。

## 发版验收

1. 在未安装 .NET 10 的 Windows x64 测试机上运行安装包，检查中文界面和快捷方式。从开始菜单启动，打开 COM 下拉框并核对端口，选择测试固件 BIN。有测试板时完成设备识别、一次完整升级及 APP 运行确认。
2. 结束设备操作并关闭上位机，再运行新版安装包。保持 `.iss` 的 `AppId` 固定，检查新版覆盖到原目录、开始菜单能启动新版、Windows「已安装的应用」只保留一条记录。通过开始菜单或 Windows 设置卸载，检查快捷方式和安装文件已移除。
3. 如果 Windows 拦截启动，记录报错原文、文件完整路径和 SHA-256，并检查事件查看器的 `CodeIntegrity/Operational`（3077）与 `AppLocker/EXE and DLL`（8004）。按目标机管理员的信任规则处理受影响文件，例如用受信企业证书签署相应文件，或由管理员部署批准的规则。完成后重新验证安装、快捷方式启动和卸载。[Microsoft 应用控制事件说明](https://learn.microsoft.com/windows/security/application-security/application-control/app-control-for-business/operations/event-id-explanations) · [AppLocker 事件说明](https://learn.microsoft.com/windows/security/application-security/application-control/app-control-for-business/applocker/using-event-viewer-with-applocker)
