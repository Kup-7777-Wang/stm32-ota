/*
 * Host-side tests for the F103 Bootloader image record and RUN_APP logic.
 *
 * The real boot_flash.c / boot_record.c / boot_upgrade.c / boot_app.c /
 * boot_info.c modules are compiled against a simulated 256 KiB Flash that is
 * mapped at 0x08000000, so the production address map is exercised unchanged.
 */

#include <stdio.h>
#include <string.h>

#include "mock_hal.h"
#include "boot_flash.h"
#include "boot_record.h"
#include "boot_upgrade.h"
#include "boot_app.h"
#include "boot_info.h"
#include "boot_board_identity.h"

#define TOKEN_A      0xA1B2C3D4U
#define TOKEN_B      0xA1B2C3D5U
#define IMAGE_SIZE   512U
#define APP_SP       BOOT_TARGET_SRAM_END
#define APP_RESET    0x08010809U
#define APP_ADDRESS  BOOT_FLASH_IMAGE_START

static int g_failures = 0;

static void check(int condition, const char *name)
{
    if (condition) {
        printf("  PASS  %s\n", name);
    } else {
        printf("  FAIL  %s\n", name);
        ++g_failures;
    }
}

static void store_le32(uint8_t *output, uint32_t value)
{
    output[0] = (uint8_t)value;
    output[1] = (uint8_t)(value >> 8);
    output[2] = (uint8_t)(value >> 16);
    output[3] = (uint8_t)(value >> 24);
}

static uint32_t load_le32(const uint8_t *input)
{
    return (uint32_t)input[0] | ((uint32_t)input[1] << 8) |
           ((uint32_t)input[2] << 16) | ((uint32_t)input[3] << 24);
}

static uint32_t crc32_iso(const uint8_t *data, uint32_t size)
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

static uint16_t crc16_ccitt(const uint8_t *data, uint16_t size)
{
    uint16_t crc = 0xFFFFU;
    unsigned bit;

    while (size-- > 0U) {
        crc ^= (uint16_t)((uint16_t)*data++ << 8);
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) != 0U ? 0x1021U : 0U));
        }
    }
    return crc;
}

static void build_image(uint8_t *image, uint32_t size, uint32_t sp, uint32_t reset_vector, uint8_t seed)
{
    uint32_t index;

    for (index = 0U; index < size; ++index) {
        image[index] = (uint8_t)(seed + (uint8_t)(index * 37U) + 11U);
    }
    store_le32(image, sp);
    store_le32(image + 4U, reset_vector);
}

static BootUpgradeImage image_meta(const uint8_t *image, uint32_t size, uint32_t token)
{
    BootUpgradeImage meta;

    meta.token = token;
    meta.size = size;
    meta.crc32 = crc32_iso(image, size);
    meta.initial_sp = load_le32(image);
    meta.reset_vector = load_le32(image + 4U);
    return meta;
}

static BootUpgradeStatus send_all(BootUpgradeSession *session, uint32_t token,
                                  const uint8_t *image, uint32_t size)
{
    uint32_t offset = 0U;
    uint32_t count;
    BootUpgradeStatus status;

    while (offset < size) {
        count = size - offset;
        if (count > BOOT_UPGRADE_BLOCK_SIZE) {
            count = BOOT_UPGRADE_BLOCK_SIZE;
        }
        status = BootUpgrade_Data(session, token, offset, image + offset, count);
        if (status != BOOT_UPGRADE_OK) {
            return status;
        }
        offset += count;
    }
    return BOOT_UPGRADE_OK;
}

static int flash_blank(uint32_t address, uint32_t size)
{
    const volatile uint8_t *flash = (const volatile uint8_t *)(uintptr_t)address;
    uint32_t index;

    for (index = 0U; index < size; ++index) {
        if (flash[index] != 0xFFU) {
            return 0;
        }
    }
    return 1;
}

static void poke8(uint32_t address, uint8_t value)
{
    *(volatile uint8_t *)(uintptr_t)address = value;
}

static void poke32(uint32_t address, uint32_t value)
{
    *(volatile uint32_t *)(uintptr_t)address = value;
}

