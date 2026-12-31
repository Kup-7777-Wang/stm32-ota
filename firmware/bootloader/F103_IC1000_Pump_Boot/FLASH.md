# F103 Bootloader Flash 分区

当前硬件目标是 STM32F103RC，256 KiB 片内 Flash，每页 2 KiB。地址表使用左闭右开区间。 [ST PM0075](https://www.st.com/resource/en/programming_manual/pm0075-stm32f10xxx-flash-memory-microcontrollers-stmicroelectronics.pdf)

| 区域 | 起始地址 | 结束地址（不含） | 容量 |
|---|---:|---:|---:|
| Bootloader | 0x08000000 | 0x08010000 | 64 KiB |
| 预留升级状态区 | 0x08010000 | 0x08010800 | 2 KiB |
| 镜像区 | 0x08010800 | 0x08040000 | 190 KiB |

APP 的 Keil IROM1 Start 为 0x08010800，Size 为 0x2F800。APP 将中断向量表定位到 0x08010800。

Keil 使用 MDK-ARM/bootloader_flash.sct，把代码及 RAM 初始化数据的整个 Flash 装载区限制为 64 KiB。CubeMX 重新生成工程后，在 Keil 的 Linker 配置中确认仍引用该文件，并核对是否包含 boot_flash.c。Keil 构建的 .map 中，LR_IROM1 的 Max 应为 0x10000。 [Keil Arm Linker](https://www.keil.com/support/man/docs/uv4/uv4_dg_adsld.asp)

## Flash 驱动

- BootFlash_Read、BootFlash_Erase、BootFlash_Write 的偏移从镜像区起点计算。芯片报告的容量须为 256 KiB。
- 擦除按 2 KiB 页执行，并回读检查。写入按 2 字节半字执行。重复写入相同内容会跳过该半字，冲突的半字会在写入前报错并要求先擦除。
- 写入后回读半字。HAL 编程失败可能发生在块中途，下一次可用同样的偏移和数据重试。驱动按 Bootloader 单任务调用约定使用。
- BEGIN 核对身份、APP 起址、向量和分区，先使旧记录失效再擦除；DATA 写入镜像，END 回读并校验 CRC32。CHECK_IMAGE 保持只读。会话状态在 RAM 中，复位后可重新写入。
- 状态页 0x08010000 的 v1 记录占 24 字节。43 字节 BEGIN 携带 APP 版本，END 生成 28 字节 v2 记录。两种格式均先清零原记录的提交标记并回读确认，END 校验通过后重写记录，最后写入提交标记。详见 [boot_record.h](../common/boot_record.h) 与 [协议文档](../../../protocol/v1.md)。
- `tests` 目录提供主机侧模拟 Flash 测试，覆盖持久化记录、异常擦写、镜像校验和两路串口之间的升级会话隔离。

## IC1000-PUMP 串口

| 入口 | 参数 | 引脚 | 握手 |
|---|---|---|---|
| USART1，IC 主机 RS485 | 9600 8N1 | PA9 TX、PA10 RX、PA8 EN | OTA 二进制帧 |
| USART3，直连调试 | 115200 8N1 | PC10 TX、PC11 RX | OTA 二进制帧或 ASCII `?` |

PA8 默认低电平接收，发送应答时拉高，最后一个停止位发完后恢复低电平。两路分别解析接收数据，应答沿对应入口返回。成功执行 BEGIN 的入口负责该次写入，另一入口仍可读取设备信息，其升级写入请求返回忙（状态 7）。

上电或普通复位后等待握手 5 秒。IDENTIFY_BOARD 会锁定 Bootloader。泵板自 0.9.3 支持 APP_STATUS（0x19/0x99），只读查询保持原有计时或锁定状态。等待结束时，若镜像记录、向量和 CRC32 校验通过，则以一次性标志和软复位启动 APP。RUN_APP（0x15/0x95）也使用这条启动路径，成功应答发完后才复位。

RS485 侧沿用现有 OTA v1 帧。IC 主机执行透传时，要保证它与目标泵板之间的升级帧只到达选定板子。若总线有多个 Boot 节点，需由系统提供隔离或寻址。
