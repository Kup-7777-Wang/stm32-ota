#include "ota_app_poll.h"

static const OtaAppIdentity identity = {
    0x0103U, 1U, 0U, 0U, 256U, 0x7FFFU, 3U, 103U,
    {0x33, 0xFF, 0xD7, 0x05, 0x47, 0x58, 0x38, 0x35, 0x28, 0x90, 0x02, 0x57}, 16U
};
static const uint8_t identify[] = {0xA5, 0x5A, 1, 0x16, 0x42, 0, 0, 0xAE, 0xF4};
static const uint8_t enter[] = {
    0xA5, 0x5A, 1, 0x17, 0x43, 0x10, 0, 0x10, 0, 0x67, 0, 0x33, 0xFF, 0xD7, 0x05,
    0x47, 0x58, 0x38, 0x35, 0x28, 0x90, 0x02, 0x57, 0x39, 0xEA
};

typedef struct {
    bool allowed;
    unsigned calls;
} Readiness;

static bool can_enter(void *context)
{
    Readiness *ready = context;
    ++ready->calls;
    return ready->allowed;
}

static void set_crc(uint8_t *frame, size_t size)
{
    uint32_t crc = 0xFFFFU;
    size_t index;
    int bit;

    for (index = 2U; index < size - 2U; ++index) {
        for (bit = 7; bit >= 0; --bit) {
            uint32_t carry = ((crc >> 15) ^ (frame[index] >> bit)) & 1U;
            crc = ((crc << 1) & 0xFFFFU) ^ (carry != 0U ? 0x1021U : 0U);
        }
    }
    frame[size - 2U] = (uint8_t)crc;
    frame[size - 1U] = (uint8_t)(crc >> 8);
}

static size_t wrap(uint8_t *frame, uint8_t board, uint8_t node, const uint8_t *inner, size_t size)
{
    static const char hex[] = "0123456789ABCDEF";
    size_t index;

    frame[0] = 0xA5U;
    frame[1] = 0x5AU;
    frame[2] = 1U;
    frame[3] = 0x18U;
    frame[4] = inner[4];
    frame[5] = (uint8_t)(4U + 2U * size);
    frame[6] = 0U;
    frame[7] = board;
    frame[8] = 0U;
    frame[9] = node;
    frame[10] = 0U;
    for (index = 0U; index < size; ++index) {
        frame[11U + 2U * index] = (uint8_t)hex[inner[index] >> 4];
        frame[12U + 2U * index] = (uint8_t)hex[inner[index] & 15U];
    }
    set_crc(frame, 13U + 2U * size);
    return 13U + 2U * size;
}

