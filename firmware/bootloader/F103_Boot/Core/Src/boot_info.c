#include "boot_info.h"
#include <string.h>

#define FRAME_START_1 0xA5U
#define FRAME_START_2 0x5AU
#define PROTOCOL_VERSION 1U
#define INFO_REQUEST 0x01U
#define INFO_REPLY 0x81U
#define INFO_PAYLOAD_SIZE 8U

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

uint16_t BootInfo_ReceiveByte(BootInfoReceiver *receiver, uint8_t byte, uint16_t flash_kib,
                              uint8_t reply[BOOT_INFO_REPLY_SIZE])
{
    static const char probe_reply[] = "F103_BOOT OK\r\n";
    uint16_t crc;

    if (receiver->count == 0U && byte == '?') {
        memcpy(reply, probe_reply, sizeof(probe_reply) - 1U);
        return (uint16_t)(sizeof(probe_reply) - 1U);
    }
    if (receiver->count == 0U && byte != FRAME_START_1) {
        return 0U;
    }
    if (receiver->count == 1U && byte != FRAME_START_2) {
        receiver->count = byte == FRAME_START_1 ? 1U : 0U;
        return 0U;
    }

    receiver->bytes[receiver->count++] = byte;
    if (receiver->count != BOOT_INFO_REQUEST_SIZE) {
        return 0U;
    }
    receiver->count = 0U;

    crc = crc16(receiver->bytes + 2U, 5U);
    if (receiver->bytes[2] != PROTOCOL_VERSION || receiver->bytes[3] != INFO_REQUEST ||
        receiver->bytes[5] != 0U || receiver->bytes[6] != 0U ||
        receiver->bytes[7] != (uint8_t)crc || receiver->bytes[8] != (uint8_t)(crc >> 8)) {
        return 0U;
    }

    reply[0] = FRAME_START_1;
    reply[1] = FRAME_START_2;
    reply[2] = PROTOCOL_VERSION;
    reply[3] = INFO_REPLY;
    reply[4] = receiver->bytes[4];
    reply[5] = INFO_PAYLOAD_SIZE;
    reply[6] = 0U;
    reply[7] = 0x03U; /* Target type 0x0103, little endian. */
    reply[8] = 0x01U;
    reply[9] = 0x01U; /* Bootloader mode. */
    reply[10] = 0U;   /* Bootloader version 0.1.0. */
    reply[11] = 1U;
    reply[12] = 0U;
    reply[13] = (uint8_t)flash_kib;
    reply[14] = (uint8_t)(flash_kib >> 8);
    crc = crc16(reply + 2U, 5U + INFO_PAYLOAD_SIZE);
    reply[15] = (uint8_t)crc;
    reply[16] = (uint8_t)(crc >> 8);
    return BOOT_INFO_REPLY_SIZE;
}
