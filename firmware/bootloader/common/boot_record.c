#include "boot_record.h"
#include "boot_flash.h"
#include "stm32f1xx_hal.h"

#define RECORD_MAGIC          0x544F4F42U /* "BOOT" */
#define RECORD_COMMIT_MARKER  0x54494D43U /* "CMIT" */
#define RECORD_ERASED_WORD    0xFFFFFFFFU

#define RECORD_V1_BODY_SIZE   16U
#define RECORD_V2_BODY_SIZE   20U
#define RECORD_VERSION_OFFSET 16U
#define RECORD_MAX_SIZE       (RECORD_V2_BODY_SIZE + 8U)

/* The body CRC immediately follows the selected body. CMIT follows the CRC. */
static uint32_t record_body_size(uint16_t format)
{
    return format == BOOT_RECORD_FORMAT_VERSIONED ? RECORD_V2_BODY_SIZE : RECORD_V1_BODY_SIZE;
}

static uint16_t load_le16(const uint8_t *input)
{
    return (uint16_t)((uint16_t)input[0] | ((uint16_t)input[1] << 8));
}

static uint32_t load_le32(const uint8_t *input)
{
    return (uint32_t)load_le16(input) | ((uint32_t)load_le16(input + 2U) << 16);
}

static void store_le16(uint8_t *output, uint16_t value)
{
    output[0] = (uint8_t)value;
    output[1] = (uint8_t)(value >> 8);
}

static void store_le32(uint8_t *output, uint32_t value)
{
    store_le16(output, (uint16_t)value);
    store_le16(output + 2U, (uint16_t)(value >> 16));
}

static uint32_t record_crc32(const uint8_t *data, uint32_t size)
{
    uint32_t crc = 0xFFFFFFFFU;
    uint32_t index;
    unsigned bit;

    for (index = 0U; index < size; ++index) {
        crc ^= data[index];
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (crc >> 1) ^ ((crc & 1U) == 0U ? 0U : 0xEDB88320U);
        }
    }
    return crc ^ 0xFFFFFFFFU;
}

static uint8_t record_byte(uint32_t offset)
{
    return *(const volatile uint8_t *)(uintptr_t)(BOOT_FLASH_STATE_START + offset);
}

static uint16_t record_half_word(uint32_t offset)
{
    return *(const volatile uint16_t *)(uintptr_t)(BOOT_FLASH_STATE_START + offset);
}

static uint8_t record_is_blank(void)
{
    uint32_t index;

    for (index = 0U; index < RECORD_MAX_SIZE; ++index) {
        if (record_byte(index) != 0xFFU) {
            return 0U;
        }
    }
    return 1U;
}

