#include "boot_info.h"
#include "boot_app.h"
#include "boot_flash.h"
#include <string.h>

#define FRAME_START_1 0xA5U
#define FRAME_START_2 0x5AU
#define PROTOCOL_VERSION 1U
#define INFO_REQUEST 0x01U
#define IDENTIFY_REQUEST 0x02U
#define IDENTIFY_BOARD_REQUEST 0x03U
#define CHECK_IMAGE_REQUEST 0x10U
#define BEGIN_IMAGE_REQUEST 0x11U
#define IMAGE_DATA_REQUEST 0x12U
#define END_IMAGE_REQUEST 0x13U
#define ABORT_IMAGE_REQUEST 0x14U
#define RUN_APP_REQUEST 0x15U
#define REPLY_FLAG 0x80U
#define INFO_PAYLOAD_SIZE 8U
#define IDENTITY_PAYLOAD_SIZE 26U
#define BOARD_IDENTITY_PAYLOAD_SIZE 28U
#define CHECK_IMAGE_PAYLOAD_SIZE 24U
#define CHECK_IMAGE_REPLY_SIZE 13U
#define RUN_APP_REPLY_SIZE 9U
#define APP_STATUS_REPLY_SIZE 13U
#define LEGACY_BEGIN_IMAGE_PAYLOAD_SIZE 36U
#define BEGIN_IMAGE_PAYLOAD_SIZE 40U
#define VERSIONED_BEGIN_IMAGE_PAYLOAD_SIZE (BEGIN_IMAGE_PAYLOAD_SIZE + 3U)
#define TRANSFER_REPLY_SIZE 9U
#define HEADER_SIZE 7U
#define FRAME_OVERHEAD (HEADER_SIZE + 2U)
#define MIN_IMAGE_SIZE 8U

#ifndef BOOT_TARGET_VERSION_PATCH
#define BOOT_TARGET_VERSION_PATCH 0U
#endif

typedef enum {
    CHECK_IMAGE_OK = 0,
    CHECK_IMAGE_WRONG_BOARD,
    CHECK_IMAGE_WRONG_NODE,
    CHECK_IMAGE_WRONG_UID,
    CHECK_IMAGE_BAD_SIZE,
    CHECK_IMAGE_WRONG_FLASH
} ImageCheckStatus;

static uint16_t crc16(const uint8_t *data, uint16_t size)
{
    uint16_t crc = 0xFFFFU;
    while (size-- > 0U) {
        unsigned bit;
        crc ^= (uint16_t)((uint16_t)*data++ << 8);
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) != 0U ? 0x1021U : 0U));
        }
    }
    return crc;
}

static uint16_t read_le16(const uint8_t *input)
{
    return (uint16_t)((uint16_t)input[0] | ((uint16_t)input[1] << 8));
}

static uint32_t read_le32(const uint8_t *input)
{
    return (uint32_t)read_le16(input) | ((uint32_t)read_le16(input + 2U) << 16);
}

static void write_le16(uint8_t *output, uint16_t value)
{
    output[0] = (uint8_t)value;
    output[1] = (uint8_t)(value >> 8);
}

static void write_le32(uint8_t *output, uint32_t value)
{
    write_le16(output, (uint16_t)value);
    write_le16(output + 2U, (uint16_t)(value >> 16));
}

static uint16_t write_device_info(uint8_t *output, uint8_t command, const BootDeviceIdentity *device)
{
    unsigned word;

    write_le16(output, BOOT_TARGET_CHIP);
    output[2] = 0x01U; /* Bootloader mode. */
    output[3] = 0U;   /* Bootloader version 0.9.x. */
    output[4] = 9U;
    output[5] = BOOT_TARGET_VERSION_PATCH;
    write_le16(output + 6U, device->flash_kib);
    if (command == INFO_REQUEST) {
        return INFO_PAYLOAD_SIZE;
    }

    write_le16(output + 8U, device->instrument_type);
    write_le16(output + 10U, device->module_role);
    write_le16(output + 12U, device->node_id);
    for (word = 0U; word < 3U; ++word) {
        write_le32(output + 14U + 4U * word, device->uid[word]);
    }
    if (command == IDENTIFY_REQUEST) {
        return IDENTITY_PAYLOAD_SIZE;
    }

    write_le16(output + 26U, device->board_type);
    return BOARD_IDENTITY_PAYLOAD_SIZE;
}

static ImageCheckStatus check_image(const uint8_t *payload, const BootDeviceIdentity *device,
                                    uint32_t image_size, uint32_t capacity)
{
    unsigned word;

    if (device->board_type == BOOT_BOARD_INVALID || read_le16(payload) != device->board_type) {
        return CHECK_IMAGE_WRONG_BOARD;
    }
    if (device->node_id == 0U || read_le16(payload + 2U) != device->node_id) {
        return CHECK_IMAGE_WRONG_NODE;
    }
    for (word = 0U; word < 3U; ++word) {
        if (read_le32(payload + 4U + 4U * word) != device->uid[word]) {
            return CHECK_IMAGE_WRONG_UID;
        }
    }
    if (capacity == 0U) {
        return CHECK_IMAGE_WRONG_FLASH;
    }
    if (image_size < MIN_IMAGE_SIZE || image_size > capacity) {
        return CHECK_IMAGE_BAD_SIZE;
    }
    return CHECK_IMAGE_OK;
}

