# 柱箱 APP 经 F429 中位机联调

本目录的单文件工具使用 .NET 10 SDK。PC 接中位机网口，设为 `192.168.110.80/24`。中位机需运行支持柱箱透传的 Boot 0.9.7 或更高版，地址为 `192.168.110.200:5000`。F407 柱箱可处于 Boot 或已接入 OTA 的 APP。两板 CAN1 均为 500 kbit/s。

## 1. 离线自检

在此目录打开 PowerShell 执行。脚本有改动时也先执行此命令，避免后续 `--no-build` 使用旧版本。模拟数据包含故意构造的错误版本，以末行 `self-test 通过` 为准。

```powershell
dotnet run --file .\f407_app.cs -- self-test
```

## 2. 识别柱箱

先让中位机进入 Boot。若中位机内有有效 APP，断开 TCP 约 10 秒后可能自行启动，届时下一条命令前需让中位机再次进入 Boot。

```powershell
dotnet run --no-build --file .\f407_app.cs -- probe
```

先显示中位机，再显示柱箱。核对柱箱为 `STM32F407`、底板 5、节点 205，记录**柱箱行**的 24 位十六进制 UID。工具先查询柱箱 Boot，若网关报告未应答再查询 APP，因此正常运行 APP 时可能多等待约 1.2 秒。处于 Boot 的柱箱会被识别命令锁定，空板显示 `APP_STATUS 20`。运行 APP 时显示实机回报的版本。若团队已修改节点号，为所有联网命令追加 `--node 新节点号`。

## 3. 一键升级

确认柱箱空闲、供电稳定，选择 F407 柱箱专用 APP 裸 BIN。文件须链接至 `0x08040000`，上限 768 KiB。裸 BIN 向量只能校验地址，不能证明设备型号。请勿使用中位机 BIN。将版本填为本次柱箱 APP 实际编译版本。

```powershell
$uid = Read-Host '请输入柱箱的 24 位 UID'
$bin = Read-Host '请输入柱箱 APP 的 BIN 路径，不加引号'
dotnet run --no-build --file .\f407_app.cs -- upgrade $bin --uid $uid --version 1.0.0
```

工具保持中位机的 TCP 连接。柱箱若在 APP 模式，将先按底板、节点和 UID 请求切换到 Boot。重新确认同一 UID 后，执行预检、擦写、512 字节分块传输、Flash 校验及启动。最后通过 APP 查询确认原 UID 和目标版本。若提示“APP 版本不符”，先核对实机版本与命令参数。若传输出错，先运行 `probe` 查看状态、CRC 和版本，避免直接重复擦写。

## 4. 分步排查

以下命令按需单独运行。`enter` 请求柱箱切回 Boot，`check` 只预检，`write` 擦写后停在 Boot，`run` 启动并回读确认。后面三项要求柱箱在 Boot 中。每次执行前都需保持中位机处于 Boot。

```powershell
dotnet run --no-build --file .\f407_app.cs -- enter --uid $uid
dotnet run --no-build --file .\f407_app.cs -- check $bin --uid $uid
dotnet run --no-build --file .\f407_app.cs -- write $bin --uid $uid --version 1.0.0
dotnet run --no-build --file .\f407_app.cs -- run --uid $uid --version 1.0.0
```
