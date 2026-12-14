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
- UART4 通过 BEGIN、DATA 和 END 操作镜像区。BEGIN 核对身份、APP 起址、向量和分区，先使旧记录失效再擦除，END 回读镜像并校验 CRC32。CHECK_IMAGE 保持只读。会话状态在 RAM 中，复位后可重新写入。
- 预留状态页 0x08010000 起始 24 字节保存镜像有效记录：魔术字、格式版本、镜像长度、镜像 CRC32、记录 CRC32 和提交标记。BEGIN 先清零旧提交标记并回读确认，END 校验通过后重写记录，提交标记最后编程。记录格式见 `Core/Inc/boot_record.h` 与 `protocol/v1.md`。
- F103 Bootloader 0.8.0 上电或普通复位后，在 UART4 等待 5 秒。窗口内收到可应答的命令（例如 INFO 或 ASCII 问号）会保持在 Bootloader，直到收到 RUN_APP 或再次复位。
- 等待结束后，Bootloader 校验镜像记录、范围、向量和整镜像 CRC32。校验通过则通过一次性启动标志和软复位启动 APP。校验失败则留在 Bootloader 等待串口升级。RUN_APP（0x15/0x95）也使用这一启动路径，成功应答发完后才复位。
- `tests` 目录提供主机侧模拟 Flash 测试，覆盖提交、重复 END、擦写中断、记录损坏、CRC 损坏和非法向量；测试不属于 Keil 工程。
