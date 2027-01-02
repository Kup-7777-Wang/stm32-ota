#include "boot_flash.h"
#include "stm32f4xx_hal.h"

/* RM0090, 1 MiB single bank. Only sectors 5..11 have a uniform size here.
 * Sectors 0..4 contain the loader. Sector 5 belongs to boot_record_f4.c.
 * The hardware runs on a 3.3 V supply (FLASH_VOLTAGE_RANGE_3). */
#if !defined(STM32F407xx) || BOOT_FLASH_START != 0x08000000U || \
    BOOT_FLASH_STATE_START != 0x08020000U || BOOT_FLASH_IMAGE_START != 0x08040000U || \
    BOOT_FLASH_END != 0x08100000U || BOOT_FLASH_DEVICE_KIB != 1024U || \
    BOOT_FLASH_PAGE_SIZE != 0x20000U || BOOT_TARGET_SRAM_END != 0x20020000U
#error Check the F407ZG single-bank Boot/record/APP partitions
#endif

uint16_t BootFlash_DeviceSizeKiB(void)
{
    /* STM32F405/407/415/417 use a fixed, single-bank sector map. A density
     * other than 1024 KiB will be rejected before any erase or write. */
    if (HAL_GetDEVID() != 0x413U) {
        return 0U;
    }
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
    FLASH_EraseInitTypeDef erase = {0};
    BootFlashStatus status;
    HAL_StatusTypeDef result;
    uint32_t failed_sector;
    const volatile uint32_t *flash;
    uint32_t index;

    if (offset % BOOT_FLASH_PAGE_SIZE != 0U || length % BOOT_FLASH_PAGE_SIZE != 0U) {
        return BOOT_FLASH_INVALID_ARGUMENT;
    }
    status = validate_range(offset, length);
    if (status != BOOT_FLASH_OK) {
        return status;
    }

    erase.TypeErase = FLASH_TYPEERASE_SECTORS;
    erase.Banks = FLASH_BANK_1;
    erase.Sector = FLASH_SECTOR_6 + offset / BOOT_FLASH_PAGE_SIZE;
    erase.NbSectors = length / BOOT_FLASH_PAGE_SIZE;
    erase.VoltageRange = FLASH_VOLTAGE_RANGE_3;

    if (HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_FLASH_HAL_ERROR;
    }
    /* The blocking F4 HAL flushes both ART caches after the sector erase. */
    result = HAL_FLASHEx_Erase(&erase, &failed_sector);
    if (HAL_FLASH_Lock() != HAL_OK || result != HAL_OK) {
        return BOOT_FLASH_HAL_ERROR;
    }
    flash = (const volatile uint32_t *)(uintptr_t)(BOOT_FLASH_IMAGE_START + offset);
    for (index = 0U; index < length / 4U; ++index) {
        if (flash[index] != 0xFFFFFFFFU) {
            return BOOT_FLASH_VERIFY_ERROR;
        }
    }
    return BOOT_FLASH_OK;
}

static uint16_t load_le16(const uint8_t *data)
{
    return (uint16_t)((uint16_t)data[0] | ((uint16_t)data[1] << 8));
}

BootFlashStatus BootFlash_Write(uint32_t offset, const uint8_t *data, uint32_t length)
{
    BootFlashStatus status;
    uint32_t address;
    uint32_t i;
    uint16_t expected;
    const volatile uint16_t *flash;
    uint8_t needs_write = 0U;

    if (data == 0 || ((offset | length) & 1U) != 0U) {
        return BOOT_FLASH_INVALID_ARGUMENT;
    }
    status = validate_range(offset, length);
    if (status != BOOT_FLASH_OK) {
        return status;
    }
    address = BOOT_FLASH_IMAGE_START + offset;
    flash = (const volatile uint16_t *)(uintptr_t)address;

    /* Reject conflicting retransmissions before changing any half-word.
     * A prefix successfully written before a HAL error is safe to retry. */
    for (i = 0U; i < length; i += 2U) {
        expected = load_le16(data + i);
        if (flash[i / 2U] != expected) {
            if (flash[i / 2U] != 0xFFFFU) {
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
    for (i = 0U; i < length; i += 2U) {
        expected = load_le16(data + i);
        if (flash[i / 2U] != expected &&
            HAL_FLASH_Program(FLASH_TYPEPROGRAM_HALFWORD, address + i, expected) != HAL_OK) {
            status = BOOT_FLASH_HAL_ERROR;
            break;
        }
    }
    /* Unlike erase, blocking HAL_FLASH_Program leaves old ART lines intact.
     * Flush once per DATA block even when a partial write failed. */
    FLASH_FlushCaches();
    if (HAL_FLASH_Lock() != HAL_OK || status != BOOT_FLASH_OK) {
        return BOOT_FLASH_HAL_ERROR;
    }
    for (i = 0U; i < length; i += 2U) {
        if (flash[i / 2U] != load_le16(data + i)) {
            return BOOT_FLASH_VERIFY_ERROR;
        }
    }
    return BOOT_FLASH_OK;
}
