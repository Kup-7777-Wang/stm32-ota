/* Compile on a desktop with ../common/boot_info.c and boot_upgrade.c.
 * Include the production TCP source to drive one client at a time without
 * changing the firmware or entering the permanent RTOS accept loop. */
#include "../../Core/Src/boot_tcp.c"

#define CHECK(test) do { if (!(test)) return __LINE__; } while (0)
#define CRC32_SAMPLE 0x28B48260U /* 512 bytes: two vectors, then 504 zeroes */
static uint32_t tick, queued, received, released, closes, resets, requests;
static uint32_t linger_ms, fail_at, output_size, erase_count, validations;
static uint8_t silent, other_host, record_present;
static struct pbuf input[3];
static struct netconn client;
static uint8_t frames[720], output[256], flash[512];
static BootRecordInfo committed;

uint32_t HAL_GetTick(void) { return tick; }
void osDelay(uint32_t ms) { tick += ms; }
void BootJump_Request(void) { requests++; }
void NVIC_SystemReset(void) { resets++; }

uint16_t BootFlash_DeviceSizeKiB(void) { return BOOT_FLASH_DEVICE_KIB; }
BootFlashStatus BootFlash_Erase(uint32_t offset, uint32_t size)
{
    if (offset != 0U || size != BOOT_FLASH_PAGE_SIZE) return BOOT_FLASH_OUT_OF_RANGE;
    erase_count++;
    memset(flash, 0xFF, sizeof(flash));
    return BOOT_FLASH_OK;
}
BootFlashStatus BootFlash_Read(uint32_t offset, uint8_t *out, uint32_t size)
{
    if (offset > sizeof(flash) || size > sizeof(flash) - offset) return BOOT_FLASH_OUT_OF_RANGE;
    memcpy(out, flash + offset, size);
    return BOOT_FLASH_OK;
}
BootFlashStatus BootFlash_Write(uint32_t offset, const uint8_t *src, uint32_t size)
{
    if (offset > sizeof(flash) || size > sizeof(flash) - offset) return BOOT_FLASH_OUT_OF_RANGE;
    memcpy(flash + offset, src, size);
    return BOOT_FLASH_OK;
}
BootRecordStatus BootRecord_Invalidate(void) { record_present = 0; return BOOT_RECORD_OK; }
BootRecordStatus BootRecord_Commit(const BootRecordInfo *r)
{
    committed = *r;
    record_present = 1;
    return BOOT_RECORD_OK;
}
BootRecordStatus BootRecord_Read(BootRecordInfo *r)
{
    if (!record_present) return BOOT_RECORD_NONE;
    *r = committed;
    return BOOT_RECORD_OK;
}
BootAppStatus BootApp_Validate(BootRecordInfo *r)
{
    validations++;
    if (!record_present) return BOOT_APP_NO_RECORD;
    if (r != NULL) *r = committed;
    return BOOT_APP_OK;
}
BootAppStatus BootApp_Query(BootRecordInfo *r)
{
    if (!record_present) return BOOT_APP_EMPTY;
    *r = committed;
    return BOOT_APP_OK;
}

struct netconn *netconn_new(int type) { return type == NETCONN_TCP ? &client : NULL; }
err_t netconn_bind(struct netconn *c, const ip_addr_t *a, uint16_t port)
{ return c && !a && port == BOOT_TCP_PORT ? ERR_OK : ERR_ABRT; }
err_t netconn_listen_with_backlog(struct netconn *c, uint8_t backlog)
{ return c && backlog == 1 ? ERR_OK : ERR_ABRT; }
err_t netconn_accept(struct netconn *c, struct netconn **p)
{ (void)c; (void)p; return ERR_CLSD; }
err_t netconn_delete(struct netconn *c) { (void)c; return ERR_OK; }
err_t netconn_peer(struct netconn *c, ip_addr_t *a, u16_t *port)
{
    (void)c;
    memcpy(a, host_ip, 4);
    if (other_host) (*a)[3] ^= 1;
    *port = 54321;
    return ERR_OK;
}
err_t netconn_recv_tcp_pbuf(struct netconn *c, struct pbuf **packet)
{
    if (received < queued) {
        *packet = input + received++;
        return ERR_OK;
    }
    if (!silent || !c->recv_timeout || tick > 100000U) return ERR_CLSD;
    tick += c->recv_timeout;
    return ERR_TIMEOUT;
}
uint8_t pbuf_free(struct pbuf *p) { if (p) released++; return 1U; }
err_t netconn_write_partly(struct netconn *c, const void *src, size_t size, uint8_t flags, size_t *written)
{
    if (!c->send_timeout || flags != NETCONN_COPY || output_size >= fail_at) return ERR_TIMEOUT;
    *written = size > 3U ? 3U : size; /* deliberately short */
    if (*written > sizeof(output) - output_size) return ERR_MEM;
    memcpy(output + output_size, src, *written);
    output_size += (uint32_t)*written;
    return ERR_OK;
}
err_t netconn_close(struct netconn *c)
{
    closes++;
    tick += linger_ms;
    return c->linger == 1 && output_size == 18U && requests == 0U ? ERR_OK : ERR_ABRT;
}

static void connect_client(uint16_t size)
{
    received = released = output_size = 0;
    queued = size == 0 ? 0 : 1;
    memset(input, 0, sizeof(input));
    input[0].payload = frames;
    input[0].len = size;
    serve_client(&client);
}

