/* Host test, from tests/flash:
 * cc -DBOOT_HOST_TEST -I. -I../../Core/Inc -I../../../common -I../../../../common test_flash.c \
 *    ../../Core/Src/boot_flash_f4.c ../../Core/Src/boot_record_f4.c ../../Core/Src/boot_app_f4.c \
 *    ../../../common/boot_upgrade.c ../../../common/boot_info.c -o test_flash
 * ./test_flash
 * The fixture reserves a new 1 MiB mapping at the MCU's Flash address. */
#include "stm32f4xx_hal.h"
#include "boot_flash.h"
#include "boot_record.h"
#include "boot_upgrade.h"
#include "boot_app.h"
#include "boot_info.h"

#define CHECK(expr) do { if (!(expr)) return __LINE__; } while (0)
#define SECTOR 0x20000U
#define SIZE   0x100000U

uint16_t mock_size = 1024U;
static uint32_t device_id = 0x413U;
static unsigned unlocks, writes, erases;
static unsigned unlocked, bad_call;
static uint32_t fail_program, drop_program, fail_erase;
static uint8_t *const flash = (uint8_t *)(uintptr_t)0x08000000U;
static uint32_t *const record = (uint32_t *)(uintptr_t)0x08020000U;
static uint8_t *const app = (uint8_t *)(uintptr_t)0x08040000U;
static uint8_t backing[SIZE];

uint32_t HAL_GetDEVID(void) { return device_id; }

HAL_StatusTypeDef HAL_FLASH_Unlock(void)
{
    if (unlocked) bad_call = 1U;
    ++unlocks;
    unlocked = 1U;
    return HAL_OK;
}

HAL_StatusTypeDef HAL_FLASH_Lock(void)
{
    if (!unlocked) bad_call = 1U;
    unlocked = 0U;
    return HAL_OK;
}

/* Reads see the cache image until the HAL or driver invalidates it. */
void FLASH_FlushCaches(void)
{
    uint32_t i;
    for (i = 0U; i < SIZE; ++i) flash[i] = backing[i];
}

HAL_StatusTypeDef HAL_FLASHEx_Erase(FLASH_EraseInitTypeDef *e, uint32_t *failed)
{
    uint32_t offset, i;
    if (!unlocked || e->TypeErase != FLASH_TYPEERASE_SECTORS || e->Banks != FLASH_BANK_1 ||
        e->VoltageRange != FLASH_VOLTAGE_RANGE_3 || e->Sector < 5U || e->Sector > 11U ||
        e->NbSectors == 0U || e->NbSectors > 12U - e->Sector ||
        (e->Sector == 5U && e->NbSectors != 1U)) {
        bad_call = 1U;
        return HAL_ERROR;
    }
    ++erases;
    offset = (e->Sector - 4U) * SECTOR;
    if (fail_erase == e->Sector) {
        backing[offset] = 0xFFU;
        FLASH_FlushCaches();
        *failed = e->Sector;
        return HAL_ERROR;
    }
    for (i = 0U; i < e->NbSectors * SECTOR; ++i) backing[offset + i] = 0xFFU;
    FLASH_FlushCaches();
    *failed = 0xFFFFFFFFU;
    return HAL_OK;
}

HAL_StatusTypeDef HAL_FLASH_Program(uint32_t kind, uint32_t address, uint64_t data)
{
    uint32_t i, offset = address - 0x08000000U;
    uint32_t width = kind == FLASH_TYPEPROGRAM_WORD ? 4U : 2U;
    if (!unlocked || offset < SECTOR || offset > SIZE - width || offset % width != 0U ||
        (offset < 2U * SECTOR && (kind != FLASH_TYPEPROGRAM_WORD || offset >= SECTOR + 28U)) ||
        (offset >= 2U * SECTOR && kind != FLASH_TYPEPROGRAM_HALFWORD)) {
        bad_call = 1U;
        return HAL_ERROR;
    }
    if (address == fail_program) return HAL_ERROR;
    if (address == drop_program) return HAL_OK;
    ++writes;
    for (i = 0U; i < width; ++i) backing[offset + i] &= (uint8_t)(data >> (8U * i));
    return HAL_OK;
}

