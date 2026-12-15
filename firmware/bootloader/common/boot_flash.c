#include "boot_flash.h"
#include "stm32f1xx_hal.h"

#if FLASH_PAGE_SIZE != BOOT_FLASH_PAGE_SIZE
#error Bootloader partition map requires 2 KiB Flash pages
#endif

#if ((BOOT_FLASH_STATE_START - BOOT_FLASH_START) % BOOT_FLASH_PAGE_SIZE) != 0U || \
    ((BOOT_FLASH_IMAGE_END - BOOT_FLASH_START) % BOOT_FLASH_PAGE_SIZE) != 0U || \
    (BOOT_FLASH_END - BOOT_FLASH_START) != (BOOT_FLASH_DEVICE_KIB * 1024U) || \
    BOOT_FLASH_STATE_START <= BOOT_FLASH_START || \
    (BOOT_FLASH_IMAGE_START - BOOT_FLASH_STATE_START) != BOOT_FLASH_PAGE_SIZE || \
    BOOT_FLASH_IMAGE_END <= BOOT_FLASH_IMAGE_START
#error Invalid Flash partition map
#endif

uint16_t BootFlash_DeviceSizeKiB(void)
{
    return *(const volatile uint16_t *)(uintptr_t)FLASHSIZE_BASE;
}

static BootFlashStatus validate_range(uint32_t offset, uint32_t length)
{
    if (length == 0U) {
        return BOOT_FLASH_INVALID_ARGUMENT;
    }
    if (offset >= BOOT_FLASH_IMAGE_SIZE || length > BOOT_FLASH_IMAGE_SIZE - offset) {
        return BOOT_FLASH_OUT_OF_RANGE;
    }
    if (BootFlash_DeviceSizeKiB() != BOOT_FLASH_DEVICE_KIB) {
        return BOOT_FLASH_WRONG_DEVICE;
    }
    return BOOT_FLASH_OK;
}

static uint16_t flash_half_word(uint32_t address)
{
    return *(const volatile uint16_t *)(uintptr_t)address;
}

static uint16_t image_half_word(const uint8_t *data)
{
    return (uint16_t)((uint16_t)data[0] | ((uint16_t)data[1] << 8));
}

static BootFlashStatus lock_after(BootFlashStatus status)
{
    if (HAL_FLASH_Lock() != HAL_OK && status == BOOT_FLASH_OK) {
        return BOOT_FLASH_HAL_ERROR;
    }
    return status;
}

BootFlashStatus BootFlash_Read(uint32_t offset, uint8_t *data, uint32_t length)
{
    BootFlashStatus status;
    const volatile uint8_t *flash;
    uint32_t index;

    if (data == 0) {
        return BOOT_FLASH_INVALID_ARGUMENT;
    }
    status = validate_range(offset, length);
    if (status != BOOT_FLASH_OK) {
        return status;
    }

    flash = (const volatile uint8_t *)(uintptr_t)(BOOT_FLASH_IMAGE_START + offset);
    for (index = 0U; index < length; ++index) {
        data[index] = flash[index];
    }
    return BOOT_FLASH_OK;
}

BootFlashStatus BootFlash_Erase(uint32_t offset, uint32_t length)
{
    BootFlashStatus status;
    FLASH_EraseInitTypeDef erase = {0};
    uint32_t failed_page;
    uint32_t index;

    if ((offset % BOOT_FLASH_PAGE_SIZE) != 0U || (length % BOOT_FLASH_PAGE_SIZE) != 0U) {
        return BOOT_FLASH_INVALID_ARGUMENT;
    }
    status = validate_range(offset, length);
    if (status != BOOT_FLASH_OK) {
        return status;
    }

    erase.TypeErase = FLASH_TYPEERASE_PAGES;
    erase.Banks = FLASH_BANK_1;
    erase.PageAddress = BOOT_FLASH_IMAGE_START + offset;
    erase.NbPages = length / BOOT_FLASH_PAGE_SIZE;

    if (HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_FLASH_HAL_ERROR;
    }
    status = HAL_FLASHEx_Erase(&erase, &failed_page) == HAL_OK ? BOOT_FLASH_OK : BOOT_FLASH_HAL_ERROR;
    status = lock_after(status);
    if (status != BOOT_FLASH_OK) {
        return status;
    }

    for (index = 0U; index < length; index += 2U) {
        if (flash_half_word(erase.PageAddress + index) != 0xFFFFU) {
            return BOOT_FLASH_VERIFY_ERROR;
        }
    }
    return BOOT_FLASH_OK;
}

BootFlashStatus BootFlash_Write(uint32_t offset, const uint8_t *data, uint32_t length)
{
    BootFlashStatus status;
    uint32_t address;
    uint32_t index;
    uint16_t previous;
    uint16_t expected;
    uint8_t needs_write = 0U;

    if (data == 0 || ((offset | length) & 1U) != 0U) {
        return BOOT_FLASH_INVALID_ARGUMENT;
    }
    status = validate_range(offset, length);
    if (status != BOOT_FLASH_OK) {
        return status;
    }

    address = BOOT_FLASH_IMAGE_START + offset;
    /* Check the whole request before programming any half-word. */
    for (index = 0U; index < length; index += 2U) {
        previous = flash_half_word(address + index);
        expected = image_half_word(data + index);
        if (previous != expected) {
            if (previous != 0xFFFFU) {
                return BOOT_FLASH_ERASE_REQUIRED;
            }
            needs_write = 1U;
        }
    }
    if (needs_write == 0U) {
        return BOOT_FLASH_OK;
    }
    if (HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_FLASH_HAL_ERROR;
    }

    for (index = 0U; index < length; index += 2U) {
        expected = image_half_word(data + index);
        if (flash_half_word(address + index) == expected) {
            continue;
        }
        if (HAL_FLASH_Program(FLASH_TYPEPROGRAM_HALFWORD, address + index, expected) != HAL_OK) {
            status = BOOT_FLASH_HAL_ERROR;
            break;
        }
        if (flash_half_word(address + index) != expected) {
            status = BOOT_FLASH_VERIFY_ERROR;
            break;
        }
    }
    return lock_after(status);
}
