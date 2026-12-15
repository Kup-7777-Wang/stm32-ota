#ifndef BOOT_TARGET_H
#define BOOT_TARGET_H

#define BOOT_TARGET_CHIP         0x0107U
#define BOOT_TARGET_PROBE_REPLY  "F107_BOOT OK\r\n"
#define BOOT_TARGET_SRAM_END     0x20010000U

#define BOOT_FLASH_DEVICE_KIB   256U
#define BOOT_FLASH_START        0x08000000U
#define BOOT_FLASH_STATE_START  0x08010000U
#define BOOT_FLASH_IMAGE_START  0x08010800U
#define BOOT_FLASH_END          0x08040000U
#define BOOT_FLASH_PAGE_SIZE    0x800U

/* Only the PC-facing UART is an upgrade endpoint. */
#define BOOT_SERIAL_COUNT       1U
#define BOOT_SERIAL_PROBE_LINK  0U
#define BOOT_SERIAL_PORTS { { .uart = &huart1 } }

#endif
