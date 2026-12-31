# IC1000 固件打包工具

`STM32-OTA-Packager.exe` 是给发版人员使用的 Windows x64 独立工具。现有 STM32 OTA 上位机继续负责导入和升级。打包时无需连接板子，也无需再次制作安装包。

## 日常操作

1. 将编译得到的 APP BIN 放入 `D:\777-Git\stm32-ota\bin\IC1000`。工具启动时优先检查 EXE 旁的 `bin\IC1000`，其次检查上述目录。也可以选择其他目录，或将文件拖入窗口。
2. 双击工具，确认右上角显示「签名密钥可用」。已打开工具时，替换文件后点「重新扫描」。
3. 检查勾选范围。扫描目录时默认选中全部有效文件。点击「仅选有变化的模块」按 SHA-256 对比本机记录。也可手工勾选。首次从目录切换至单独添加 BIN 时会清空目录列表，之后可继续添加其他模块。
4. 核对每行的 APP 版本和底部发布版本。工具按旧包的内容摘要预填完全相同的 BIN。新内容如有同名 `.bin.json` 清单会校验并采用其版本，否则需要填写设备启动后回报的真实版本。
5. 点「生成固件包」，选择保存位置。工具会重新检查 BIN、签名、用正式公钥验签并核对包内内容。已有文件不会被覆盖。也可用「校验已有包」或拖入一个 `.otapkg` 查看版本与 CRC32。
6. 只把生成的 `.otapkg` 交给用户。双击可用已安装的上位机导入，也可在固件库选择「导入固件包」。导入不会立刻写板。要让新安装包自带这批固件，将该文件作为安装脚本的 `-FirmwarePackage` 参数。

## 文件与版本

| 模块 | 底板 / 节点 | 文件名 | 1.0.1 旧包内的 APP 版本 |
| --- | --- | --- | --- |
| 主控板 | 9 / 107 | IC1000-HOST.bin | 0.0.1 |
| EG 淋洗液 | 11 / 108 | IC1000-EG.bin | 2.2.0 |
| 高压泵 | 16 / 103 | IC1000-PUMP.bin | 1.2.0 |
| AS160 进样器 | 10 / 109 | IC1000-AS160.bin | 1.2.0 |
| Tigger 触发板 | 10 / 110 | IC1000-AS160-Tigger.bin | 1.2.0 |

- 文件名用于确定目标。打包前请核对编译工程。裸 BIN 的文件名和向量检查无法证明它一定属于对应硬件。触发板兼容 `AS160-Tigger.bin`，同一目录请只保留一个名称。
- **发布版本**用于上位机固件库排序。建议每批递增，首次建议 `1.0.2`。上位机按模块导入，单独发布泵板时其他模块保留原固件。
- **APP 版本**用于上位机比较设备版本和升级后确认。假设泵板从 `1.2.0` 更新至 `1.2.1`，新包的发布版本可以是 `1.0.2`，泵板 APP 版本应填 `1.2.1`。两种版本都用三段数字，每段 0 至 255。工具不会修改 BIN 内的版本。只提高发布版本不会触发已有同版本 APP 的设备自动升级。
- 工具以 `InitialRelease.json` 中的五份历史摘要为起点。每次生成成功后，将各模块最新发布版本、APP 版本、底板、节点和摘要记在 `%LOCALAPPDATA%\STM32 OTA\Packager\history.json`。换电脑或在其他工具发过包时，请人工核对已用的最高发布版本。校验已有包不会改变记录。

## 密钥与开发

公钥来自 `host/gui/FirmwarePublic.pem`，与上位机共用。私钥沿用原打包命令行工具的 Windows 用户保护，不在 EXE 内。若密钥不可用，先检查是否登录原发版账号。迁移电脑时，用原命令行工具的 `export` 和 `import` 备份恢复同一把密钥。请勿把私钥、备份或口令放进 Git 或交给客户。

以下命令在仓库根目录执行，日常使用已发布 EXE 可跳过。

```powershell
dotnet run --project .\host\pack-gui -c Release
dotnet run --project .\host\pack-gui\tests -c Release -- .\bin\IC1000
dotnet publish .\host\pack-gui\Stm32Ota.PackGui.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false -o .\artifacts\packager
```

测试使用临时密钥、临时固件库和五份 BIN 的副本。原命令行 `host/pack` 继续支持脚本发版。
