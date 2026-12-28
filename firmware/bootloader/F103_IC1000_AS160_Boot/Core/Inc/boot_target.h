#ifndef BOOT_TARGET_H
#define BOOT_TARGET_H

#define BOOT_TARGET_CHIP         0x0103U
#define BOOT_TARGET_PROBE_REPLY  "IC1000_AS160_BOOT OK\r\n"
#define BOOT_TARGET_SRAM_END     0x2000C000U
#define BOOT_TARGET_VERSION_PATCH 4U
#define BOOT_UPGRADE_BLOCK_SIZE   512U

#define BOOT_FLASH_DEVICE_KIB   256U
#define BOOT_FLASH_START        0x08000000U
#define BOOT_FLASH_STATE_START  0x08010000U
#define BOOT_FLASH_IMAGE_START  0x08010800U
#define BOOT_FLASH_END          0x08040000U
#define BOOT_FLASH_PAGE_SIZE    0x800U

/* UART4 serves the PC directly. USART1 receives addressed OTA on the RS485 bus. */
#define BOOT_SERIAL_COUNT                2U
#define BOOT_SERIAL_PROBE_LINK           0U
#define BOOT_SERIAL_ROUTE_LINK           1U
#define BOOT_SERIAL_ROUTE_ADDRESSED_ONLY
#define BOOT_SERIAL_PORTS { \
    { .uart = &huart4 }, \
    { .uart = &huart1, .direction_port = USART1_EN_GPIO_Port, .direction_pin = USART1_EN_Pin, \
      .direction_rx_level = GPIO_PIN_SET } \
}

/* ISO-TP normal physical addressing, gateway 0xF1 and AS160 node 0x6D. */
#define BOOT_CAN_REQUEST_ID      0x18DA6DF1U
#define BOOT_CAN_REPLY_ID        0x18DAF16DU

/* Forward the UART4 OTA envelope for Tigger (board 10, node 110). */
#define BOOT_CAN_RELAY_BOARD     BOOT_BOARD_IC1000_AS160_SAMPLER
#define BOOT_CAN_RELAY_NODE      110U
#define BOOT_CAN_RELAY_TX_ID     0x18DA6E6DU
#define BOOT_CAN_RELAY_RX_ID     0x18DA6D6EU

#endif