int OtaApp_RunPollTests(void)
{
    OtaApp app;
    OtaAppIdentity gateway = identity;
    OtaAppReply legacy_reply;
    OtaAppPollResult result;
    Readiness ready = {false, 0U};
    const OtaRouteAddress pump = {16U, 103U};
    uint8_t wrapped[OTA_APP_POLL_MAX_REQUEST_SIZE];
    uint8_t stream[sizeof(identify) + sizeof(enter) + 2U];
    size_t size;
    size_t index;

    OtaApp_Init(&app, &identity, can_enter, &ready);
    for (index = 1U; index < sizeof(identify); ++index) {
        if (OtaApp_PollBuffer(&app, identify, index, OTA_APP_POLL_RAW, false, &result) != OTA_APP_POLL_WAIT ||
            result.consumed != 0U || result.reply_length != 0U) {
            return 1;
        }
    }
    if (OtaApp_PollBuffer(&app, identify, 6U, OTA_APP_POLL_RAW, true, &result) != OTA_APP_POLL_NOT_OTA ||
        OtaApp_PollBuffer(&app, identify, sizeof(identify), OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_NOT_OTA) {
        return 2;
    }
    for (index = 0U; index < sizeof(identify); ++index) {
        stream[index] = identify[index];
    }
    stream[sizeof(identify)] = 0xD5U;
    stream[sizeof(identify) + 1U] = 0xABU;
    if (OtaApp_PollBuffer(&app, stream, sizeof(identify) + 2U, OTA_APP_POLL_RAW, true, &result) != OTA_APP_POLL_CONSUMED ||
        result.consumed != sizeof(identify) || result.reply_length != 37U || result.reply[3] != 0x96U ||
        result.reset_after_tx || stream[result.consumed] != 0xD5U) {
        return 3;
    }
    if (OtaApp_PollBuffer(&app, stream + result.consumed, 2U, OTA_APP_POLL_RAW, false, &result) != OTA_APP_POLL_NOT_OTA ||
        result.consumed != 0U) {
        return 4;
    }
    stream[sizeof(identify) - 1U] ^= 1U;
    if (OtaApp_PollBuffer(&app, stream, sizeof(identify), OTA_APP_POLL_RAW, false, &result) != OTA_APP_POLL_NOT_OTA ||
        result.consumed != 0U || ready.calls != 0U) {
        return 5;
    }
    stream[3] = 0x01U;
    if (OtaApp_PollBuffer(&app, stream, 4U, OTA_APP_POLL_RAW, false, &result) != OTA_APP_POLL_NOT_OTA) {
        return 6;
    }
    if (OtaApp_PollBuffer(&app, enter, sizeof(enter), OTA_APP_POLL_RAW, false, &result) != OTA_APP_POLL_CONSUMED ||
        result.reply[7] != 2U || result.reset_after_tx || ready.calls != 1U) {
        return 7;
    }
    ready.allowed = true;
    (void)OtaApp_ReceiveByte(&app, 0xA5U, 11U, &legacy_reply);
    if (OtaApp_PollBuffer(&app, enter, sizeof(enter), OTA_APP_POLL_RAW, false, &result) != OTA_APP_POLL_CONSUMED ||
        result.reply[7] != 0U || !result.reset_after_tx || ready.calls != 2U || app.received != 1U) {
        return 8;
    }
    size = wrap(wrapped, 16U, 103U, enter, sizeof(enter));
    for (index = 1U; index < size; ++index) {
        if (OtaApp_PollBuffer(&app, wrapped, index, OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_WAIT ||
            result.consumed != 0U || ready.calls != 2U) {
            return 9;
        }
    }
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_CONSUMED ||
        result.consumed != size || !result.reset_after_tx || ready.calls != 3U ||
        OtaRoute_CheckReply(result.reply, (uint16_t)result.reply_length, pump, 0x43U, 0x97U) == 0U) {
        return 10;
    }
    size = wrap(wrapped, 11U, 108U, enter, sizeof(enter));
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_CONSUMED ||
        result.consumed != size || result.reply_length != 0U || result.reset_after_tx || ready.calls != 3U) {
        return 11;
    }
    size = wrap(wrapped, 16U, 103U, identify, sizeof(identify));
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_RAW | OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_CONSUMED ||
        result.reset_after_tx || OtaRoute_CheckReply(result.reply, (uint16_t)result.reply_length, pump, 0x42U, 0x96U) == 0U) {
        return 12;
    }
    wrapped[4] ^= 1U;
    set_crc(wrapped, size);
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_NOT_OTA ||
        result.consumed != 0U || result.reply_length != 0U) {
        return 13;
    }
    size = wrap(wrapped, 16U, 103U, identify, sizeof(identify));
    wrapped[22] = (uint8_t)'1';
    set_crc(wrapped, size);
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_ADDRESSED, false, &result) != OTA_APP_POLL_NOT_OTA ||
        result.consumed != 0U) {
        return 14;
    }

    /* The legacy main-board APP must forward these instead of answering locally. */
    gateway.chip = 0x0107U;
    gateway.instrument = 0x0003U;
    gateway.role = 4U;
    gateway.node = 107U;
    gateway.board = 9U;
    OtaApp_Init(&app, &gateway, can_enter, &ready);
    size = wrap(wrapped, 11U, 108U, identify, sizeof(identify));
    if (OtaApp_PollBuffer(&app, wrapped, size - 1U, OTA_APP_POLL_RAW | OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_WAIT ||
        result.consumed != 0U) {
        return 15;
    }
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_RAW | OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_FORWARD ||
        result.consumed != size || result.reply_length != 0U || result.reset_after_tx ||
        result.forward_target.board != 11U || result.forward_target.node != 108U || result.forward_sequence != 0x42U) {
        return 16;
    }
    size = wrap(wrapped, 16U, 103U, identify, sizeof(identify));
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_FORWARD ||
        result.forward_target.board != 16U || result.forward_target.node != 103U) {
        return 17;
    }
    wrapped[size - 1U] ^= 1U;
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_NOT_OTA ||
        result.consumed != 0U) {
        return 18;
    }
    size = wrap(wrapped, 9U, 107U, identify, sizeof(identify));
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_NOT_OTA ||
        result.consumed != 0U) {
        return 19;
    }
    size = wrap(wrapped, 16U, 103U, enter, sizeof(enter));
    if (OtaApp_PollBuffer(&app, wrapped, size, OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_NOT_OTA ||
        ready.calls != 3U || result.reset_after_tx) {
        return 20;
    }
    if (OtaApp_PollBuffer(&app, identify, sizeof(identify), OTA_APP_POLL_RAW | OTA_APP_POLL_GATEWAY_READ, false, &result) != OTA_APP_POLL_CONSUMED ||
        result.reply[3] != 0x96U || result.reply[33] != 9U || result.reset_after_tx) {
        return 21;
    }
    return 0;
}

#ifdef OTA_APP_POLL_TEST_MAIN
int main(void)
{
    return OtaApp_RunPollTests();
}
#endif