/* Programs half words that still hold 0xFF and verifies every programmed value. */
static BootRecordStatus record_program(uint32_t offset, const uint8_t *data, uint32_t length)
{
    uint32_t index;
    uint16_t expected;

    if (HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    for (index = 0U; index < length; index += 2U) {
        expected = load_le16(data + index);
        if (record_half_word(offset + index) == expected) {
            continue;
        }
        if (record_half_word(offset + index) != 0xFFFFU ||
            HAL_FLASH_Program(FLASH_TYPEPROGRAM_HALFWORD,
                              BOOT_FLASH_STATE_START + offset + index, expected) != HAL_OK ||
            record_half_word(offset + index) != expected) {
            (void)HAL_FLASH_Lock();
            return BOOT_RECORD_FLASH_ERROR;
        }
    }
    if (HAL_FLASH_Lock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    return BOOT_RECORD_OK;
}

/* Programs half words by clearing bits only. Used to retire a commit marker
 * that already holds non-0xFF data. */
static BootRecordStatus record_program_clear(uint32_t offset, const uint8_t *data, uint32_t length)
{
    uint32_t index;
    uint16_t current;
    uint16_t expected;

    if (HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    for (index = 0U; index < length; index += 2U) {
        current = record_half_word(offset + index);
        expected = load_le16(data + index);
        if (current == expected) {
            continue;
        }
        if ((current & expected) != expected ||
            HAL_FLASH_Program(FLASH_TYPEPROGRAM_HALFWORD,
                              BOOT_FLASH_STATE_START + offset + index, expected) != HAL_OK ||
            record_half_word(offset + index) != expected) {
            (void)HAL_FLASH_Lock();
            return BOOT_RECORD_FLASH_ERROR;
        }
    }
    if (HAL_FLASH_Lock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    return BOOT_RECORD_OK;
}

static BootRecordStatus record_erase(void)
{
    FLASH_EraseInitTypeDef erase = {0};
    uint32_t failed_page = 0U;
    uint32_t index;
    HAL_StatusTypeDef hal;

    if (HAL_FLASH_Unlock() != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    erase.TypeErase = FLASH_TYPEERASE_PAGES;
    erase.Banks = FLASH_BANK_1;
    erase.PageAddress = BOOT_FLASH_STATE_START;
    erase.NbPages = 1U;
    hal = HAL_FLASHEx_Erase(&erase, &failed_page);
    if (HAL_FLASH_Lock() != HAL_OK || hal != HAL_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    for (index = 0U; index < RECORD_MAX_SIZE; ++index) {
        if (record_byte(index) != 0xFFU) {
            return BOOT_RECORD_FLASH_ERROR;
        }
    }
    return BOOT_RECORD_OK;
}

BootRecordStatus BootRecord_Read(BootRecordInfo *info)
{
    uint8_t raw[RECORD_MAX_SIZE];
    uint16_t format;
    uint32_t body_size;
    uint32_t index;

    if (info == 0) {
        return BOOT_RECORD_BAD_ARGUMENT;
    }
    info->image_size = 0U;
    info->image_crc32 = 0U;
    info->app_version = 0U;

    for (index = 0U; index < RECORD_MAX_SIZE; ++index) {
        raw[index] = record_byte(index);
    }
    if (record_is_blank()) {
        return BOOT_RECORD_NONE;
    }
    format = load_le16(raw + 4U);
    body_size = record_body_size(format);
    if (load_le32(raw) != RECORD_MAGIC ||
        (format != BOOT_RECORD_FORMAT && format != BOOT_RECORD_FORMAT_VERSIONED) ||
        load_le32(raw + body_size) != record_crc32(raw, body_size)) {
        return BOOT_RECORD_CORRUPT;
    }

    switch (load_le32(raw + body_size + 4U)) {
    case RECORD_COMMIT_MARKER:
        info->image_size = load_le32(raw + 8U);
        info->image_crc32 = load_le32(raw + 12U);
        if (format == BOOT_RECORD_FORMAT_VERSIONED) {
            info->app_version = BOOT_APP_VERSION_KNOWN |
                                (load_le32(raw + RECORD_VERSION_OFFSET) & BOOT_APP_VERSION_MASK);
        }
        return BOOT_RECORD_OK;
    case RECORD_ERASED_WORD:
    case 0x00000000U:
        /* Body was written but never committed, or retired by a new BEGIN. */
        return BOOT_RECORD_NONE;
    default:
        return BOOT_RECORD_CORRUPT;
    }
}

BootRecordStatus BootRecord_Invalidate(void)
{
    static const uint8_t zeros[4] = {0U, 0U, 0U, 0U};
    BootRecordInfo info;
    BootRecordStatus status;

    if (record_is_blank()) {
        return BOOT_RECORD_OK;
    }

    /* Invalidate the old format's marker, even when BEGIN changes formats. */
    status = record_program_clear(record_body_size(record_half_word(4U)) + 4U, zeros, sizeof(zeros));
    if (status != BOOT_RECORD_OK) {
        return status;
    }
    /* Readback must no longer report a committed image. */
    if (BootRecord_Read(&info) == BOOT_RECORD_OK) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    return BOOT_RECORD_OK;
}

BootRecordStatus BootRecord_Commit(const BootRecordInfo *info)
{
    uint8_t body[RECORD_V2_BODY_SIZE + 4U];
    uint8_t commit[4];
    uint16_t format;
    uint32_t body_size;
    BootRecordInfo check;
    BootRecordStatus status;
    uint32_t index;

    if (info == 0 || info->image_size == 0U || info->image_size > BOOT_FLASH_IMAGE_SIZE ||
        (info->app_version != 0U && (info->app_version & ~BOOT_APP_VERSION_MASK) != BOOT_APP_VERSION_KNOWN)) {
        return BOOT_RECORD_BAD_ARGUMENT;
    }

    format = info->app_version == 0U ? BOOT_RECORD_FORMAT : BOOT_RECORD_FORMAT_VERSIONED;
    body_size = record_body_size(format);
    store_le32(body, RECORD_MAGIC);
    store_le16(body + 4U, format);
    store_le16(body + 6U, 0xFFFFU);
    store_le32(body + 8U, info->image_size);
    store_le32(body + 12U, info->image_crc32);
    if (format == BOOT_RECORD_FORMAT_VERSIONED) {
        store_le32(body + RECORD_VERSION_OFFSET, info->app_version | 0xFF000000U);
    }
    store_le32(body + body_size, record_crc32(body, body_size));

    status = record_erase();
    if (status != BOOT_RECORD_OK) {
        return status;
    }
    status = record_program(0U, body, body_size + 4U);
    if (status != BOOT_RECORD_OK) {
        return status;
    }
    for (index = 0U; index < body_size + 4U; ++index) {
        if (record_byte(index) != body[index]) {
            return BOOT_RECORD_FLASH_ERROR;
        }
    }

    /* Commit marker is the last programming step. */
    store_le32(commit, RECORD_COMMIT_MARKER);
    status = record_program(body_size + 4U, commit, sizeof(commit));
    if (status != BOOT_RECORD_OK) {
        return status;
    }
    if (BootRecord_Read(&check) != BOOT_RECORD_OK ||
        check.image_size != info->image_size || check.image_crc32 != info->image_crc32 ||
        check.app_version != info->app_version) {
        return BOOT_RECORD_FLASH_ERROR;
    }
    return BOOT_RECORD_OK;
}