static void write_image_check(uint8_t *output, const uint8_t *payload, const BootDeviceIdentity *device)
{
    uint32_t image_size = read_le32(payload + 16U);
    uint32_t capacity = device->flash_kib == BOOT_FLASH_DEVICE_KIB ? BOOT_FLASH_IMAGE_SIZE : 0U;

    output[0] = (uint8_t)check_image(payload, device, image_size, capacity);
    write_le32(output + 1U, capacity);
    write_le32(output + 5U, image_size);
    write_le32(output + 9U, read_le32(payload + 20U));
}

static uint16_t transfer_image(uint8_t command, const uint8_t *data, uint16_t size,
                               const BootDeviceIdentity *device, BootInfoSession *info,
                               const BootInfoReceiver *source, uint8_t *reply)
{
    BootUpgradeSession *session = &info->upgrade;
    BootUpgradeImage image;
    uint32_t token;
    uint32_t capacity;
    uint8_t status;

    if (size < 4U) {
        return 0U;
    }
    token = read_le32(data);

    /* The active transfer and retries of its last token belong to one link. */
    if (info->owner != source && (session->state == BOOT_UPGRADE_RECEIVING ||
        (session->state == BOOT_UPGRADE_VERIFIED && session->image.token == token))) {
        reply[0] = BOOT_UPGRADE_BUSY;
        write_le32(reply + 1U, token);
        write_le32(reply + 5U, 0U);
        return TRANSFER_REPLY_SIZE;
    }

    switch (command) {
    case BEGIN_IMAGE_REQUEST:
        if (size == LEGACY_BEGIN_IMAGE_PAYLOAD_SIZE) {
            status = BOOT_UPGRADE_WRONG_LAYOUT;
            break;
        }
        if (size != BEGIN_IMAGE_PAYLOAD_SIZE && size != VERSIONED_BEGIN_IMAGE_PAYLOAD_SIZE) {
            return 0U;
        }
        if (read_le32(data + 36U) != BOOT_FLASH_IMAGE_START) {
            status = BOOT_UPGRADE_WRONG_LAYOUT;
            break;
        }
        image.token = token;
        image.size = read_le32(data + 20U);
        image.crc32 = read_le32(data + 24U);
        image.initial_sp = read_le32(data + 28U);
        image.reset_vector = read_le32(data + 32U);
        image.app_version = 0U;
        if (size == VERSIONED_BEGIN_IMAGE_PAYLOAD_SIZE) {
            image.app_version = BOOT_APP_VERSION_KNOWN | (uint32_t)data[40] |
                                ((uint32_t)data[41] << 8) | ((uint32_t)data[42] << 16);
        }
        capacity = device->flash_kib == BOOT_FLASH_DEVICE_KIB ? BOOT_FLASH_IMAGE_SIZE : 0U;
        status = (uint8_t)check_image(data + 4U, device, image.size, capacity);
        if (status == CHECK_IMAGE_OK) {
            status = (uint8_t)BootUpgrade_Begin(session, &image);
            if (status == BOOT_UPGRADE_OK) {
                info->owner = source;
            }
        }
        break;
    case IMAGE_DATA_REQUEST:
        if (size <= 8U) {
            return 0U;
        }
        status = (uint8_t)BootUpgrade_Data(session, token, read_le32(data + 4U), data + 8U, size - 8U);
        break;
    case END_IMAGE_REQUEST:
    case ABORT_IMAGE_REQUEST:
        if (size != 4U) {
            return 0U;
        }
        status = (uint8_t)(command == END_IMAGE_REQUEST ? BootUpgrade_End(session, token)
                                                       : BootUpgrade_Abort(session, token));
        if (command == ABORT_IMAGE_REQUEST && status == BOOT_UPGRADE_OK) {
            info->owner = 0;
        }
        break;
    default:
        return 0U;
    }

    reply[0] = status;
    write_le32(reply + 1U, token);
    write_le32(reply + 5U, session->image.token == token ? session->offset : 0U);
    return TRANSFER_REPLY_SIZE;
}

