# IC2000 中位机 F429 APP 联调

基于本板 CubeMX 工程，配合 F429_IC2000_Middle_Boot 0.9.6 测试中位机本身的网口升级。版本暂定 1.0.0。保留 CAN1 的 500 kbit/s 初始化，尚未接入下游板路由和仪器业务控制。

## 工程设置

- Keil 打开 `MDK-ARM\F429_IC2000_Middle_App.uvprojx`，使用 ARM Compiler 5，选 Rebuild。链接文件 `MDK-ARM\ic2000_middle_app.sct` 将 APP 限制在 `0x08040000–0x080FFFFF`，容量 768 KiB。普通 SRAM 从 `0x20000000` 起共 192 KiB，ETH DMA 缓冲区不用 CCM。
- main 在 HAL_Init 前按启动文件的 __Vectors 设置 VTOR。检查 Keil map 的 LR_APP 和向量表都从 `0x08040000` 开始。APP 不擦写 Boot 或状态扇区。
- After Build 以 [Keil 的 fromelf 参数](https://support.arm.com/documentation/ka003023/1-0) 从本次 AXF 导出 `MDK-ARM\F429_IC2000_Middle_App\IC2000-MIDDLE.bin`。确认构建成功、BIN 修改时间与本次一致。如果本机的 ARMCC 5 未装在 Keil 默认目录，请在 Options for Target → User → After Build 将 fromelf 路径改为实际位置。
- 不要在 Keil 中全片擦除或直接下载 APP 来做首次联调。Boot 需要通过 END 写入有效的镜像记录，才能自动启动 APP。请使用 Boot 工具发送 APP 的 BIN。
- 网络和 Boot 相同。板端 `192.168.110.200:5000`，只处理来源 `192.168.110.80` 的 TCP 请求，掩码 `255.255.255.0`。PHY 是 LAN8742，PG12 控制 PHY 复位。请在隔离的维护网络中测试。IP 与 UID 核对不提供固件来源认证。
- PA8 在 APP 中每 500 ms 翻转一次，Boot 中每 100 ms 翻转一次。LED 只能辅助判断状态，运行版本以 APP_IDENTIFY 应答为准。

## 首次升级

以下 PowerShell 命令在仓库根目录执行。完整压缩包解压后，在包含 firmware 的目录执行。需要 .NET 10 或更新版本 SDK。确认已从 Keil 导出当前 APP 的 BIN。

~~~powershell
$app = '.\firmware\app\F429_IC2000_Middle_App'
$client = "$app\tests\tcp\f429_app.cs"
$boot = '.\firmware\bootloader\F429_IC2000_Middle_Boot\tests\tcp\f429_tcp.cs'
$bin = "$app\MDK-ARM\F429_IC2000_Middle_App\IC2000-MIDDLE.bin"
Get-Item -LiteralPath $bin | Select-Object FullName,Length,LastWriteTime
dotnet run --file $client -- self-test
dotnet run --file $boot -- probe
~~~

核对底板 1、节点 429、Boot 0.9.6、1024 KiB。仅有 Boot 且 APP 区全空时应返回 APP_STATUS 20。复制 24 位 UID，再预检当前 BIN。

~~~powershell
$uid = Read-Host '输入本机 Boot 返回的 24 位 UID'
dotnet run --no-build --file $boot -- check $bin --uid $uid
~~~

确认板卡、文件以及预检结果正确后再运行下一段。write 会使旧记录失效并擦写 APP，供电中断后需从头升级。`--version` 应与实际编译版本相同，修改固件版本时须同步更改这里的值。

~~~powershell
dotnet run --no-build --file $boot -- write $bin --uid $uid --version 1.0.0
if ($LASTEXITCODE -eq 0) {
    dotnet run --no-build --file $client -- probe --uid $uid
}
~~~

预期提交后返回 APP_STATUS 0。Boot 在释放连接约 10 秒后启动有效 APP，网口重新初始化。APP 工具等待最多约 20 秒，读到相同 UID、APP 1.0.0 后确认通过。不要在等待自动启动时持续发送 Boot 识别命令，否则会反复延长启动窗口。

## 从 APP 返回 Boot

以下命令会触发软件复位。先确认设备处于空闲状态。命令再次识别 APP，核对底板、节点和 UID，发送 0x17，并重新连接验证相同 UID 的 Boot 0x03 应答。工具不发送擦写命令。

~~~powershell
dotnet run --no-build --file $client -- enter-boot --uid $uid
if ($LASTEXITCODE -eq 0) {
    dotnet run --no-build --file $client -- probe --uid $uid
}
~~~

只做回环测试时，设备会自动从 Boot 返回现有 APP。要直接更新下一版时，提前准备好新 BIN 和正确版本号，执行 enter-boot 后，在约 10 秒的窗口内执行 write。若超时且已返回 APP，请重新进入 Boot。更多用法见 [APP 工具说明](tests/tcp/README.md)。

## 集成与维护

- 复用 `firmware/app/common/ota_app.c` 和 `ota_app.h`。无需复制 IC1000 业务代码，也无需在本工程引用串口轮询适配层。每个 TCP 连接有独立解析器，适配多帧与跨网络分片。TCP 半帧超时为 2 秒，首帧等待 3 秒，随后空闲 30 秒释放。
- `Core/Inc/ic2000_middle_ota.h` 配置 APP 版本、服务端口和允许的 PC 地址。`Core/Src/ic2000_middle_ota.c` 从芯片读取实际 UID 与 Flash 容量。0x16 查询不会复位。0x17 校验底板、节点及 UID，并等待应答发完后软件复位。普通复位直接进入现有 Boot 的握手窗口，无需写入 RUN_APP 标志。
- 目前是空载联调 APP。接入真实业务后，在 `can_enter_bootloader()` 中加入仪器空闲判定和停机准备，未就绪时返回 false。当前版本仅检查容量，不执行阀、泵或电源控制。
- 如果重新生成 CubeMX，请复查 Application/OTA 组、../../common 包含目录、scatter、BIN 导出和 LAN8742 驱动只编译一次。保留 LWIP/App/lwip.c、LWIP/Target/ethernetif.c 及 lwipopts.h 的链路重连、中断收发、超时及锁配置。FreeRTOS 默认任务栈 1536 words，堆 40960 字节，HAL 时基 TIM14。
- tests/network 下的 run_tests.ps1 可用 MSVC 运行网络回放。测试桩不加入 Keil 工程。离线测试不代替 PHY、Flash 和物理复位验证。
