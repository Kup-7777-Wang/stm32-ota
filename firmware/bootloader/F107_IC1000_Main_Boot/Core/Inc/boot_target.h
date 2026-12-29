#ifndef BOOT_TARGET_H
#define BOOT_TARGET_H

#define BOOT_TARGET_CHIP         0x0107U
#define BOOT_TARGET_PROBE_REPLY  "F107_BOOT OK\r\n"
#define BOOT_TARGET_SRAM_END     0x20010000U
#define BOOT_TARGET_VERSION_PATCH 4U
#define BOOT_UPGRADE_BLOCK_SIZE   512U

#define BOOT_FLASH_DEVICE_KIB   256U
#define BOOT_FLASH_START        0x08000000U
#define BOOT_FLASH_STATE_START  0x08010000U
#define BOOT_FLASH_IMAGE_START  0x08010800U
#define BOOT_FLASH_END          0x08040000U
#define BOOT_FLASH_PAGE_SIZE    0x800U

/* USART1 handles local OTA and addressed requests for the USART3 bus. */
#define BOOT_SERIAL_COUNT       2U
#define BOOT_SERIAL_PROBE_LINK  0U
#define BOOT_SERIAL_ROUTE_LINK  0U
#define BOOT_GATEWAY_BUS_LINK   1U
/* PD10 drives MAX485 DE and /RE through an inverting optocoupler. */
#define BOOT_SERIAL_PORTS { \
    { .uart = &huart1 }, \
    { .uart = &huart3, .direction_port = USART3_EN_GPIO_Port, .direction_pin = USART3_EN_Pin, \
      .direction_rx_level = GPIO_PIN_SET } \
}

#endif