static void put32(uint8_t *dst, uint32_t value)
{
    uint32_t i;
    for (i = 0; i < 4; i++) dst[i] = (uint8_t)(value >> (8 * i));
}

static uint16_t frame(uint8_t *dst, uint8_t command, uint16_t payload)
{
    uint16_t crc = 0xffffU, i, bit;
    dst[0] = 0xa5; dst[1] = 0x5a; dst[2] = 1; dst[3] = command; dst[4] = 0x42;
    dst[5] = (uint8_t)payload; dst[6] = (uint8_t)(payload >> 8);
    for (i = 2; i < 7 + payload; i++) {
        crc ^= (uint16_t)(dst[i] << 8);
        for (bit = 0; bit < 8; bit++)
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000U) ? 0x1021U : 0U));
    }
    dst[i] = (uint8_t)crc;
    dst[i + 1] = (uint8_t)(crc >> 8);
    return (uint16_t)(9 + payload);
}

static uint16_t transfer(uint32_t token)
{
    uint16_t n;
    memset(frames, 0, sizeof(frames));
    put32(frames + 7, token);
    put32(frames + 11, (BOOT_NODE_ID << 16) | 1U);
    put32(frames + 15, HAL_GetUIDw0()); put32(frames + 19, HAL_GetUIDw1());
    put32(frames + 23, HAL_GetUIDw2()); put32(frames + 27, 512U);
    put32(frames + 31, CRC32_SAMPLE); put32(frames + 35, 0x20030000U);
    put32(frames + 39, 0x08040009U); put32(frames + 43, BOOT_FLASH_IMAGE_START);
    n = frame(frames, 0x11, 40);
    put32(frames + n + 7, token);
    memcpy(frames + n + 15, frames + 35, 8);
    n += frame(frames + n, 0x12, 520);
    put32(frames + n + 7, token);
    n += frame(frames + n, 0x13, 4);
    return n;
}

int main(void)
{
    uint16_t n;
    CHECK(open_listener() != NULL && client.recv_timeout == POLL_MS);
    device.flash_kib = BootFlash_DeviceSizeKiB();
    device.board_type = BOOT_BOARD_IC2000_MID_CONTROLLER;
    device.node_id = BOOT_NODE_ID;
    device.uid[0] = HAL_GetUIDw0(); device.uid[1] = HAL_GetUIDw1(); device.uid[2] = HAL_GetUIDw2();
    fail_at = sizeof(output);

    arm_auto_start();
    silent = 1;
    connect_client(0);
    CHECK(tick == FIRST_REQUEST_MS && auto_pending && !requests);
    tick = BOOT_AUTO_RUN_DELAY_MS;
    check_auto_start();
    check_auto_start();
    CHECK(validations == 1 && !requests && !resets);
    silent = 0;
    connect_client(frame(frames, 0x15, 0));
    CHECK(output_size == 18 && output[7] == BOOT_APP_NO_RECORD && !closes && !requests);

    other_host = 1;
    connect_client(frame(frames, 3, 0));
    CHECK(!received && !output_size);
    other_host = 0;
    frames[8] ^= 1;
    connect_client(9);
    CHECK(released == 1 && !output_size);

    /* Disconnect after BEGIN and an incomplete DATA. New token must be free. */
    transfer(42);
    connect_client(49 + 7);
    CHECK(output_size == 18 && output[7] == 0 && erase_count == 1 && !record_present);
    n = transfer(43);
    received = released = output_size = 0;
    queued = 2;
    input[0].payload = frames; input[0].len = 1;
    input[1].payload = frames + 1; input[1].len = 153; input[1].next = input + 2;
    input[2].payload = frames + 154; input[2].len = (uint16_t)(n - 154);
    serve_client(&client);
    CHECK(received == 2 && released == 2 && output_size == 54 && erase_count == 2);
    CHECK(output[3] == 0x91 && output[21] == 0x92 && output[39] == 0x93);
    CHECK(!output[7] && !output[25] && !output[43] && record_present);
    CHECK(committed.image_size == 512 && committed.image_crc32 == CRC32_SAMPLE);

    silent = 1;
    connect_client(frame(frames, 3, 0));
    CHECK(!resets && output_size == 37 && tick == window_start && auto_pending);
    silent = 0;
    n = frame(frames, 0x15, 0);
    fail_at = 3;
    connect_client(n);
    CHECK(output_size == 3 && !closes && !requests && !resets);
    fail_at = sizeof(output);
    linger_ms = 1000;
    connect_client(n);
    CHECK(closes == 1 && !requests && !resets);
    linger_ms = 20;
    connect_client(n);
    CHECK(output[3] == 0x95 && !output[7] && closes == 2 && requests == 1 && resets == 1);

    /* The test reset hook returns. Simulate a later boot across tick wrap. */
    requests = resets = 0;
    tick = 0xffffff00U;
    arm_auto_start();
    tick += BOOT_AUTO_RUN_DELAY_MS - 1U;
    connect_client(frame(frames, BOOT_INFO_APP_STATUS_REQUEST, 0));
    CHECK(output_size == 22 && output[3] == 0x99 && !resets);
    tick++;
    check_auto_start();
    CHECK(requests == 1 && resets == 1);
    return 0;
}
