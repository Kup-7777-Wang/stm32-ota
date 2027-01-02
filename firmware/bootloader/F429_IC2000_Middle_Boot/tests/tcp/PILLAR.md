# IC2000 柱箱经中位机升级

PC 使用 `192.168.110.80/24`，TCP 连接中位机 `192.168.110.200:5000`。F429 需运行支持柱箱透传的 Boot 0.9.7 或更新版本，柱箱 F407ZG 需运行 CAN Boot。CAN1 使用 500 kbps，同一总线上只能有一块该地址的柱箱。命令仅操作现有 Boot 管理的 APP 分区。

在此目录打开 PowerShell，使用 .NET 10 或更新版 SDK。首次或更新脚本后先运行离线测试。测试会打印模拟写入过程，不访问设备。

```powershell
dotnet run --file .\f429_tcp.cs -- self-test
```

## 1. 识别

若有有效 APP，请先让中位机进入 Boot，再复位柱箱并在 5 秒内探测。空板会留在 Boot。每条联网命令都要带 `--pillar`，省略该选项将操作中位机自身。

```powershell
dotnet run --no-build --file .\f429_tcp.cs -- probe --pillar
```

先显示网关，再显示 **IC2000-柱箱、STM32F407、底板 5、节点 205**。复制柱箱行的 24 位 UID。预期新板显示 `APP_STATUS 20`。识别成功会锁住柱箱 Boot。中位机有有效 APP 时，TCP 断开后约 10 秒自动启动。如已返回 APP，请先让中位机重新进入 Boot。

## 2. 预检

准备柱箱专用 APP 裸 BIN，链接地址 `0x08040000`，上限 768 KiB，MSP 在主 SRAM 内并按 8 字节对齐，最高为 `0x20020000`。请核对来源，裸 BIN 向量不能证明设备型号。不要选中位机 BIN 或 Boot 镜像。

```powershell
$uid = Read-Host '请输入柱箱 UID'
$bin = Read-Host '请输入柱箱 APP 的 BIN 路径，不加引号'
dotnet run --no-build --file .\f429_tcp.cs -- check $bin --pillar --uid $uid
```

## 3. 写入并启动

确认设备空闲、供电稳定、预检通过。下条命令重新预检后擦写柱箱 APP，每个 DATA 块最多 512 字节。如有可信的 APP 版本，可在末尾附加 `--version X.Y.Z`，填入实际版本。

```powershell
dotnet run --no-build --file .\f429_tcp.cs -- write $bin --pillar --uid $uid
```

仅在 `APP_STATUS 0` 且回读和提交校验通过后执行启动命令。写入命令不会自动启动柱箱。

```powershell
dotnet run --no-build --file .\f429_tcp.cs -- run --pillar --uid $uid
```

`RUN_APP` 应答表示 Boot 接受启动请求，需再观察柱箱 APP 是否运行。超时后先探测状态和 CRC32，避免重复擦写。路由无应答时检查两板模式、CAN 接线、两端终端电阻及节点设置。若修改了固件的柱箱节点，请让两板地址配置一致，并为所有联网命令附加 `--node N`（十进制 1–254，排除网关地址 241）。
