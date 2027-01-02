# IC2000 中位机 TCP 升级联调

以下命令默认操作 F429 中位机自身。升级 F407 柱箱时请按 [柱箱透传步骤](PILLAR.md) 使用 `--pillar`。两种用法都需要先让目标板和中位机进入 Boot。

## 1. 首次编译与离线验证

在 Windows PowerShell 中执行以下命令。需要 .NET 10 或更新版本的 SDK，无第三方包。先运行离线测试，避免首次编译占用启动窗口。

```powershell
Set-Location -LiteralPath 'D:\777-Git\stm32-ota\firmware\bootloader\F429_IC2000_Middle_Boot\tests\tcp'
dotnet run --file .\f429_tcp.cs -- self-test
```

最后一行应显示 **self-test 通过**。模拟器只使用内存，按每次一个字节拆分回包。测试包括标准 CRC 向量、UID 与向量拒绝、空板拒绝启动、257 个 DATA 块、序号回绕、1 字节尾块、提交后核对版本、错误序号与错误 CRC16、会话号不匹配。

若换了目录或更新了脚本，请重新执行上面的命令。以下示例使用 `--no-build` 复用已生成的程序。

## 2. 识别板卡，不写 Flash

* 将电脑接到独立测试网段，网卡设为 `192.168.110.80/24`。固件只接受此源 IP，确保路由选中该网卡。
* 目标板的地址为 `192.168.110.200`，TCP 端口为 `5000`。使用已刷入此 Boot 的 F429ZGT6，在复位后尽快执行命令。无需接 CAN。
* 工具默认执行 `probe`，发送 IDENTIFY_BOARD 和 APP_STATUS。身份查询会临时锁定 Boot，连接断开后，Boot 重新计时约 10 秒，有效 APP 将自动启动。空板或 APP 无效时继续留在 Boot。每个命令都是一次独立连接。若板子已经进入 APP，请在下次复位窗口内操作。

```powershell
dotnet run --no-build --file .\f429_tcp.cs -- probe
```

预期身份为 STM32F429、Boot 模式、1024 KiB、仪器 1、角色 1、节点 429、底板 1。复制显示的 **24 位 UID**，保持字节顺序，无空格。`APP_STATUS 0` 表示已提交的镜像有效，`20` 为空板，`14` 为无有效提交记录，`7` 为忙。版本未知不代表空板。程序以 0 退出表示命令已完成，判断是否存在有效 APP 请看状态值。

## 3. 预检中位机 APP

准备按 `0x08040000` 链接的 F429 业务 APP 裸 BIN。最大长度 `0xC0000`，初始 MSP 需 8 字节对齐且在 `0x20000000 < MSP <= 0x20030000` 内，Thumb 复位入口必须位于本次镜像内。工具不能根据裸 BIN 确认板型、外设配置或实际业务版本，请核对来源。先设置本次真实文件路径及板卡 UID。

```powershell
$bin = Read-Host 'F429 中位机 APP 的 BIN 完整路径（不加引号）'
$uid = Read-Host '输入 probe 返回的 24 位 UID'
dotnet run --no-build --file .\f429_tcp.cs -- check $bin --uid $uid
```

`check` 读取设备身份和状态，核对本地向量、目标容量以及 CHECK_IMAGE 回显的长度和 CRC32，不发送擦除或写入命令。

## 4. 显式擦写

**执行 write 将使旧记录失效并擦写原 APP。** 请确认设备、镜像和供电。写入时会再次预检，要求 UID 完全匹配，随后在同一 TCP 连接内执行 BEGIN、DATA、END，并复查 APP_STATUS。每块最多 512 字节，工具检查每个回包的命令、序号、长度和 CRC16，传输阶段另核对会话号与下一偏移。

```powershell
dotnet run --no-build --file .\f429_tcp.cs -- write $bin --uid $uid
```

裸 BIN 默认不记录版本。若有可信的 APP 版本清单，可以在同一条 write 命令末尾追加 `--version 1.2.3`，将示例值换成实际 APP 版本。该版本是写入的元数据，仍需由业务 APP 确认运行版本。

工具在断线或超时后不会自动重发或续写。未提交的镜像不会启动，需重新 `probe` 后从头执行 `write`。如果只有 END 应答丢失，设备可能已经提交并自动启动。请在下一次 Boot 窗口先核对 APP_STATUS 中的长度和 CRC32，避免重复擦写。

## 5. 可选的立即启动

写入后通常等待 Boot 自动启动即可。需要立即启动时，在 Boot 有效窗口内执行以下命令。工具先检查 UID 和 APP_STATUS，再发送 RUN_APP，核对返回的长度及 CRC32。收到应答仅说明 Boot 已接受启动请求，请再验证业务 APP 的运行状态。

```powershell
dotnet run --no-build --file .\f429_tcp.cs -- run --uid $uid
```

默认连接及单次收发超时 60 秒。联调其他地址时，可在命令的 `--` 后指定 `--host 192.168.110.200 --port 5000 --timeout 60`。修改工具参数不会修改板端 IP、端口或允许的源 IP。
