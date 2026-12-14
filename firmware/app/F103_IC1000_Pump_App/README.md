# F103 IC1000-Pump APP

这是 IC1000-Pump 的 CubeMX APP 工程。工程配置位于 `F103_IC1000_Pump_App.ioc`，Keil 入口是 `MDK-ARM/F103_IC1000_Pump_App.uvprojx`。

- `Core/Src/freertos.c` 在默认任务的 `USER CODE` 中调用 `IC1000_OtaInit` 和 `IC1000_OtaPoll`。
- `Core/Src/ic1000_ota.c` 接入 USART1 RS485（9600 8N1，PA8 高电平发送、低电平接收）和 USART3（115200 8N1，PC10/PC11）。两路使用 `../common/ota_app.c` 的共用 OTA 协议，并从收到请求的串口返回应答。设备为底板 16、模块 103，APP 版本 1.0.2。
- `Core/Src/main.c` 在 HAL 初始化前将 VTOR 指向 Keil 启动文件的向量表。 `MDK-ARM/ic1000_app.sct` 把向量表和镜像放在 `0x08010800`，可用 Flash 为 `0x2F800` 字节。

联调时 PB2 每 500 ms 翻转一次。两路 UART 分别使用中断接收，APP 进入 Boot 的复位动作在应答发送完成、RS485 恢复接收后执行。接入泵控制后，在 `can_enter_bootloader` 中增加设备的安全状态判定。

## 构建与验收

1. 用 Keil 打开 `MDK-ARM/F103_IC1000_Pump_App.uvprojx` 并 Rebuild。检查 MAP 的 `LR_APP` 和向量表起点为 `0x08010800`。
2. 使用 Keil 对应工具链的 `fromelf.exe --bin` 将 AXF 导出为 `IC1000-PUMP.bin`。固件清单可沿用上位机定义的 `IC1000-PUMP.bin.json` 格式，版本填写 `1.0.2`，长度和 CRC32 以本次导出的 BIN 为准。
3. 在上位机选中该文件，通过所选串口发起一键升级，观察 Flash 回读校验、RUN_APP 和 APP 版本确认。预期运行版本为 `1.0.2`，PB2 保持心跳。从仍使用旧串口配置的 APP 切换到 RS485 升级时，先复位并等待上位机接管 Boot。
4. 串口助手可以通过两路入口以 HEX 发送 `A5 5A 01 16 01 00 00 53 B0`。APP 预期返回一帧以 `A5 5A 01 96 01 1C 00` 开头的 37 字节识别应答。

CubeMX 重新生成后检查 `main.c` 和 `freertos.c` 的用户代码区。在 Keil 确认 `Application/OTA` 下仍有 `ic1000_ota.c` 和 `../../common/ota_app.c`、C Include Paths 包含 `../../common`，并继续使用 `ic1000_app.sct`。