/* Exercise the actual v1 decoder used inside CAN's routed request. */
static uint16_t crc16(const uint8_t *p, uint16_t n)
{
    uint16_t crc = 0xFFFFU;
    unsigned bit;
    while (n-- > 0U) {
        crc ^= (uint16_t)((uint16_t)*p++ << 8);
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) ? 0x1021U : 0U));
        }
    }
    return crc;
}

static void put32(uint8_t *p, uint32_t n)
{
    unsigned i;
    for (i = 0U; i < 4U; ++i) p[i] = (uint8_t)(n >> (8U * i));
}

static BootInfoReceiver receiver;
static BootInfoSession transfer;
static BootDeviceIdentity target = {
    1024U, BOOT_INSTRUMENT_F429_NETWORK, BOOT_MODULE_F407_CONTROLLER, BOOT_NODE_ID,
    {0x04030201U, 0x08070605U, 0x0C0B0A09U}, BOOT_BOARD_IC2000_COLUMN_OVEN
};

static int request(uint8_t command, const uint8_t *data, uint16_t size)
{
    uint8_t frame[BOOT_INFO_MAX_REQUEST_SIZE] = {0xA5U, 0x5AU, 1U, 0U, 1U};
    uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];
    uint16_t i, crc, count = 0U;

    if ((uint32_t)size + 9U > sizeof(frame)) return -1;
    frame[3] = command;
    frame[5] = (uint8_t)size;
    frame[6] = (uint8_t)(size >> 8);
    for (i = 0U; i < size; ++i) frame[7U + i] = data[i];
    crc = crc16(frame + 2U, (uint16_t)(size + 5U));
    frame[7U + size] = (uint8_t)crc;
    frame[8U + size] = (uint8_t)(crc >> 8);
    for (i = 0U; i < size + 9U; ++i) {
        count = BootInfo_ReceiveByte(&receiver, &transfer, frame[i], &target, reply);
    }
    if (count < 10U || count > sizeof(reply) || reply[3] != (command | 0x80U) ||
        reply[4] != 1U || crc16(reply + 2U, (uint16_t)(count - 4U)) !=
        (uint16_t)(reply[count - 2U] | ((uint16_t)reply[count - 1U] << 8))) return -1;
    return reply[7];
}

