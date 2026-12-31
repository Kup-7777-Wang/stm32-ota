#include "ota_route.h"

static uint16_t read_u16(const uint8_t *bytes)
{
    return (uint16_t)(bytes[0] | ((uint16_t)bytes[1] << 8));
}

static void write_u16(uint8_t *bytes, uint16_t value)
{
    bytes[0] = (uint8_t)value;
    bytes[1] = (uint8_t)(value >> 8);
}

static uint16_t crc16(const uint8_t *bytes, uint16_t size)
{
    uint16_t crc = 0xFFFFU;
    unsigned bit;

    while (size-- != 0U) {
        crc ^= (uint16_t)((uint16_t)*bytes++ << 8);
        for (bit = 0U; bit < 8U; ++bit) {
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) != 0U ? 0x1021U : 0U));
        }
    }
    return crc;
}

static uint8_t valid_frame(const uint8_t *frame, uint16_t size)
{
    return size >= OTA_ROUTE_OVERHEAD && frame[0] == 0xA5U && frame[1] == 0x5AU && frame[2] == 1U &&
           read_u16(frame + 5U) == size - OTA_ROUTE_OVERHEAD &&
           read_u16(frame + size - 2U) == crc16(frame + 2U, size - 4U);
}

uint16_t OtaRoute_ReceiveByte(OtaRouteReceiver *receiver, uint8_t byte)
{
    return OtaRoute_ReceiveByteInto(receiver->bytes, sizeof(receiver->bytes), &receiver->count, byte);
}

uint16_t OtaRoute_ReceiveByteInto(uint8_t *frame, uint16_t capacity, uint16_t *count, uint8_t byte)
{
    uint16_t payload_size;
    uint16_t size;

    if (capacity < OTA_ROUTE_OVERHEAD || *count >= capacity) {
        *count = 0U;
        return 0U;
    }
    if (*count == 0U && byte != 0xA5U) {
        return 0U;
    }
    if (*count == 1U && byte != 0x5AU) {
        *count = byte == 0xA5U ? 1U : 0U;
        return 0U;
    }
    frame[(*count)++] = byte;
    if (*count < OTA_ROUTE_HEADER_SIZE) {
        return 0U;
    }
    payload_size = read_u16(frame + 5U);
    if (payload_size > capacity - OTA_ROUTE_OVERHEAD) {
        *count = 0U;
        return 0U;
    }
    size = OTA_ROUTE_OVERHEAD + payload_size;
    if (*count < size) {
        return 0U;
    }
    *count = 0U;
    return valid_frame(frame, size) ? size : 0U;
}

static int hex_digit(uint8_t byte)
{
    if (byte >= '0' && byte <= '9') {
        return (int)(byte - '0');
    }
    if (byte >= 'A' && byte <= 'F') {
        return (int)(byte - 'A') + 10;
    }
    return -1;
}

static uint16_t decode(const uint8_t *encoded, uint16_t encoded_size, uint8_t *inner, uint16_t capacity)
{
    uint16_t size = encoded_size / 2U;
    uint16_t index;

    if ((encoded_size & 1U) != 0U || size < OTA_ROUTE_OVERHEAD || size > capacity) {
        return 0U;
    }
    for (index = 0U; index < size; ++index) {
        int high = hex_digit(encoded[2U * index]);
        int low = hex_digit(encoded[2U * index + 1U]);
        if (high < 0 || low < 0) {
            return 0U;
        }
        inner[index] = (uint8_t)((high << 4) | low);
    }
    return valid_frame(inner, size) ? size : 0U;
}

static uint8_t matches_target(const uint8_t *frame, uint16_t board, uint16_t node)
{
    return read_u16(frame + OTA_ROUTE_HEADER_SIZE) == board &&
           read_u16(frame + OTA_ROUTE_HEADER_SIZE + 2U) == node;
}

uint16_t OtaRoute_UnwrapRequest(const uint8_t *frame, uint16_t size, uint16_t board, uint16_t node,
                               uint8_t *inner, uint16_t capacity)
{
    const uint16_t prefix = OTA_ROUTE_OVERHEAD + 4U;
    uint16_t length;

    if (size < prefix || frame[3] != OTA_ROUTE_REQUEST ||
        !valid_frame(frame, size) || !matches_target(frame, board, node)) {
        return 0U;
    }
    length = decode(frame + OTA_ROUTE_HEADER_SIZE + 4U, size - prefix, inner, capacity);
    if (length == 0U || inner[4] != frame[4]) {
        return 0U;
    }
    /* APP_STATUS has no payload. Never admit nested route frames (0x18). */
    return ((inner[3] >= 1U && inner[3] <= 3U) || (inner[3] >= 0x10U && inner[3] <= 0x17U) ||
            (inner[3] == 0x19U && length == OTA_ROUTE_OVERHEAD)) ? length : 0U;
}

