#ifndef BOOT_FLASH_H
#define BOOT_FLASH_H

#include <stdint.h>
#include "boot_target.h"

#define BOOT_FLASH_IMAGE_END    BOOT_FLASH_END
#define BOOT_FLASH_IMAGE_SIZE   (BOOT_FLASH_IMAGE_END - BOOT_FLASH_IMAGE_START)

typedef enum {
    BOOT_FLASH_OK = 0,
    BOOT_FLASH_INVALID_ARGUMENT,
    BOOT_FLASH_OUT_OF_RANGE,
    BOOT_FLASH_WRONG_DEVICE,
    BOOT_FLASH_ERASE_REQUIRED,
    BOOT_FLASH_HAL_ERROR,
    BOOT_FLASH_VERIFY_ERROR
} BootFlashStatus;

uint16_t BootFlash_DeviceSizeKiB(void);

/* Offsets are relative to BOOT_FLASH_IMAGE_START. Use one Bootloader task. */
BootFlashStatus BootFlash_Read(uint32_t offset, uint8_t *data, uint32_t length);
BootFlashStatus BootFlash_Erase(uint32_t offset, uint32_t length);
BootFlashStatus BootFlash_Write(uint32_t offset, const uint8_t *data, uint32_t length);

#endif
