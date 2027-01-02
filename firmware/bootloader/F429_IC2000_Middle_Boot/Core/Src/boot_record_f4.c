#include "boot_record.h"
#include "boot_flash.h"
#include "stm32f4xx_hal.h"

/* Same little-endian v1/v2 bytes as common/boot_record.c. The F429 can
 * program the final CMIT word in one aligned operation at 3.3 V. */
#define RECORD_MAGIC          0x544F4F42U
#define RECORD_COMMIT_MARKER  0x54494D43U
#define RECORD_ERASED_WORD    0xFFFFFFFFU
#define RECORD_V1_WORDS       4U    /* body before CRC and CMIT */
#define RECORD_V2_WORDS       5U
#define RECORD_MAX_WORDS      (RECORD_V2_WORDS + 2U)

static const volatile uint32_t *const state =
    (const volatile uint32_t *)(uintptr_t)BOOT_FLASH_STATE_START;

static uint32_t body_words(uint16_t format)
{
    return format == BOOT_RECORD_FORMAT_VERSIONED ? RECORD_V2_WORDS : RECORD_V1_WORDS;
}

static uint32_t record_crc32(const uint32_t *body, uint32_t words)
{
    const uint8_t *bytes = (const uint8_t *)body;
    uint32_t crc = 0xFFFFFFFFU;
    uint32_t i;
    unsigned bit;

    for (i = 0U; i < words * 4U; ++i) {
        crc ^= bytes[i];
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (crc >> 1) ^ ((crc & 1U) == 0U ? 0U : 0xEDB88320U);
        }
    }
    return crc ^ 0xFFFFFFFFU;
}

static uint8_t blank_words(uint32_t count)
{
    uint32_t i;
    for (i = 0U; i < count; ++i) {
        if (state[i] != RECORD_ERASED_WORD) {
            return 0U;
        }
    }
    return 1U;
}

/* A previous product may have used sector 5 for calibration or parameters.
 * All writes by this Boot are confined to the first 28 bytes. Check the rest
 * before retiring an old APP and again before erasing the record sector. */
static uint8_t record_sector_available(void)
{
    uint32_t i;
    for (i = RECORD_MAX_WORDS; i < BOOT_FLASH_PAGE_SIZE / 4U; ++i) {
        if (state[i] != RECORD_ERASED_WORD) {
            return 0U;
        }
    }
    return 1U;
}

