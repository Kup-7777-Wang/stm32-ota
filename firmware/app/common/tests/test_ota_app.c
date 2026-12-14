#include "ota_app.h"

static const OtaAppIdentity identity = {
    0x0103U, 1U, 0U, 0U, 256U, 0x7FFFU, 3U, 103U,
    {0x33U, 0xFFU, 0xD7U, 0x05U, 0x47U, 0x58U, 0x38U, 0x35U, 0x28U, 0x90U, 0x02U, 0x57U},
    16U
};
static const uint8_t identify[] = {0xA5, 0x5A, 0x01, 0x16, 0x42, 0x00, 0x00, 0xAE, 0xF4};
static const uint8_t identity_reply[] = {
    0xA5, 0x5A, 0x01, 0x96, 0x42, 0x1C, 0x00, 0x03, 0x01, 0x02, 0x01, 0x00, 0x00, 0x00, 0x01,
    0xFF, 0x7F, 0x03, 0x00, 0x67, 0x00, 0x33, 0xFF, 0xD7, 0x05, 0x47, 0x58, 0x38, 0x35, 0x28,
    0x90, 0x02, 0x57, 0x10, 0x00, 0xE1, 0x68
};
static const uint8_t enter[] = {
    0xA5, 0x5A, 0x01, 0x17, 0x43, 0x10, 0x00, 0x10, 0x00, 0x67, 0x00, 0x33, 0xFF, 0xD7, 0x05,
    0x47, 0x58, 0x38, 0x35, 0x28, 0x90, 0x02, 0x57, 0x39, 0xEA
};
static const uint8_t enter_ok[] = {0xA5, 0x5A, 0x01, 0x97, 0x43, 0x01, 0x00, 0x00, 0x9E, 0xC8};
static const uint8_t enter_wrong[] = {0xA5, 0x5A, 0x01, 0x97, 0x43, 0x01, 0x00, 0x01, 0xBF, 0xD8};
static const uint8_t enter_busy[] = {0xA5, 0x5A, 0x01, 0x97, 0x43, 0x01, 0x00, 0x02, 0xDC, 0xE8};
static const uint8_t boot_info[] = {0xA5, 0x5A, 0x01, 0x01, 0x42, 0x00, 0x00, 0x24, 0xBE};

static bool is_ready(void *context)
{
    return *(const bool *)context;
}

static bool feed(OtaApp *app, const uint8_t *bytes, size_t length, uint32_t time, OtaAppReply *reply)
{
    size_t index;
    bool produced = false;

    for (index = 0U; index < length; ++index) {
        if (OtaApp_ReceiveByte(app, bytes[index], time, reply)) {
            produced = true;
        }
    }
    return produced;
}

static bool matches(const OtaAppReply *reply, const uint8_t *expected, size_t length, bool reset)
{
    size_t index;

    if (reply->length != length || reply->reset_after_tx != reset) {
        return false;
    }
    for (index = 0U; index < length; ++index) {
        if (reply->bytes[index] != expected[index]) {
            return false;
        }
    }
    return true;
}

static void refresh_frame_crc(uint8_t *bytes, size_t length)
{
    uint32_t crc = 0xFFFFU;
    size_t index;
    int bit;

    for (index = 2U; index < length - 2U; ++index) {
        for (bit = 7; bit >= 0; --bit) {
            const uint32_t feedback = ((crc >> 15) ^ (bytes[index] >> bit)) & 1U;
            crc = ((crc << 1) & 0xFFFFU) ^ (feedback != 0U ? 0x1021U : 0U);
        }
    }
    bytes[length - 2U] = (uint8_t)crc;
    bytes[length - 1U] = (uint8_t)(crc >> 8);
}

int OtaApp_RunTests(void)
{
    OtaApp app;
    OtaAppReply reply;
    uint8_t changed[sizeof(enter)];
    bool ready = true;
    size_t index;

    OtaApp_Init(&app, &identity, is_ready, &ready);
    if (!feed(&app, identify, sizeof(identify), 10U, &reply) ||
        !matches(&reply, identity_reply, sizeof(identity_reply), false)) {
        return 1;
    }
    if (!feed(&app, enter, sizeof(enter), 11U, &reply) ||
        !matches(&reply, enter_ok, sizeof(enter_ok), true)) {
        return 2;
    }
    for (index = 0U; index < sizeof(enter); ++index) {
        changed[index] = enter[index];
    }
    changed[11] ^= 1U;
    refresh_frame_crc(changed, sizeof(changed));
    if (!feed(&app, changed, sizeof(changed), 12U, &reply) ||
        !matches(&reply, enter_wrong, sizeof(enter_wrong), false)) {
        return 3;
    }
    changed[11] ^= 1U;
    changed[7] ^= 1U;
    refresh_frame_crc(changed, sizeof(changed));
    if (!feed(&app, changed, sizeof(changed), 13U, &reply) ||
        !matches(&reply, enter_wrong, sizeof(enter_wrong), false)) {
        return 4;
    }
    ready = false;
    if (!feed(&app, enter, sizeof(enter), 14U, &reply) ||
        !matches(&reply, enter_busy, sizeof(enter_busy), false)) {
        return 5;
    }
    changed[sizeof(changed) - 1U] ^= 1U;
    if (feed(&app, changed, sizeof(changed), 15U, &reply)) {
        return 6;
    }
    if (feed(&app, boot_info, sizeof(boot_info), 16U, &reply)) {
        return 7;
    }
    if (feed(&app, enter, 4U, 0xFFFFFFFAU, &reply) ||
        !feed(&app, identify, sizeof(identify), 20U, &reply) ||
        !matches(&reply, identity_reply, sizeof(identity_reply), false)) {
        return 8;
    }
    OtaApp_Init(&app, &identity, NULL, NULL);
    if (!feed(&app, enter, sizeof(enter), 21U, &reply) ||
        !matches(&reply, enter_busy, sizeof(enter_busy), false)) {
        return 9;
    }
    return 0;
}

#ifdef OTA_APP_TEST_MAIN
int main(void)
{
    return OtaApp_RunTests();
}
#endif
