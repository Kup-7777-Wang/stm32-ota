#include "ota_app.h"

#define FRAME_START_1 0xA5U
#define FRAME_START_2 0x5AU
#define PROTOCOL_VERSION 1U
#define REPLY_FLAG 0x80U
#define HEADER_SIZE 7U
#define FRAME_OVERHEAD 9U
#define APP_IDENTIFY 0x16U
#define ENTER_BOOTLOADER 0x17U
#define IDENTIFY_REPLY_SIZE 28U
#define ENTER_REQUEST_SIZE 16U

enum {
    ENTER_ACCEPTED,
    ENTER_WRONG_TARGET,
    ENTER_BUSY
};

static uint16_t read_le16(const uint8_t *data)
{
    return (uint16_t)((uint16_t)data[0] | ((uint16_t)data[1] << 8));
}

static void write_le16(uint8_t *data, uint16_t value)
{
    data[0] = (uint8_t)value;
    data[1] = (uint8_t)(value >> 8);
}

static uint16_t crc16(const uint8_t *data, size_t length)
{
    uint16_t crc = 0xFFFFU;
    size_t index;
    unsigned bit;

    for (index = 0U; index < length; ++index) {
        crc ^= (uint16_t)((uint16_t)data[index] << 8);
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) != 0U ? 0x1021U : 0U));
        }
    }
    return crc;
}

static void write_identity(uint8_t *out, const OtaAppIdentity *identity)
{
    size_t index;

    write_le16(out, identity->chip);
    out[2] = 2U; /* Running APP. */
    out[3] = identity->version_major;
    out[4] = identity->version_minor;
    out[5] = identity->version_patch;
    write_le16(out + 6U, identity->flash_kib);
    write_le16(out + 8U, identity->instrument);
    write_le16(out + 10U, identity->role);
    write_le16(out + 12U, identity->node);
    for (index = 0U; index < OTA_APP_UID_SIZE; ++index) {
        out[14U + index] = identity->uid[index];
    }
    write_le16(out + 26U, identity->board);
}

static uint8_t enter_status(const OtaApp *app, const uint8_t *target)
{
    size_t index;

    if (read_le16(target) != app->identity->board || read_le16(target + 2U) != app->identity->node) {
        return ENTER_WRONG_TARGET;
    }
    for (index = 0U; index < OTA_APP_UID_SIZE; ++index) {
        if (target[4U + index] != app->identity->uid[index]) {
            return ENTER_WRONG_TARGET;
        }
    }
    if (app->can_enter_bootloader == NULL || !app->can_enter_bootloader(app->context)) {
        return ENTER_BUSY;
    }
    return ENTER_ACCEPTED;
}

void OtaApp_Init(OtaApp *app, const OtaAppIdentity *identity,
                 bool (*can_enter_bootloader)(void *context), void *context)
{
    app->identity = identity;
    app->can_enter_bootloader = can_enter_bootloader;
    app->context = context;
    app->received = 0U;
    app->last_rx_ms = 0U;
}

bool OtaApp_ReceiveByte(OtaApp *app, uint8_t byte, uint32_t now_ms, OtaAppReply *reply)
{
    uint8_t *request = app->request;
    uint8_t *response = reply->bytes;
    uint16_t payload_size;
    uint8_t command;

    if (app->received != 0U && now_ms - app->last_rx_ms >= OTA_APP_FRAME_TIMEOUT_MS) {
        app->received = 0U;
    }
    app->last_rx_ms = now_ms;

    if (app->received == 0U && byte != FRAME_START_1) {
        return false;
    }
    if (app->received == 1U && byte != FRAME_START_2) {
        app->received = byte == FRAME_START_1 ? 1U : 0U;
        return false;
    }
    request[app->received++] = byte;
    if (app->received < HEADER_SIZE) {
        return false;
    }

    payload_size = read_le16(request + 5U);
    if (payload_size > OTA_APP_MAX_REQUEST_SIZE - FRAME_OVERHEAD) {
        app->received = 0U;
        return false;
    }
    if (app->received < FRAME_OVERHEAD + payload_size) {
        return false;
    }
    app->received = 0U;
    if (request[2] != PROTOCOL_VERSION ||
        read_le16(request + HEADER_SIZE + payload_size) != crc16(request + 2U, 5U + payload_size)) {
        return false;
    }

    command = request[3];
    reply->reset_after_tx = false;
    if (command == APP_IDENTIFY && payload_size == 0U) {
        write_identity(response + HEADER_SIZE, app->identity);
        payload_size = IDENTIFY_REPLY_SIZE;
    } else if (command == ENTER_BOOTLOADER && payload_size == ENTER_REQUEST_SIZE) {
        response[HEADER_SIZE] = enter_status(app, request + HEADER_SIZE);
        reply->reset_after_tx = response[HEADER_SIZE] == ENTER_ACCEPTED;
        payload_size = 1U;
    } else {
        return false;
    }

    response[0] = FRAME_START_1;
    response[1] = FRAME_START_2;
    response[2] = PROTOCOL_VERSION;
    response[3] = (uint8_t)(command | REPLY_FLAG);
    response[4] = request[4];
    write_le16(response + 5U, payload_size);
    write_le16(response + HEADER_SIZE + payload_size, crc16(response + 2U, 5U + payload_size));
    reply->length = FRAME_OVERHEAD + payload_size;
    return true;
}
