# IC1000 主控板 APP

CubeMX 工程为 `F107_IC1000_Main_App.ioc`，Keil 工程为 `MDK-ARM/F107_IC1000_Main_App.uvprojx`。主控板用 STM32F107VCT6，APP 版本从 1.0.0 起。

- FreeRTOS 默认任务调用 `IC1000_MainOtaInit` 和 `IC1000_MainOtaPoll`。板级代码处理 USART1 接收和 PE2 心跳，共用 `../common/ota_app.c` 解析 OTA 请求。
- USART1（PA9/PA10）使用 115200 8N1。APP 报告芯片 `0x0107`、仪器 `0x0003`、角色 `0x0004`、底板 9、节点 107 和芯片 UID。
- `APP_IDENTIFY`（0x16）返回 APP 版本。`ENTER_BOOTLOADER`（0x17）核对底板、节点和 UID，应答发完后复位。接入运行期控制及下游任务时，在 `can_enter_bootloader` 中加入相应的状态判定。
- PE2 每 500 ms 翻转一次。USART3 保持 CubeMX 的 485 初始化，用于后续下游转发。

## 构建与联调

1. 在 Keil 重建 APP。MAP 的 `LR_APP` 和 `__Vectors` 应从 `0x08010800` 开始，镜像区最大 `0x2F800` 字节。构建后自动导出 `MDK-ARM/F107_IC1000_Main_App/IC1000-HOST.bin`。
2. 用 F107 Bootloader 写入新 BIN，再启动 APP。看到 PE2 慢闪后，可用串口助手以 HEX 发送 `A5 5A 01 16 01 00 00 53 B0`，预期收到以 `A5 5A 01 96 01 1C 00` 开头的 37 字节应答。
3. 在上位机选择「IC1000-主控板」，重新执行一次「升级主控板」，验证 APP 应答进入 Boot，升级完成后上位机读回 APP 版本 1.0.0。