static int setup_valid_image(uint32_t token, uint8_t *image, BootRecordInfo *info)
{
    BootUpgradeSession session;
    BootUpgradeImage meta;

    if (!mock_flash_reset()) {
        return 0;
    }
    memset(&session, 0, sizeof(session));
    build_image(image, IMAGE_SIZE, APP_SP, APP_RESET, 7U);
    meta = image_meta(image, IMAGE_SIZE, token);
    if (BootUpgrade_Begin(&session, &meta) != BOOT_UPGRADE_OK) {
        return 0;
    }
    if (send_all(&session, token, image, IMAGE_SIZE) != BOOT_UPGRADE_OK) {
        return 0;
    }
    if (BootUpgrade_End(&session, token) != BOOT_UPGRADE_OK) {
        return 0;
    }
    return BootRecord_Read(info) == BOOT_RECORD_OK;
}

static void test_normal_commit(void)
{
    BootUpgradeSession session;
    BootUpgradeImage meta;
    BootRecordInfo info;
    uint8_t image[IMAGE_SIZE];

    printf("[1] normal commit, duplicate BEGIN and duplicate END\n");
    check(mock_flash_reset() != 0, "simulated Flash mapped at 0x08000000");
    memset(&session, 0, sizeof(session));
    build_image(image, IMAGE_SIZE, APP_SP, APP_RESET, 1U);
    meta = image_meta(image, IMAGE_SIZE, TOKEN_A);

    check(BootUpgrade_Begin(&session, &meta) == BOOT_UPGRADE_OK, "BEGIN accepted");
    check(BootRecord_Read(&info) == BOOT_RECORD_NONE, "record retired before APP erase");
    check(flash_blank(APP_ADDRESS, 64U), "APP area erased");

    check(BootUpgrade_Begin(&session, &meta) == BOOT_UPGRADE_OK, "duplicate BEGIN accepted");
    check(session.offset == 0U, "duplicate BEGIN keeps offset 0");

    check(BootUpgrade_Data(&session, TOKEN_A, 0U, image, 128U) == BOOT_UPGRADE_OK, "first DATA block");
    check(BootUpgrade_Data(&session, TOKEN_A, 128U, image + 128U, 128U) == BOOT_UPGRADE_OK, "second DATA block");

    check(BootUpgrade_Begin(&session, &meta) == BOOT_UPGRADE_OK, "duplicate BEGIN mid-transfer accepted");
    check(session.offset == 256U, "duplicate BEGIN keeps transfer progress");

    check(send_all(&session, TOKEN_A, image, IMAGE_SIZE) == BOOT_UPGRADE_OK, "remaining DATA blocks");

    check(BootUpgrade_End(&session, TOKEN_A) == BOOT_UPGRADE_OK, "END after CRC readback");
    check(BootRecord_Read(&info) == BOOT_RECORD_OK, "record committed");
    check(info.image_size == IMAGE_SIZE && info.image_crc32 == meta.crc32, "record fields match image");
    check(BootApp_Validate(&info) == BOOT_APP_OK, "RUN_APP validation passes");
    check(BootUpgrade_End(&session, TOKEN_A) == BOOT_UPGRADE_OK, "duplicate END confirms result");
}

static void test_persistence(void)
{
    BootRecordInfo info;
    uint8_t image[IMAGE_SIZE];

    printf("[2] record persists when the RAM session is lost\n");
    check(setup_valid_image(TOKEN_A, image, &info), "valid image prepared and committed");
    /* No session object here: this simulates the state after a reset. */
    check(BootApp_Validate(&info) == BOOT_APP_OK, "RUN_APP validation after reset");
    check(info.image_size == IMAGE_SIZE, "persisted length readable");
}