uint16_t OtaRoute_UnwrapPumpRequest(const uint8_t *frame, uint16_t size, uint8_t *inner, uint16_t capacity)
{
    return OtaRoute_UnwrapRequest(frame, size, OTA_ROUTE_PUMP_BOARD, OTA_ROUTE_PUMP_NODE, inner, capacity);
}

uint16_t OtaRoute_UnwrapIc1000Request(const uint8_t *frame, uint16_t size, OtaRouteAddress *target,
                                     uint8_t *inner, uint16_t capacity)
{
    if (size < OTA_ROUTE_OVERHEAD + 4U) {
        return 0U;
    }

    target->board = read_u16(frame + OTA_ROUTE_HEADER_SIZE);
    target->node = read_u16(frame + OTA_ROUTE_HEADER_SIZE + 2U);
    if ((target->board == OTA_ROUTE_PUMP_BOARD && target->node == OTA_ROUTE_PUMP_NODE) ||
        (target->board == OTA_ROUTE_EG_BOARD && target->node == OTA_ROUTE_EG_NODE)) {
        return OtaRoute_UnwrapRequest(frame, size, target->board, target->node, inner, capacity);
    }
    return 0U;
}

uint32_t OtaRoute_ReplyTimeoutMs(uint8_t command)
{
    if (command == 0x11U || command == 0x13U) {
        return 15000U; /* Flash erase or full-image verification. */
    }
    if (command == 0x12U || command == 0x15U || command == 0x19U) {
        return 1200U;
    }
    return 200U;
}

uint16_t OtaRoute_WrapReply(uint16_t board, uint16_t node, uint8_t sequence, OtaRouteStatus status,
                           const uint8_t *inner, uint16_t length, uint8_t reply[OTA_ROUTE_REPLY_MAX])
{
    static const char hex[] = "0123456789ABCDEF";
    uint16_t payload_size;
    uint16_t size;
    uint16_t index;

    if (status != OTA_ROUTE_OK) {
        length = 0U;
    } else if (length > OTA_ROUTE_APP_MAX || length < OTA_ROUTE_OVERHEAD || inner == 0) {
        return 0U;
    }
    payload_size = 5U + 2U * length;
    size = OTA_ROUTE_OVERHEAD + payload_size;
    reply[0] = 0xA5U;
    reply[1] = 0x5AU;
    reply[2] = 1U;
    reply[3] = OTA_ROUTE_REPLY;
    reply[4] = sequence;
    write_u16(reply + 5U, payload_size);
    write_u16(reply + 7U, board);
    write_u16(reply + 9U, node);
    reply[11] = (uint8_t)status;
    for (index = 0U; index < length; ++index) {
        reply[12U + 2U * index] = (uint8_t)hex[inner[index] >> 4];
        reply[13U + 2U * index] = (uint8_t)hex[inner[index] & 0x0FU];
    }
    write_u16(reply + size - 2U, crc16(reply + 2U, size - 4U));
    return size;
}

uint16_t OtaRoute_WrapPumpReply(uint8_t sequence, OtaRouteStatus status, const uint8_t *inner, uint16_t length,
                               uint8_t reply[OTA_ROUTE_REPLY_MAX])
{
    return OtaRoute_WrapReply(OTA_ROUTE_PUMP_BOARD, OTA_ROUTE_PUMP_NODE, sequence, status, inner, length, reply);
}

uint8_t OtaRoute_CheckReply(const uint8_t *frame, uint16_t size, OtaRouteAddress target,
                            uint8_t sequence, uint8_t expectedCommand)
{
    uint8_t inner[OTA_ROUTE_APP_MAX];
    const uint16_t prefix = OTA_ROUTE_OVERHEAD + 5U;
    uint16_t length;

    if (size < prefix || frame[3] != OTA_ROUTE_REPLY || frame[4] != sequence ||
        !valid_frame(frame, size) || !matches_target(frame, target.board, target.node) ||
        frame[11] != OTA_ROUTE_OK) {
        return 0U;
    }
    length = decode(frame + OTA_ROUTE_HEADER_SIZE + 5U, size - prefix, inner, sizeof(inner));
    return length != 0U && inner[3] == expectedCommand && inner[4] == sequence;
}

uint8_t OtaRoute_CheckPumpReply(const uint8_t *frame, uint16_t size, uint8_t sequence, uint8_t expectedCommand)
{
    const OtaRouteAddress pump = {OTA_ROUTE_PUMP_BOARD, OTA_ROUTE_PUMP_NODE};
    return OtaRoute_CheckReply(frame, size, pump, sequence, expectedCommand);
}
