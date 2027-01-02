# F429 中位机 APP 联调

适用于 Windows 和 .NET 10 或更高版本 SDK，无需第三方包。PC 网卡使用 `192.168.110.80/24`，目标为 `192.168.110.200`，TCP 端口 `5000`。请在本文件所在目录打开 PowerShell。换电脑后先运行离线测试，完成首次编译。

```powershell
dotnet run --file .\f429_app.cs -- self-test
```

## 1. 确认业务 APP 运行

首次写入业务 APP 请使用配套的 F429 Boot 工具。写入成功且已经断开连接后，Boot 会等待约 10 秒再启动有效的 APP。下面的 probe 只发 APP_IDENTIFY（0x16），等待 APP 最长约 20 秒，可直接在写入后运行。

```powershell
dotnet run --no-build --file .\f429_app.cs -- probe
```

预期读到 IC2000 中位机、STM32F429、底板 1、节点 429、APP 1.0.0 和 24 位 UID。核对本次 APP 实际运行版本，确认 UID 和此前 Boot 返回的相同。可追加 `--uid HEX24` 要求一致。若只有 Boot 或没有可启动的镜像，APP 查询会超时，请用 Boot 的 `f429_tcp.cs` 工具执行 `probe` 检查升级状态。

## 2. 从 APP 返回 Boot

此命令会使设备复位并中断当前业务，请先确认设备空闲。仅输入本机 probe 命令返回的 UID，不带空格或 0x 前缀。

```powershell
$uid = Read-Host '请输入中位机的 24 位 UID'
dotnet run --no-build --file .\f429_app.cs -- enter-boot --uid $uid
```

工具在同一连接上先查 APP 身份并核对 UID，再发送一次 ENTER_BOOTLOADER（0x17）。收到成功应答后，工具重新连接并用 0x03 确认同一台中位机进入 Boot。整个过程不写 Flash，不发送 RUN_APP。若应答丢失，工具不会重发复位命令，请使用 Boot 工具核实设备状态。

看到 Boot 版本后，连接会关闭。有有效 APP 时，Boot 将在约 10 秒后自动启动。若准备写入下一版 APP，请提前在另一个终端完成 Boot 工具编译和 BIN、UID 准备，在这 10 秒内发起写入。若只验证闭环，等待自动启动后再次执行本工具的 `probe` 即可。修改脚本后重新执行第一步的离线测试再使用 `--no-build`。