static void test_interrupted_flash(void)
{
    BootRecordInfo info;
    BootUpgradeSession session;
    BootUpgradeImage meta;
    uint8_t image[IMAGE_SIZE];

    printf("[3] interrupted erase and program\n");
    check(setup_valid_image(TOKEN_A, image, &info), "valid image prepared");

    memset(&session, 0, sizeof(session));
    mock_flash_fail_next_erase();
    meta = image_meta(image, IMAGE_SIZE, TOKEN_B);
    check(BootUpgrade_Begin(&session, &meta) == BOOT_UPGRADE_FLASH_ERROR, "BEGIN reports APP erase failure");
    check(BootRecord_Read(&info) == BOOT_RECORD_NONE, "record stays invalid after failed BEGIN");
    check(BootApp_Validate(&info) == BOOT_APP_NO_RECORD, "RUN_APP rejects interrupted upgrade");

    memset(&session, 0, sizeof(session));
    check(BootUpgrade_Begin(&session, &meta) == BOOT_UPGRADE_OK, "BEGIN retried after erase failure");
    check(BootUpgrade_Data(&session, TOKEN_B, 0U, image, 128U) == BOOT_UPGRADE_OK, "first DATA block written");
    check(BootUpgrade_Data(&session, TOKEN_B, 128U, image + 128U, 128U) == BOOT_UPGRADE_OK, "second DATA block written");
    mock_flash_fail_program_after(3);
    check(BootUpgrade_Data(&session, TOKEN_B, 256U, image + 256U, 128U) == BOOT_UPGRADE_FLASH_ERROR,
          "DATA reports program failure");
    check(session.offset == 256U, "failed DATA does not advance the offset");
    mock_flash_fail_program_after(-1);
    check(BootUpgrade_Data(&session, TOKEN_B, 256U, image + 256U, 128U) == BOOT_UPGRADE_OK,
          "DATA retry succeeds after interruption");

    check(send_all(&session, TOKEN_B, image, IMAGE_SIZE) == BOOT_UPGRADE_OK, "image transferred");
    mock_flash_fail_program_after(5);
    check(BootUpgrade_End(&session, TOKEN_B) == BOOT_UPGRADE_FLASH_ERROR, "END reports record program failure");
    check(BootRecord_Read(&info) != BOOT_RECORD_OK, "interrupted commit leaves no valid record");
    check(BootApp_Validate(&info) != BOOT_APP_OK, "RUN_APP rejects interrupted commit");
    mock_flash_fail_program_after(-1);
    check(BootUpgrade_End(&session, TOKEN_B) == BOOT_UPGRADE_OK, "END retry commits the record");
    check(BootApp_Validate(&info) == BOOT_APP_OK, "RUN_APP accepts the retried commit");
}

static void test_record_corruption(void)
{
    BootRecordInfo info;
    uint8_t image[IMAGE_SIZE];

    printf("[4] corrupted record\n");
    check(setup_valid_image(TOKEN_A, image, &info), "valid image prepared");

    poke8(BOOT_FLASH_STATE_START + 9U, 0x00U);
    check(BootRecord_Read(&info) == BOOT_RECORD_CORRUPT, "record body CRC detects corruption");
    check(BootApp_Validate(&info) == BOOT_APP_RECORD_CORRUPT, "RUN_APP reports corrupted record");

    info.image_size = IMAGE_SIZE;
    info.image_crc32 = crc32_iso(image, IMAGE_SIZE);
    check(BootRecord_Commit(&info) == BOOT_RECORD_OK, "record rewritten");
    poke8(BOOT_FLASH_STATE_START + 4U, 0x02U);
    check(BootRecord_Read(&info) == BOOT_RECORD_CORRUPT, "unsupported format version rejected");

    info.image_size = IMAGE_SIZE;
    info.image_crc32 = crc32_iso(image, IMAGE_SIZE);
    check(BootRecord_Commit(&info) == BOOT_RECORD_OK, "record restored");
    /* Body writes 9 half words (the 0xFFFF reserved half word is skipped),
     * so a budget of 9 stops exactly at the commit marker. */
    mock_flash_fail_program_after(9);
    check(BootRecord_Commit(&info) == BOOT_RECORD_FLASH_ERROR, "commit interrupted before the marker");
    mock_flash_fail_program_after(-1);
    check(BootRecord_Read(&info) == BOOT_RECORD_NONE, "uncommitted body reads as no record");
    check(BootApp_Validate(&info) == BOOT_APP_NO_RECORD, "RUN_APP rejects uncommitted record");

    info.image_size = IMAGE_SIZE;
    info.image_crc32 = crc32_iso(image, IMAGE_SIZE);
    check(BootRecord_Commit(&info) == BOOT_RECORD_OK, "record committed again");
    check(BootRecord_Read(&info) == BOOT_RECORD_OK, "commit after interruption verified");
}

static void test_image_crc_corruption(void)
{
    BootRecordInfo info;
    uint8_t image[IMAGE_SIZE];
    uint8_t original;

    printf("[5] corrupted image CRC\n");
    check(setup_valid_image(TOKEN_A, image, &info), "valid image prepared");
    original = *(volatile uint8_t *)(uintptr_t)(APP_ADDRESS + 300U);
    poke8(APP_ADDRESS + 300U, (uint8_t)(original ^ 0xFFU));
    check(BootRecord_Read(&info) == BOOT_RECORD_OK, "record itself stays valid");
    check(BootApp_Validate(&info) == BOOT_APP_BAD_CRC, "RUN_APP detects image CRC mismatch");
}

