# IC1000 固件发布与安装

## 交付给用户

- 第一次安装或从未支持离线包的旧版升级，请运行 `STM32-OTA-Setup.exe`。首次打开软件时会验证并导入随安装包提供的固件。打开右上角「固件库」可核对各模块。
- 以后只更新固件，双击一个 `.otapkg` 即可。如果 Windows 已指定其他打开方式，使用「导入固件包」选择文件。导入不写板。双击启动时自动识别默认关闭，连接设备后打开「自动识别」。
- 已打开的上位机收到新包后刷新固件库。操作进行中会等当前操作结束，不替换正在传输的文件。导入失败时查看错误提示和日志。
- 选择入口、串口和波特率。识别 APP 后，主控板查询 EG 和泵，AS160 查询 Tigger。查询要求网关 APP 支持转发。只自动选取目标 APP 版本更高的匹配模块。读不到版本时，确认设备身份后可在固件库手动选用。工装使用者可继续手动选单个 BIN 或目录，这些手动文件不享受离线包签名保证。
- 确认设备空闲和升级清单，点击「一键升级」。主控入口按 EG、泵、主控板执行。AS160 入口先 Tigger 后进样器。仅升级下游时，网关若仍停留在 Boot，可点击「启动主控板 APP」或「启动进样器 APP」。

## 当前发布清单

清单为 `host/pack/IC1000.release.json`。相对路径按清单文件所在目录计算。五个文件位于仓库的 `bin/IC1000`。版本必须是 0 至 255 的三段数字。

| 文件 | 底板 | 节点 | 发布版本 version | 目标 APP 版本 appVersion | CRC32 |
| --- | ---: | ---: | --- | --- | --- |
| IC1000-HOST.bin | 9 | 107 | 1.0.1 | 0.0.1 | BAB3A9FF |
| IC1000-EG.bin | 11 | 108 | 1.0.1 | 2.2.0 | 08627A4F |
| IC1000-PUMP.bin | 16 | 103 | 1.0.1 | 1.2.0 | 6B1203CE |
| IC1000-AS160.bin | 10 | 109 | 1.0.1 | 1.2.0 | 0239D4E6 |
| IC1000-AS160-Tigger.bin | 10 | 110 | 1.0.1 | 1.2.0 | 606BFDE3 |

以上 APP 版本来自本批 BIN 的身份数据，实际设备以握手为准。主控板若实际回报高于 0.0.1，将自动跳过。若握手值与表格不同，先核实业务 APP 的版本赋值，再修正清单并提高发布版本。上位机安装包版本单独管理。

## 下次发版

1. 用 Keil 生成新 BIN，核实 APP 握手版本。要让旧设备自动匹配，请同时提高程序中对外回报的 APP 版本。
2. 替换 `bin/IC1000` 下对应文件，在清单中提高改动模块的 `version`，并将 `appVersion` 设置为写入后实际应答的版本。省略 `appVersion` 时使用 `version`。清单中可以只保留本次更新的模块。制作首次安装包时应包含所有需要预装的模块。
3. 从仓库根目录用下面的 PowerShell 命令生成新包。示例输出文件名中的 1.0.2 仅用于下一次发版。程序拒绝覆盖已有输出。

```powershell
$pub = '.\host\gui\FirmwarePublic.pem'
$manifest = '.\host\pack\IC1000.release.json'
$pkg = '.\IC1000-Firmware-1.0.2.otapkg'
dotnet run --project .\host\pack -c Release -- create $pub $manifest $pkg
if ($LASTEXITCODE -ne 0) { throw '生成固件包失败' }
dotnet run --project .\host\pack -c Release -- verify $pub $pkg
```

只发固件时，分发这个包即可。需要安装包自带新固件时，再运行以下命令。安装脚本要求 Inno Setup 7.1 或以上，支持 -IsccPath 指定编译器。

```powershell
.\host\installer\Build-Installer.ps1 -FirmwarePackage $pkg -Version 1.0.5
```

## 版本与密钥

- 本地固件库位于 `%LOCALAPPDATA%\STM32 OTA\Firmware\<公钥标识>`，保存签名原包和可重建缓存。卸载与覆盖安装保留个人库。按底板和节点分别比较发布版本，旧版本跳过，同版本同内容重复导入无影响，同版本不同内容或不同目标 APP 版本则拒绝整包。
- 安装脚本先验证固件包再打包。内置公钥只验证当前发布者签发的包。验证签名、文件名、底板与节点、大小、向量表、CRC32 和 SHA-256 后才入库。正式版与联调版各自使用独立公钥。离线包签名不等同于 Windows 安装程序签名，也不改变设备端协议。
- 正式公钥已存在于 `host/gui/FirmwarePublic.pem`，请保留。私钥受 Windows 当前用户保护，位于 `%USERPROFILE%\Documents\Codex\STM32-OTA-Signing`。可通过环境变量 `STM32_OTA_KEY_DIR` 显式指定密钥目录。私钥及其备份请勿提交 Git 或与客户软件共同分发。
- 请在当前发版账户备份密钥。丢失私钥后，已经交付的软件不会信任其他密钥签出的新包。下列示例的 E 盘路径应换成实际离线保管位置。备份口令至少 12 个字符。恢复时需要原公钥，恢复不会覆盖已有密钥。

```powershell
dotnet run --project .\host\pack -c Release -- export .\host\gui\FirmwarePublic.pem 'E:\STM32-OTA.backup.pem'
# 仅在迁移发版机时恢复
dotnet run --project .\host\pack -c Release -- import .\host\gui\FirmwarePublic.pem 'E:\STM32-OTA.backup.pem'
```

开发验证命令为 `dotnet run --project .\host\tests -c Release`，测试使用临时密钥和模拟镜像，无需连接设备。
