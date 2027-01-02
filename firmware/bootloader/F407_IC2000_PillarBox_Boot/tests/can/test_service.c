/* Host tests for the real BootService, route decoder and F407 Flash drivers.
 * The CAN stub supplies the ISO-TP payload, not individual bus frames. */
#include "boot_service.h"
#include "boot_can.h"
#include "boot_board_identity.h"
#include "boot_app.h"
#include "ota_route.h"

static const OtaRouteAddress pillar = {5U, BOOT_NODE_ID};
static unsigned line, step, replies, jumps, resets, status_only;
static uint32_t ticks;
static uint8_t cmd;
static uint8_t packet[OTA_ROUTE_REQUEST_SIZE(BOOT_INFO_MAX_REQUEST_SIZE)];

#define VERIFY(test) do { if (!(test) && line == 0U) line = __LINE__; } while (0)

static void put16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)v;
    p[1] = (uint8_t)(v >> 8);
}

static void put32(uint8_t *p, uint32_t v)
{
    put16(p, (uint16_t)v);
    put16(p + 2, (uint16_t)(v >> 16));
}

static void seal(uint8_t *f, uint16_t n)
{
    uint16_t crc = 0xFFFFU;
    unsigned i, b;
    put16(f + 5, (uint16_t)(n - 9U));
    for (i = 2; i < n - 2U; ++i) {
        crc ^= (uint16_t)(f[i] << 8);
        for (b = 0; b < 8; ++b)
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) ? 0x1021U : 0U));
    }
    put16(f + n - 2, crc);
}

static uint16_t route(uint8_t command, const uint8_t *body, uint16_t length)
{
    static const char hex[] = "0123456789ABCDEF";
    uint8_t inner[BOOT_INFO_MAX_REQUEST_SIZE] = {0xA5, 0x5A, 1};
    uint16_t n = (uint16_t)(length + 9U);
    uint16_t total = (uint16_t)OTA_ROUTE_REQUEST_SIZE(n);
    unsigned i;
    cmd = command;
    inner[3] = command;
    inner[4] = (uint8_t)step;
    for (i = 0; i < length; ++i) inner[7+i] = body[i];
    seal(inner, n);
    packet[0] = 0xA5;
    packet[1] = 0x5A;
    packet[2] = 1;
    packet[3] = 0x18;
    packet[4] = (uint8_t)step;
    put16(packet + 7, pillar.board);
    put16(packet + 9, pillar.node);
    for (i = 0; i < n; ++i) {
        packet[11+2*i] = (uint8_t)hex[inner[i] >> 4];
        packet[12+2*i] = (uint8_t)hex[inner[i] & 15U];
    }
    seal(packet, total);
    return total;
}

void BootCan_Start(uint32_t rx, uint32_t tx)
{
    VERIFY(rx == (0x18DA00F1U | (BOOT_NODE_ID << 8)));
    VERIFY(tx == (0x18DAF100U | BOOT_NODE_ID));
}

uint32_t HAL_GetTick(void) { return ticks; }
void BootJump_Request(void) { ++jumps; }
void Test_Reset(void) { ++resets; }

uint16_t BootCan_Read(const uint8_t **p)
{
    uint8_t body[520] = {42};
    uint16_t n;
    unsigned i;
    *p = packet;
    ++step;
    if (status_only) {
        ticks = 5001;
        return step == 1 ? route(0x19, 0, 0) : 0;
    }
    switch (step) {
    case 1: /* Different node, same board. */
    case 2: /* Different board, same node. */
    case 3: /* Damaged outer checksum. */
        n = route(0x03, 0, 0);
        if (step == 3) packet[n-1] ^= 1;
        else {
            packet[step == 1 ? 9 : 7] ^= 1;
            seal(packet, n);
        }
        return n;
    case 4:
        ticks = 5001; /* Identify must lock Boot even at the deadline. */
        return route(0x03, 0, 0);
    case 5:
    case 6:
        put16(body + 4, pillar.board);
        put16(body + 6, pillar.node);
        for (i = 0; i < 12; ++i) body[8+i] = (uint8_t)(i+1);
        put32(body + 20, 513);
        put32(body + 24, 0xC244A48BU);
        put32(body + 28, 0x20020000U);
        put32(body + 32, 0x08040009U);
        put32(body + 36, 0x08040000U);
        body[40] = 2;
        return step == 5 ? route(0x10, body + 4, 24) : route(0x11, body, 43);
    case 7:
        put32(body + 8, 0x20020000U);
        put32(body + 12, 0x08040009U);
        for (i = 8; i < 512; ++i) body[8+i] = (uint8_t)i;
        n = route(0x12, body, 520);
        VERIFY(n == 1071);
        return n;
    case 8:
        put32(body + 4, 512);
        return route(0x12, body, 9);
    case 9: return route(0x13, body, 4);
    case 10: /* Simulate a lost CAN transmit completion. */
    case 12: return route(0x15, 0, 0);
    case 11: return route(0x19, 0, 0);
    default: return 0;
    }
}

static unsigned nibble(uint8_t v)
{
    return v <= '9' ? (unsigned)v - '0' : (unsigned)v - 'A' + 10U;
}

HAL_StatusTypeDef BootCan_Reply(const uint8_t *data, uint16_t count)
{
    uint8_t payload[28] = {0};
    unsigned i;
    ++replies;
    VERIFY(status_only || step >= 4);
    VERIFY(OtaRoute_CheckReply(data, count, pillar, (uint8_t)step, (uint8_t)(cmd | 0x80)));
    if (line) return HAL_ERROR;
    for (i = 0; i < (count - 32U) / 2U && i < sizeof(payload); ++i)
        payload[i] = (uint8_t)((nibble(data[26+2*i]) << 4) | nibble(data[27+2*i]));
    if (cmd == 3) {
        VERIFY(count == 88 && payload[0] == 7 && payload[1] == 4 && payload[2] == 1);
        VERIFY(payload[6] == 0 && payload[7] == 4 && payload[8] == 1 && payload[10] == 2);
        VERIFY(payload[12] == BOOT_NODE_ID && payload[26] == 5);
        for (i = 0; i < 12; ++i) VERIFY(payload[14+i] == i+1);
    } else {
        VERIFY(payload[0] == 0);
        if (cmd == 0x12) VERIFY(payload[5] == step - 7U && payload[6] == 2);
        if (cmd == 0x19) VERIFY(payload[9] == 1 && payload[10] == (status_only ? 1 : 2));
    }
    return step == 10 ? HAL_ERROR : HAL_OK;
}

/* Run after test_flash() has committed a valid 513-byte image. */
int test_service(void)
{
    status_only = 1;
    BootService_Run();
    VERIFY(step == 1 && replies == 1 && jumps == 1 && resets == 1);
    status_only = ticks = step = replies = jumps = resets = 0;
    BootService_Run();
    VERIFY(step == 12 && replies == 9 && jumps == 1 && resets == 1);
    return (int)line;
}
