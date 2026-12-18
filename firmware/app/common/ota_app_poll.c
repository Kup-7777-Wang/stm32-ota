#include "ota_app_poll.h"

#define APP_IDENTIFY 0x16U
#define ENTER_BOOTLOADER 0x17U
#define ENTER_PAYLOAD_SIZE 16U
#define ROUTE_ADDRESS_SIZE 4U
#define HEX_BYTES_PER_BYTE 2U
#define ROUTE_IDENTIFY_PAYLOAD_SIZE (ROUTE_ADDRESS_SIZE + HEX_BYTES_PER_BYTE * OTA_ROUTE_OVERHEAD)

static uint16_t read_le16(const uint8_t *bytes)
{
    return (uint16_t)(bytes[0] | ((uint16_t)bytes[1] << 8));
}

static bool accepts_app_command(uint8_t command, uint16_t payload_size)
{
    return (command == APP_IDENTIFY && payload_size == 0U) ||
           (command == ENTER_BOOTLOADER && payload_size == ENTER_PAYLOAD_SIZE);
}

static bool build_app_reply(const OtaApp *app, const uint8_t *frame, uint16_t size, OtaAppReply *reply)
{
    OtaApp packet;
    uint16_t index;

    OtaApp_Init(&packet, app->identity, app->can_enter_bootloader, app->context);
    for (index = 0U; index < size; ++index) {
        if (OtaApp_ReceiveByte(&packet, frame[index], 0U, reply)) {
            return index + 1U == size;
        }
    }
    return false;
}

OtaAppPollStatus OtaApp_PollBuffer(const OtaApp *app, const uint8_t *buffer, size_t available,
                                  uint8_t accepted_formats, bool partial_expired, OtaAppPollResult *result)
{
    static const uint8_t prefix[] = {0xA5U, 0x5AU, 1U};
    OtaAppPollStatus incomplete = partial_expired ? OTA_APP_POLL_NOT_OTA : OTA_APP_POLL_WAIT;
    uint16_t payload_size;
    uint16_t frame_size;
    size_t index;
    bool addressed;
    OtaAppReply reply;

    result->consumed = 0U;
    result->reply_length = 0U;
    result->reset_after_tx = false;
    if (available == 0U || accepted_formats == 0U) {
        return OTA_APP_POLL_NOT_OTA;
    }
    for (index = 0U; index < sizeof(prefix) && index < available; ++index) {
        if (buffer[index] != prefix[index]) {
            return OTA_APP_POLL_NOT_OTA;
        }
    }
    if (available < 4U) {
        return incomplete;
    }
    addressed = buffer[3] == OTA_ROUTE_REQUEST;
    if (addressed && (accepted_formats & (OTA_APP_POLL_ADDRESSED | OTA_APP_POLL_GATEWAY_READ)) == 0U) {
        return OTA_APP_POLL_NOT_OTA;
    }
    if (!addressed && ((accepted_formats & OTA_APP_POLL_RAW) == 0U ||
        (buffer[3] != APP_IDENTIFY && buffer[3] != ENTER_BOOTLOADER))) {
        return OTA_APP_POLL_NOT_OTA;
    }
    if (available < OTA_ROUTE_HEADER_SIZE) {
        return incomplete;
    }

    payload_size = read_le16(buffer + 5U);
    if (addressed) {
        const uint16_t enter_size = ROUTE_IDENTIFY_PAYLOAD_SIZE + HEX_BYTES_PER_BYTE * ENTER_PAYLOAD_SIZE;
        if (payload_size != ROUTE_IDENTIFY_PAYLOAD_SIZE &&
            ((accepted_formats & OTA_APP_POLL_ADDRESSED) == 0U || payload_size != enter_size)) {
            return OTA_APP_POLL_NOT_OTA;
        }
    } else if (!accepts_app_command(buffer[3], payload_size)) {
        return OTA_APP_POLL_NOT_OTA;
    }
    frame_size = OTA_ROUTE_OVERHEAD + payload_size;
    if (available < frame_size) {
        return incomplete;
    }

    if (addressed) {
        uint8_t inner[OTA_APP_MAX_REQUEST_SIZE];
        OtaRouteAddress target;

        if ((accepted_formats & OTA_APP_POLL_GATEWAY_READ) != 0U &&
            payload_size == ROUTE_IDENTIFY_PAYLOAD_SIZE &&
            OtaRoute_UnwrapIc1000Request(buffer, frame_size, &target, inner, sizeof(inner)) == OTA_ROUTE_OVERHEAD &&
            inner[3] == APP_IDENTIFY) {
            result->consumed = frame_size;
            result->forward_target = target;
            result->forward_sequence = buffer[4];
            return OTA_APP_POLL_FORWARD;
        }
        if ((accepted_formats & OTA_APP_POLL_ADDRESSED) == 0U) {
            return OTA_APP_POLL_NOT_OTA;
        }

        uint16_t board = read_le16(buffer + OTA_ROUTE_HEADER_SIZE);
        uint16_t node = read_le16(buffer + OTA_ROUTE_HEADER_SIZE + 2U);
        uint16_t size = OtaRoute_UnwrapRequest(buffer, frame_size, board, node, inner, sizeof(inner));

        if (size < OTA_ROUTE_OVERHEAD || !accepts_app_command(inner[3], size - OTA_ROUTE_OVERHEAD)) {
            return OTA_APP_POLL_NOT_OTA;
        }
        if (board != app->identity->board || node != app->identity->node) {
            result->consumed = frame_size;
            return OTA_APP_POLL_CONSUMED;
        }
        if (!build_app_reply(app, inner, size, &reply)) {
            return OTA_APP_POLL_NOT_OTA;
        }
        result->reply_length = OtaRoute_WrapReply(board, node, buffer[4], OTA_ROUTE_OK,
                                                  reply.bytes, (uint16_t)reply.length, result->reply);
    } else {
        if (!build_app_reply(app, buffer, frame_size, &reply)) {
            return OTA_APP_POLL_NOT_OTA;
        }
        for (index = 0U; index < reply.length; ++index) {
            result->reply[index] = reply.bytes[index];
        }
        result->reply_length = reply.length;
    }
    result->consumed = frame_size;
    result->reset_after_tx = reply.reset_after_tx && result->reply_length != 0U;
    return OTA_APP_POLL_CONSUMED;
}