static void test_invalid_vectors(void)
{
    BootRecordInfo info;
    uint8_t image[IMAGE_SIZE];

    printf("[6] invalid vectors\n");
    check(setup_valid_image(TOKEN_A, image, &info), "valid image prepared");

    poke32(APP_ADDRESS, 0x30000000U);
    check(BootApp_Validate(&info) == BOOT_APP_BAD_VECTORS, "MSP outside SRAM rejected");
    poke32(APP_ADDRESS, APP_SP);

    poke32(APP_ADDRESS + 4U, APP_RESET & ~1U);
    check(BootApp_Validate(&info) == BOOT_APP_BAD_VECTORS, "even reset vector rejected");
    poke32(APP_ADDRESS + 4U, BOOT_FLASH_IMAGE_START + BOOT_FLASH_IMAGE_SIZE + 1U);
    check(BootApp_Validate(&info) == BOOT_APP_BAD_VECTORS, "reset vector outside image rejected");
    poke32(APP_ADDRESS + 4U, APP_RESET);

    check(BootApp_Validate(&info) == BOOT_APP_OK, "restored vectors pass again");
}

static void test_run_app_frame(void)
{
    BootInfoReceiver receiver;
    BootInfoSession session = {0};
    BootDeviceIdentity device;
    BootRecordInfo info;
    uint8_t image[IMAGE_SIZE];
    uint8_t request[9];
    uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];
    uint16_t reply_size = 0U;
    uint16_t crc;
    uint32_t index;

    printf("[7] RUN_APP over the UART frame decoder\n");
    check(setup_valid_image(TOKEN_A, image, &info), "valid image prepared");

    memset(&receiver, 0, sizeof(receiver));
    memset(&device, 0, sizeof(device));
    device.flash_kib = 256U;
    device.instrument_type = 0x7FFFU;
    device.module_role = 3U;
    device.node_id = 103U;
    device.board_type = 16U;
    device.uid[0] = 0x11223344U;
    device.uid[1] = 0x55667788U;
    device.uid[2] = 0x99AABBCCU;

    request[0] = 0xA5U;
    request[1] = 0x5AU;
    request[2] = 0x01U;
    request[3] = 0x15U;
    request[4] = 0x42U;
    request[5] = 0x00U;
    request[6] = 0x00U;
    crc = crc16_ccitt(request + 2, 5U);
    request[7] = (uint8_t)crc;
    request[8] = (uint8_t)(crc >> 8);
    printf("        request: A5 5A 01 15 42 00 00 %02X %02X\n", request[7], request[8]);

    for (index = 0U; index < sizeof(request); ++index) {
        reply_size = BootInfo_ReceiveByte(&receiver, &session, request[index], &device, reply);
    }
    printf("        reply:  ");
    for (index = 0U; index < reply_size; ++index) {
        printf("%02X ", reply[index]);
    }
    printf("\n");

    check(reply_size == 18U, "reply frame is 18 bytes");
    check(reply[0] == 0xA5U && reply[1] == 0x5AU && reply[2] == 0x01U &&
          reply[3] == 0x95U && reply[4] == 0x42U, "reply header and echoed sequence");
    check(reply[5] == 9U && reply[6] == 0U, "reply payload length is 9");
    check(reply[7] == 0U, "RUN_APP status is success");
    check(load_le32(reply + 8U) == IMAGE_SIZE && load_le32(reply + 12U) == info.image_crc32,
          "reply echoes image length and CRC32");
    check(crc16_ccitt(reply + 2U, 14U) == (uint16_t)(reply[16] | ((uint16_t)reply[17] << 8)),
          "reply CRC16 is valid");
    check(receiver.run_requested == 1U, "boot request armed");

    /* Corrupt the image and expect status 17 without arming the request. */
    setup_valid_image(TOKEN_A, image, &info);
    poke8(APP_ADDRESS + 64U, (uint8_t)(*(volatile uint8_t *)(uintptr_t)(APP_ADDRESS + 64U) ^ 0xFFU));
    memset(&receiver, 0, sizeof(receiver));
    reply_size = 0U;
    for (index = 0U; index < sizeof(request); ++index) {
        reply_size = BootInfo_ReceiveByte(&receiver, &session, request[index], &device, reply);
    }
    check(reply_size == 18U && reply[7] == 17U, "reply reports CRC failure status 17");
    check(receiver.run_requested == 0U, "no boot request on failure");
}

