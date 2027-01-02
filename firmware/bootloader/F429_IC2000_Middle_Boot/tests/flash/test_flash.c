/* Host test, from tests/flash:
 * cc -DBOOT_HOST_TEST -I. -I../../Core/Inc -I../../../common -I../../../../common test_flash.c \
 *    ../../Core/Src/boot_{flash,record,app}_f4.c ../../../common/boot_upgrade.c -o test_flash
 * ./test_flash
 * The fixture reserves a new 1 MiB mapping at the MCU's Flash address. */
#include "stm32f4xx_hal.h"
#include "boot_flash.h"
#include "boot_record.h"
#include "boot_upgrade.h"
#include "boot_app.h"

#define CHECK(expr) do { if (!(expr)) return __LINE__; } while (0)
#define SECTOR 0x20000U
#define SIZE   0x100000U

uint16_t mock_size = 1024U;
FLASH_TypeDef mock_regs;
static uint32_t device_id = 0x419U;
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

/* Return the source line of the first failing check. */
int test_flash(void)
{
    BootRecordInfo info = {0x12345U, 0x89ABCDEFU, 0U};
    BootRecordInfo copy;
    BootUpgradeSession session = {0};
    BootUpgradeImage image = {7U, 11U, 0x29FE25BEU, 0x20030000U, 0x08040009U, 0x01030201U};
    uint8_t bytes[11] = {0U, 0U, 3U, 0x20U, 9U, 0U, 4U, 8U, 3U, 4U, 0xABU};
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
        mock_size = (uint16_t)(i == 0U ? 2048U : 1024U);
        mock_regs.OPTCR = i == 1U ? FLASH_OPTCR_DB1M : 0U;
        device_id = i == 2U ? 0x413U : 0x419U;
        CHECK(BootFlash_Erase(0U, SECTOR) == BOOT_FLASH_WRONG_DEVICE);
        CHECK(BootFlash_Write(0U, test_data, 4U) == BOOT_FLASH_WRONG_DEVICE);
        CHECK(BootRecord_Read(&copy) == BOOT_RECORD_FLASH_ERROR);
        CHECK(BootRecord_Commit(&info) == BOOT_RECORD_FLASH_ERROR);
        CHECK(BootRecord_Invalidate() == BOOT_RECORD_FLASH_ERROR);
    }
    device_id = 0x419U;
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
    puts("F429 Flash tests passed");
    return 0;
}
#endif