static BootRecordStatus erase_record(void)
{
    FLASH_EraseInitTypeDef erase = {0};
    HAL_StatusTypeDef result;
    uint32_t failed_sector;

    erase.TypeErase = FLASH_TYPEERASE_SECTORS;
    erase.Banks = FLASH_BANK_1;
    erase.Sector = FLASH_SECTOR_5;
    erase.NbSectors = 1U;
    erase.VoltageRange = FLASH_VOLTAGE_RANGE_3;

    if (!record_sector_available() || HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    result = HAL_FLASHEx_Erase(&erase, &failed_sector);
    /* The F4 HAL resets ART caches at the end of the blocking erase. */
    if (HAL_FLASH_Lock() != HAL_OK || result != HAL_OK ||
        !blank_words(BOOT_FLASH_PAGE_SIZE / 4U)) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    return BOOT_RECORD_OK;
}

/* Only BEGIN may clear a non-blank word, by writing zero to the old marker. */
static BootRecordStatus program_words(uint32_t first, const uint32_t *data, uint32_t count)
{
    uint32_t i;
    uint32_t address;
    HAL_StatusTypeDef result = HAL_OK;

    if (first >= RECORD_MAX_WORDS || count > RECORD_MAX_WORDS - first ||
        HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    for (i = 0U; i < count; ++i) {
        if (state[first + i] == data[i]) {
            continue;
        }
        if (state[first + i] != RECORD_ERASED_WORD && data[i] != 0U) {
            result = HAL_ERROR;
            break;
        }
        address = BOOT_FLASH_STATE_START + 4U * (first + i);
        result = HAL_FLASH_Program(FLASH_TYPEPROGRAM_WORD, address, data[i]);
        if (result != HAL_OK) {
            break;
        }
    }
    FLASH_FlushCaches();
    if (HAL_FLASH_Lock() != HAL_OK || result != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    for (i = 0U; i < count; ++i) {
        if (state[first + i] != data[i]) {
            return BOOT_RECORD_FLASH_ERROR;
        }
    }
    return BOOT_RECORD_OK;
}

BootRecordStatus BootRecord_Read(BootRecordInfo *info)
{
    uint32_t raw[RECORD_MAX_WORDS];
    uint32_t count;
    uint32_t i;
    uint16_t format;

    if (info == 0) {
        return BOOT_RECORD_BAD_ARGUMENT;
    }
    info->image_size = 0U;
    info->image_crc32 = 0U;
    info->app_version = 0U;

    if (BootFlash_DeviceSizeKiB() != BOOT_FLASH_DEVICE_KIB) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    if (blank_words(RECORD_MAX_WORDS)) {
        return BOOT_RECORD_NONE;
    }
    for (i = 0U; i < RECORD_MAX_WORDS; ++i) {
        raw[i] = state[i];
    }
    format = (uint16_t)raw[1];
    count = body_words(format);
    if (raw[0] != RECORD_MAGIC ||
        (format != BOOT_RECORD_FORMAT && format != BOOT_RECORD_FORMAT_VERSIONED) ||
        raw[count] != record_crc32(raw, count)) {
        return BOOT_RECORD_CORRUPT;
    }
    switch (raw[count + 1U]) {
    case RECORD_COMMIT_MARKER:
        info->image_size = raw[2];
        info->image_crc32 = raw[3];
        if (format == BOOT_RECORD_FORMAT_VERSIONED) {
            info->app_version = BOOT_APP_VERSION_KNOWN | (raw[4] & BOOT_APP_VERSION_MASK);
        }
        return BOOT_RECORD_OK;
    case RECORD_ERASED_WORD:
    case 0U:
        return BOOT_RECORD_NONE;
    default:
        return BOOT_RECORD_CORRUPT;
    }
}

BootRecordStatus BootRecord_Invalidate(void)
{
    uint32_t zero = 0U;
    uint32_t marker;

    if (BootFlash_DeviceSizeKiB() != BOOT_FLASH_DEVICE_KIB || !record_sector_available()) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    if (blank_words(RECORD_MAX_WORDS)) {
        return BOOT_RECORD_OK;
    }
    /* Use the old format even when the next image changes record format.
     * A readback mismatch must stop BEGIN before any APP sector is erased. */
    marker = body_words((uint16_t)state[1]) + 1U;
    if (state[marker] == 0U) {
        return BOOT_RECORD_OK;
    }
    return program_words(marker, &zero, 1U);
}

BootRecordStatus BootRecord_Commit(const BootRecordInfo *info)
{
    uint32_t body[RECORD_V2_WORDS + 1U];
    uint32_t commit = RECORD_COMMIT_MARKER;
    uint32_t count;
    uint16_t format;
    BootRecordInfo check;

    if (info == 0 || info->image_size == 0U || info->image_size > BOOT_FLASH_IMAGE_SIZE ||
        (info->app_version != 0U &&
         (info->app_version & ~BOOT_APP_VERSION_MASK) != BOOT_APP_VERSION_KNOWN)) {
        return BOOT_RECORD_BAD_ARGUMENT;
    }
    if (BootFlash_DeviceSizeKiB() != BOOT_FLASH_DEVICE_KIB) {
        return BOOT_RECORD_FLASH_ERROR;
    }

    format = info->app_version == 0U ? BOOT_RECORD_FORMAT : BOOT_RECORD_FORMAT_VERSIONED;
    count = body_words(format);
    body[0] = RECORD_MAGIC;
    body[1] = 0xFFFF0000U | format;
    body[2] = info->image_size;
    body[3] = info->image_crc32;
    if (format == BOOT_RECORD_FORMAT_VERSIONED) {
        body[4] = info->app_version | 0xFF000000U;
    }
    body[count] = record_crc32(body, count);

    /* Verify the entire body including its CRC before programming CMIT. */
    if (erase_record() != BOOT_RECORD_OK ||
        program_words(0U, body, count + 1U) != BOOT_RECORD_OK ||
        program_words(count + 1U, &commit, 1U) != BOOT_RECORD_OK ||
        BootRecord_Read(&check) != BOOT_RECORD_OK ||
        check.image_size != info->image_size || check.image_crc32 != info->image_crc32 ||
        check.app_version != info->app_version) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    return BOOT_RECORD_OK;
}
