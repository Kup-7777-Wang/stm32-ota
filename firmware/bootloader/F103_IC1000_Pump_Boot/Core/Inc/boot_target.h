#ifndef BOOT_TARGET_H
#define BOOT_TARGET_H

#define BOOT_TARGET_CHIP         0x0103U
#define BOOT_TARGET_VERSION_PATCH 1U
#define BOOT_TARGET_PROBE_REPLY  "F103_BOOT OK\r\n"
#define BOOT_TARGET_SRAM_END     0x2000C000U

#define BOOT_FLASH_DEVICE_KIB   256U
#define BOOT_FLASH_START        0x08000000U
#define BOOT_FLASH_STATE_START  0x08010000U
#define BOOT_FLASH_IMAGE_START  0x08010800U
#define BOOT_FLASH_END          0x08040000U
#define BOOT_FLASH_PAGE_SIZE    0x800U

#define BOOT_SERIAL_COUNT       2U
#define BOOT_SERIAL_PROBE_LINK  1U
#define BOOT_SERIAL_ROUTE_LINK  0U
#define BOOT_SERIAL_PORTS { \
    { .uart = &huart1, .direction_port = USART1_EN_GPIO_Port, .direction_pin = USART1_EN_Pin }, \
    { .uart = &huart3 } \
}

#endif