static uint16_t send_frame(BootInfoReceiver *receiver, BootInfoSession *session,
                           const BootDeviceIdentity *device, uint8_t command,
                           const uint8_t *payload, uint16_t size, uint8_t *reply)
{
    uint8_t frame[BOOT_INFO_MAX_REQUEST_SIZE] = {0xA5U, 0x5AU, 0x01U, 0U, 1U};
    uint16_t crc;
    uint16_t length = 0U;
    uint16_t index;

    frame[3] = command;
    frame[5] = (uint8_t)size;
    if (size != 0U) {
        memcpy(frame + 7U, payload, size);
    }
    crc = crc16_ccitt(frame + 2U, 5U + size);
    frame[7U + size] = (uint8_t)crc;
    frame[8U + size] = (uint8_t)(crc >> 8);
    for (index = 0U; index < 9U + size; ++index) {
        length = BootInfo_ReceiveByte(receiver, session, frame[index], device, reply);
    }
    return length;
}

static void test_target_identity(void)
{
    BootInfoReceiver receiver = {0};
    BootInfoSession session = {0};
    BootDeviceIdentity device = {
        BOOT_FLASH_DEVICE_KIB, BOOT_BOARD_INSTRUMENT, BOOT_BOARD_ROLE,
        BOOT_BOARD_NODE_ID, {0x11223344U, 0x55667788U, 0x99AABBCCU}, BOOT_BOARD_TYPE
    };
    uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];
    uint16_t size = send_frame(&receiver, &session, &device, 0x03U, 0, 0U, reply);

    check(size == 37U && reply[3] == 0x83U, "target reports board identity");
    check((load_le32(reply + 7U) & 0xFFFFU) == BOOT_TARGET_CHIP, "target reports its own chip type");
    check((load_le32(reply + 15U) & 0xFFFFU) == BOOT_BOARD_INSTRUMENT &&
          (load_le32(reply + 17U) & 0xFFFFU) == BOOT_BOARD_ROLE &&
          (load_le32(reply + 19U) & 0xFFFFU) == BOOT_BOARD_NODE_ID &&
          (load_le32(reply + 33U) & 0xFFFFU) == BOOT_BOARD_TYPE,
          "target reports its configured instrument, role, node and board");
}