static int test_transfer(void)
{
    uint8_t begin[43] = {27U, 0U, 0U, 0U};
    uint8_t data[8U + 512U] = {27U, 0U, 0U, 0U};
    unsigned i, before = unlocks;
    BootRecordInfo info;

    put32(begin + 4U, 5U | ((uint32_t)BOOT_NODE_ID << 16));
    for (i = 0U; i < 12U; ++i) begin[8U + i] = (uint8_t)(i + 1U);
    put32(begin + 20U, 513U);
    put32(begin + 24U, 0xC244A48BU);
    put32(begin + 28U, 0x20020000U);
    put32(begin + 32U, 0x08040009U);
    put32(begin + 36U, 0x08040000U);
    begin[40] = 1U;

    /* Each rejected BEGIN must leave the previous committed APP intact. */
    begin[4] ^= 1U;
    CHECK(request(0x11U, begin, sizeof(begin)) == 1);
    begin[4] ^= 1U;
    begin[6] ^= 1U;
    CHECK(request(0x11U, begin, sizeof(begin)) == 2);
    begin[6] ^= 1U;
    begin[19] ^= 1U;
    CHECK(request(0x11U, begin, sizeof(begin)) == 3);
    begin[19] ^= 1U;
    target.flash_kib = 512U;
    CHECK(request(0x11U, begin, sizeof(begin)) == 5);
    target.flash_kib = 1024U;
    put32(begin + 28U, 0x20030000U); /* valid on the F429, invalid on the F407 */
    CHECK(request(0x11U, begin, sizeof(begin)) == BOOT_UPGRADE_BAD_VECTORS);
    put32(begin + 28U, 0x20020000U);
    put32(begin + 32U, 0x08040008U);
    CHECK(request(0x11U, begin, sizeof(begin)) == BOOT_UPGRADE_BAD_VECTORS);
    put32(begin + 32U, 0x08040201U); /* last byte lacks a complete instruction */
    CHECK(request(0x11U, begin, sizeof(begin)) == BOOT_UPGRADE_BAD_VECTORS);
    put32(begin + 32U, 0x08040009U);
    put32(begin + 36U, 0x08020000U);
    CHECK(request(0x11U, begin, sizeof(begin)) == BOOT_UPGRADE_WRONG_LAYOUT);
    put32(begin + 36U, 0x08040000U);
    CHECK(unlocks == before && BootApp_Validate(&info) == BOOT_APP_OK);

    CHECK(request(0x11U, begin, sizeof(begin)) == BOOT_UPGRADE_OK);
    CHECK(request(0x19U, 0, 0U) == BOOT_UPGRADE_BUSY);
    CHECK(request(0x15U, 0, 0U) == BOOT_APP_NO_RECORD && !receiver.run_requested);
    for (i = 0U; i < 8U; ++i) data[i + 8U] = begin[i + 28U];
    for (; i < 512U; ++i) data[i + 8U] = (uint8_t)i;
    CHECK(request(0x12U, data, sizeof(data)) == BOOT_UPGRADE_OK);
    CHECK(transfer.upgrade.offset == 512U && BootApp_Validate(&info) == BOOT_APP_NO_RECORD);
    CHECK(BootUpgrade_Data(&transfer.upgrade, 27U, 0U, data, 513U) == BOOT_UPGRADE_BAD_BLOCK);
    before = writes;
    CHECK(request(0x12U, data, sizeof(data)) == BOOT_UPGRADE_OK && writes == before);
    CHECK(request(0x13U, begin, 4U) == BOOT_UPGRADE_INCOMPLETE);
    put32(data + 4U, 512U);
    data[8] = 0U;
    CHECK(request(0x12U, data, 9U) == BOOT_UPGRADE_OK);
    CHECK(transfer.upgrade.offset == 513U && app[512] == 0U && app[513] == 0xFFU);
    CHECK(request(0x13U, begin, 4U) == BOOT_UPGRADE_OK);
    CHECK(request(0x19U, 0, 0U) == BOOT_APP_OK);
    CHECK(request(0x15U, 0, 0U) == BOOT_APP_OK && receiver.run_requested);
    CHECK(BootApp_Query(&info) == BOOT_APP_OK && info.image_size == 513U &&
          info.image_crc32 == 0xC244A48BU && info.app_version == (BOOT_APP_VERSION_KNOWN | 1U));
    return 0;
}