uint16_t BootInfo_ReceiveByte(BootInfoReceiver *receiver, BootInfoSession *session, uint8_t byte,
                              const BootDeviceIdentity *device,
                              uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE])
{
#ifdef BOOT_TARGET_PROBE_REPLY
    static const char probe_reply[] = BOOT_TARGET_PROBE_REPLY;
#endif
    uint16_t payload_size;
    uint16_t frame_size;
    uint8_t command;

#ifdef BOOT_TARGET_PROBE_REPLY
    if (receiver->allow_text_probe != 0U && receiver->count == 0U && byte == '?') {
        receiver->hold_boot = 1U;
        memcpy(reply, probe_reply, sizeof(probe_reply) - 1U);
        return (uint16_t)(sizeof(probe_reply) - 1U);
    }
#endif
    if (receiver->count == 0U && byte != FRAME_START_1) {
        return 0U;
    }
    if (receiver->count == 1U && byte != FRAME_START_2) {
        receiver->count = byte == FRAME_START_1 ? 1U : 0U;
        return 0U;
    }

    receiver->bytes[receiver->count++] = byte;
    if (receiver->count < HEADER_SIZE) {
        return 0U;
    }
    payload_size = read_le16(receiver->bytes + 5U);
    if (payload_size > BOOT_INFO_MAX_REQUEST_SIZE - FRAME_OVERHEAD) {
        receiver->count = 0U;
        return 0U;
    }
    frame_size = FRAME_OVERHEAD + payload_size;
    if (receiver->count < frame_size) {
        return 0U;
    }
    receiver->count = 0U;

    if (receiver->bytes[2] != PROTOCOL_VERSION ||
        read_le16(receiver->bytes + frame_size - 2U) != crc16(receiver->bytes + 2U, 5U + payload_size)) {
        return 0U;
    }

    command = receiver->bytes[3];
    switch (command) {
    case INFO_REQUEST:
    case IDENTIFY_REQUEST:
    case IDENTIFY_BOARD_REQUEST:
        if (payload_size != 0U) {
            return 0U;
        }
        payload_size = write_device_info(reply + HEADER_SIZE, command, device);
        break;
    case CHECK_IMAGE_REQUEST:
        if (payload_size != CHECK_IMAGE_PAYLOAD_SIZE) {
            return 0U;
        }
        write_image_check(reply + HEADER_SIZE, receiver->bytes + HEADER_SIZE, device);
        payload_size = CHECK_IMAGE_REPLY_SIZE;
        break;
    case BOOT_INFO_APP_STATUS_REQUEST: {
        BootRecordInfo image = {0};
        uint8_t *out = reply + HEADER_SIZE;
        uint32_t version;

        if (payload_size != 0U) {
            return 0U;
        }
        /* Never treat an erased area in an active transfer as a new board. */
        out[0] = session->upgrade.state == BOOT_UPGRADE_RECEIVING
                 ? (uint8_t)BOOT_UPGRADE_BUSY : (uint8_t)BootApp_Query(&image);
        write_le32(out + 1U, image.image_size);
        write_le32(out + 5U, image.image_crc32);
        version = out[0] == BOOT_APP_OK ? image.app_version : 0U;
        out[9] = (uint8_t)(version >> 24);
        out[10] = (uint8_t)version;
        out[11] = (uint8_t)(version >> 8);
        out[12] = (uint8_t)(version >> 16);
        payload_size = APP_STATUS_REPLY_SIZE;
        break;
    }
    case RUN_APP_REQUEST: {
        BootRecordInfo image = {0};
        BootAppStatus status;

        if (payload_size != 0U) {
            return 0U;
        }
        status = session->upgrade.state == BOOT_UPGRADE_RECEIVING ? BOOT_APP_NO_RECORD
                                                                 : BootApp_Validate(&image);
        reply[HEADER_SIZE] = (uint8_t)status;
        write_le32(reply + HEADER_SIZE + 1U, image.image_size);
        write_le32(reply + HEADER_SIZE + 5U, image.image_crc32);
        payload_size = RUN_APP_REPLY_SIZE;
        if (status == BOOT_APP_OK) {
            receiver->run_requested = 1U;
        }
        break;
    }
    case BEGIN_IMAGE_REQUEST:
    case IMAGE_DATA_REQUEST:
    case END_IMAGE_REQUEST:
    case ABORT_IMAGE_REQUEST:
        payload_size = transfer_image(command, receiver->bytes + HEADER_SIZE, payload_size,
                                      device, session, receiver, reply + HEADER_SIZE);
        if (payload_size == 0U) {
            return 0U;
        }
        break;
    default:
        return 0U;
    }

    receiver->hold_boot = (uint8_t)(command != BOOT_INFO_APP_STATUS_REQUEST);
    reply[0] = FRAME_START_1;
    reply[1] = FRAME_START_2;
    reply[2] = PROTOCOL_VERSION;
    reply[3] = (uint8_t)(command | REPLY_FLAG);
    reply[4] = receiver->bytes[4];
    write_le16(reply + 5U, payload_size);
    write_le16(reply + HEADER_SIZE + payload_size, crc16(reply + 2U, 5U + payload_size));
    return FRAME_OVERHEAD + payload_size;
}