static void test_dual_link_upgrade(void)
{
    BootInfoReceiver rs485 = {0};
    BootInfoReceiver debug = {0};
    BootInfoSession session = {0};
    BootDeviceIdentity device = {256U, 0x7FFFU, 3U, 103U, {0}, 16U};
    uint8_t image[BOOT_UPGRADE_BLOCK_SIZE];
    uint8_t begin[40] = {0};
    uint8_t data[8U + BOOT_UPGRADE_BLOCK_SIZE] = {0};
    uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];

    printf("[9] Shared Flash session with independent UART parsers\n");
    check(mock_flash_reset(), "mock Flash reset");
    build_image(image, sizeof(image), APP_SP, APP_RESET, 9U);
    debug.allow_text_probe = 1U;
    check(BootInfo_ReceiveByte(&rs485, &session, '?', &device, reply) == 0U,
          "RS485 ignores text probe");
    check(BootInfo_ReceiveByte(&debug, &session, '?', &device, reply) == 14U,
          "debug UART still accepts text probe");
    BootInfo_ReceiveByte(&debug, &session, 0xA5U, &device, reply);
    check(send_frame(&rs485, &session, &device, 0x03U, 0, 0U, reply) == 37U &&
          reply[33] == 16U && debug.count == 1U, "board identity and independent frame buffers");
    debug.count = 0U;

    store_le32(begin, TOKEN_A);
    begin[4] = 16U;
    begin[6] = 103U;
    store_le32(begin + 20U, sizeof(image));
    store_le32(begin + 24U, crc32_iso(image, sizeof(image)));
    store_le32(begin + 28U, APP_SP);
    store_le32(begin + 32U, APP_RESET);
    store_le32(begin + 36U, BOOT_FLASH_IMAGE_START);
    check(send_frame(&rs485, &session, &device, 0x11U, begin, sizeof(begin), reply) == 18U &&
          reply[7] == BOOT_UPGRADE_OK && session.owner == &rs485, "RS485 claims BEGIN");
    check(send_frame(&debug, &session, &device, 0x11U, begin, sizeof(begin), reply) == 18U &&
          reply[7] == BOOT_UPGRADE_BUSY, "same-token BEGIN from debug is busy");
    check(send_frame(&debug, &session, &device, 0x14U, begin, 4U, reply) == 18U &&
          reply[7] == BOOT_UPGRADE_BUSY, "other UART cannot abort");
    check(send_frame(&debug, &session, &device, 0x15U, 0, 0U, reply) == 18U &&
          reply[7] == BOOT_APP_NO_RECORD && debug.run_requested == 0U,
          "RUN_APP cannot interrupt an active transfer");

    store_le32(data, TOKEN_A);
    memcpy(data + 8U, image, sizeof(image));
    check(send_frame(&debug, &session, &device, 0x12U, data, sizeof(data), reply) == 18U &&
          reply[7] == BOOT_UPGRADE_BUSY && session.upgrade.offset == 0U,
          "other UART cannot write data");
    check(send_frame(&rs485, &session, &device, 0x12U, data, sizeof(data), reply) == 18U &&
          reply[7] == BOOT_UPGRADE_OK && session.upgrade.offset == sizeof(image),
          "owner writes data");
    check(send_frame(&debug, &session, &device, 0x13U, begin, 4U, reply) == 18U &&
          reply[7] == BOOT_UPGRADE_BUSY, "other UART cannot commit");
    check(send_frame(&rs485, &session, &device, 0x13U, begin, 4U, reply) == 18U &&
          reply[7] == BOOT_UPGRADE_OK, "owner commits");
    check(send_frame(&rs485, &session, &device, 0x13U, begin, 4U, reply) == 18U &&
          reply[7] == BOOT_UPGRADE_OK, "owner can retry END after commit");
    check(send_frame(&rs485, &session, &device, 0x15U, 0, 0U, reply) == 18U &&
          reply[7] == BOOT_APP_OK && rs485.run_requested != 0U, "RUN_APP after commit");

    store_le32(begin, TOKEN_B);
    check(send_frame(&debug, &session, &device, 0x11U, begin, sizeof(begin), reply) == 18U &&
          reply[7] == BOOT_UPGRADE_OK && session.owner == &debug, "debug claims new token");
    check(send_frame(&debug, &session, &device, 0x14U, begin, 4U, reply) == 18U &&
          reply[7] == BOOT_UPGRADE_OK && session.owner == 0, "owner abort releases link");
}

static void test_boot_flag(void)
{
    printf("[8] one-shot boot flag on the 16-bit backup register\n");

    /* A 32-bit write to the simulated BKP data register keeps the low 16 bits. */
    BootJump_TestWriteBackup(0x424E5552U);
    check(BootJump_TestReadBackup() == 0x5552U, "register keeps only the low 16 bits");
    check(BootJump_ConsumeRequest() == 1U, "request visible through the truncated magic");
    check(BootJump_TestReadBackup() == 0U, "register cleared after use");
    check(BootJump_ConsumeRequest() == 0U, "second read is rejected");

    BootJump_TestWriteBackup(0x12348000U);
    check(BootJump_ConsumeRequest() == 0U, "non-matching low half is rejected");
    check(BootJump_TestReadBackup() == 0U, "rejected value is still cleared");

    BootJump_Request();
    check(BootJump_TestReadBackup() == 0x5552U, "RUN_APP arms the 16-bit magic");
    check(BootJump_ConsumeRequest() == 1U, "armed request survives one read");
    check(BootJump_ConsumeRequest() == 0U, "armed request is one-shot");
}

int main(void)
{
    printf("F103 Bootloader mock-Flash tests\n\n");

    test_normal_commit();
    test_persistence();
    test_interrupted_flash();
    test_record_corruption();
    test_image_crc_corruption();
    test_invalid_vectors();
    test_run_app_frame();
    test_boot_flag();
    test_dual_link_upgrade();
    test_target_identity();

    printf("\n%s (%d failure(s))\n", g_failures == 0 ? "ALL TESTS PASSED" : "TESTS FAILED", g_failures);
    return g_failures == 0 ? 0 : 1;
}