/* Return the source line of the first failing check. */
int test_flash(void)
{
    BootRecordInfo info = {0x12345U, 0x89ABCDEFU, 0U};
    BootRecordInfo copy;
    BootUpgradeSession session = {0};
    BootUpgradeImage image = {7U, 11U, 0x3E8531FDU, 0x20020000U, 0x08040009U, 0x01030201U};
    uint8_t bytes[11] = {0U, 0U, 2U, 0x20U, 9U, 0U, 4U, 8U, 3U, 4U, 0xABU};
    uint8_t test_data[4] = {1U, 2U, 3U, 4U};
    uint8_t readback[4];
    unsigned i, previous;

    for (i = 0U; i < SIZE; ++i) backing[i] = i < SECTOR ? 0x55U : 0xFFU;
    FLASH_FlushCaches();
    CHECK(BootApp_Query(&copy) == BOOT_APP_EMPTY);
    CHECK(BootApp_Validate(&copy) == BOOT_APP_NO_RECORD);
    app[SIZE - SECTOR * 2U - 1U] = 0;
    CHECK(BootApp_Query(&copy) == BOOT_APP_NO_RECORD);
    FLASH_FlushCaches();
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_NONE);
    CHECK(BootRecord_Invalidate() == BOOT_RECORD_OK);
    record[SECTOR / 4U - 1U] = 0xAABBCCDDU;
    CHECK(BootUpgrade_Begin(&session, &image) == BOOT_UPGRADE_FLASH_ERROR);
    CHECK(BootRecord_Commit(&info) == BOOT_RECORD_FLASH_ERROR);
    CHECK(unlocks == 0U && erases == 0U && writes == 0U);
    FLASH_FlushCaches();
    for (i = 0U; i < 3U; ++i) {
        mock_size = (uint16_t)(i == 0U ? 2048U : i == 1U ? 512U : 1024U);
        device_id = i == 2U ? 0x419U : 0x413U;
        CHECK(BootFlash_Erase(0U, SECTOR) == BOOT_FLASH_WRONG_DEVICE);
        CHECK(BootFlash_Write(0U, test_data, 4U) == BOOT_FLASH_WRONG_DEVICE);
        CHECK(BootRecord_Read(&copy) == BOOT_RECORD_FLASH_ERROR);
        CHECK(BootRecord_Commit(&info) == BOOT_RECORD_FLASH_ERROR);
        CHECK(BootRecord_Invalidate() == BOOT_RECORD_FLASH_ERROR);
    }
    device_id = 0x413U;
    CHECK(BootFlash_Read(1U, readback, 0xFFFFFFFFU) == BOOT_FLASH_OUT_OF_RANGE);
    CHECK(BootFlash_Erase(SECTOR * 5U, SECTOR * 2U) == BOOT_FLASH_OUT_OF_RANGE);
    CHECK(BootFlash_Erase(1U, SECTOR) == BOOT_FLASH_INVALID_ARGUMENT);
    CHECK(BootFlash_Erase(0U, 0U) == BOOT_FLASH_INVALID_ARGUMENT);
    CHECK(BootFlash_Write(0xFFFFFFFEU, test_data, 4U) == BOOT_FLASH_OUT_OF_RANGE);
    CHECK(BootFlash_Write(1U, test_data, 4U) == BOOT_FLASH_INVALID_ARGUMENT);
    CHECK(BootFlash_Write(0U, test_data, 3U) == BOOT_FLASH_INVALID_ARGUMENT);
    CHECK(unlocks == 0U);

    CHECK(BootFlash_Write(0xBFFFCU, test_data, 4U) == BOOT_FLASH_OK);
    CHECK(BootFlash_Read(0xBFFFCU, readback, 4U) == BOOT_FLASH_OK && readback[3] == 4U);
    CHECK(BootFlash_Write(0xBFFFCU, test_data, 4U) == BOOT_FLASH_OK && writes == 2U);
    CHECK(BootFlash_Write(0xBFFFAU, test_data, 4U) == BOOT_FLASH_ERASE_REQUIRED);
    CHECK(app[0xBFFFAU] == 0xFFU);
    CHECK(BootFlash_Erase(SECTOR * 5U, SECTOR) == BOOT_FLASH_OK);
    CHECK(app[0xBFFFFU] == 0xFFU);
    drop_program = 0x08040000U;
    CHECK(BootFlash_Write(0U, test_data, 4U) == BOOT_FLASH_VERIFY_ERROR && !unlocked);
    drop_program = 0U;
    CHECK(BootFlash_Erase(0U, 6U * SECTOR) == BOOT_FLASH_OK);
    for (i = 0U; i < SECTOR * 6U; ++i) CHECK(app[i] == 0xFFU);

    CHECK(BootRecord_Commit(&info) == BOOT_RECORD_OK);
    CHECK(record[1] == 0xFFFF0001U && record[4] == 0xAC2D9F0AU && record[5] == 0x54494D43U);
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_OK && copy.app_version == 0U);
    CHECK(BootRecord_Invalidate() == BOOT_RECORD_OK && record[5] == 0U);
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_NONE);
    info.app_version = BOOT_APP_VERSION_KNOWN;
    CHECK(BootRecord_Commit(&info) == BOOT_RECORD_OK);
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_OK && copy.app_version == BOOT_APP_VERSION_KNOWN);
    CHECK(record[5] == 0x43362EE6U);
    info.app_version = image.app_version;
    CHECK(BootRecord_Commit(&info) == BOOT_RECORD_OK);
    CHECK(record[1] == 0xFFFF0002U && record[4] == 0xFF030201U && record[5] == 0xD323CE2EU);
    CHECK(record[6] == 0x54494D43U);
    record[3] ^= 1U;
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_CORRUPT && copy.image_size == 0U);
    FLASH_FlushCaches();

    previous = erases;
    drop_program = 0x08020018U;
    CHECK(BootUpgrade_Begin(&session, &image) == BOOT_UPGRADE_FLASH_ERROR);
    CHECK(erases == previous && BootRecord_Read(&copy) == BOOT_RECORD_OK);
    drop_program = 0U;
    fail_erase = 6U;
    CHECK(BootUpgrade_Begin(&session, &image) == BOOT_UPGRADE_FLASH_ERROR);
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_NONE && !unlocked);
    fail_erase = 0U;
    CHECK(BootUpgrade_Begin(&session, &image) == BOOT_UPGRADE_OK);
    fail_program = 0x08040004U;
    CHECK(BootUpgrade_Data(&session, 7U, 0U, bytes, 11U) == BOOT_UPGRADE_FLASH_ERROR);
    CHECK(session.offset == 0U && !unlocked);
    fail_program = 0U;
    CHECK(BootUpgrade_Data(&session, 7U, 0U, bytes, 11U) == BOOT_UPGRADE_OK);
    CHECK(app[10] == 0xABU && app[11] == 0xFFU);
    previous = erases;
    CHECK(BootUpgrade_Begin(&session, &image) == BOOT_UPGRADE_OK);
    CHECK(session.offset == 11U && erases == previous);
    CHECK(BootUpgrade_Data(&session, 7U, 0U, bytes, 11U) == BOOT_UPGRADE_OK);
    fail_program = 0x08020018U;
    CHECK(BootUpgrade_End(&session, 7U) == BOOT_UPGRADE_FLASH_ERROR);
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_NONE && !unlocked);
    fail_program = 0U;
    CHECK(BootUpgrade_End(&session, 7U) == BOOT_UPGRADE_OK);
    previous = erases;
    CHECK(BootUpgrade_End(&session, 7U) == BOOT_UPGRADE_OK && erases == previous);
    CHECK(BootRecord_Read(&copy) == BOOT_RECORD_OK && copy.image_crc32 == image.crc32);
    CHECK(copy.image_size == 11U && copy.app_version == image.app_version);
    CHECK(BootApp_Query(&copy) == BOOT_APP_OK && copy.app_version == image.app_version);
    app[10] ^= 1U;
    CHECK(BootApp_Validate(&copy) == BOOT_APP_BAD_CRC);
    FLASH_FlushCaches();
    app[4] &= 0xFEU;
    CHECK(BootApp_Validate(&copy) == BOOT_APP_BAD_VECTORS);
    FLASH_FlushCaches();
    app[0] = 8U;
    CHECK(BootApp_Validate(&copy) == BOOT_APP_BAD_VECTORS);
    FLASH_FlushCaches();
    CHECK(BootApp_Validate(&copy) == BOOT_APP_OK);
    {
        int failed = test_transfer();
        if (failed) return failed;
    }
    CHECK(!unlocked && !bad_call);
    for (i = 0U; i < SECTOR; ++i) CHECK(flash[i] == 0x55U);
    return 0;
}

#ifndef FLASH_TEST_DLL
#include <stdio.h>
#ifdef _WIN32
#include <windows.h>
#else
#include <sys/mman.h>
#endif
int main(void)
{
    int line;
#ifdef _WIN32
    void *memory = VirtualAlloc(flash, SIZE, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
#else
    void *memory = mmap(flash, SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
#endif
    if (memory != flash) {
        puts("Unable to map 1 MiB at 0x08000000");
        return 2;
    }
    line = test_flash();
    if (line != 0) {
        printf("Failed at test_flash.c:%d\n", line);
        return 1;
    }
#ifdef TEST_CAN_SERVICE
    {
        extern int test_service(void);
        line = test_service();
        if (line != 0) {
            printf("Failed at test_service.c:%d\n", line);
            return 1;
        }
        puts("F407 routed OTA service tests passed");
    }
#endif
    puts("F407 Flash and 512-byte transfer tests passed");
    return 0;
}
#endif
