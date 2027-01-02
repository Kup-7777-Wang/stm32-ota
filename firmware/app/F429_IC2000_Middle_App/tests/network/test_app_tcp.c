/* Run the production APP session with simulated lwIP and HAL calls.
 * All test frames include a fixed, independently calculated CRC16. */
#include "../../Core/Src/ic2000_middle_ota.c"

#define CHECK(expr) do { if (!(expr)) return __LINE__; } while (0)
uint16_t test_flash_capacity = 1024;
static const uint8_t query[] = {
    0xa5, 0x5a, 0x01, 0x16, 0x01, 0x00, 0x00, 0x53, 0xb0
};
static const uint8_t info[] = {
    0xa5, 0x5a, 0x01, 0x96, 0x01, 0x1c, 0x00, 0x29, 0x04, 0x02, 0x01, 0x00, 0x00,
    0x00, 0x04, 0x01, 0x00, 0x01, 0x00, 0xad, 0x01, 0x11, 0x22, 0x33, 0x44, 0x55,
    0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0x01, 0x00, 0x1d, 0x16
};
static const uint8_t enter[] = {
    0xa5, 0x5a, 0x01, 0x17, 0x02, 0x10, 0x00, 0x01, 0x00, 0xad, 0x01, 0x11, 0x22,
    0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0x15, 0x5d
};
static const uint8_t accepted[] = {
    0xa5, 0x5a, 0x01, 0x97, 0x02, 0x01, 0x00, 0x00, 0xb6, 0xd0
};
static const uint8_t rejected[] = {
    0xa5, 0x5a, 0x01, 0x97, 0x02, 0x01, 0x00, 0x01, 0x97, 0xc0
};
/* Byte index to flip, followed by the corrected CRC for that target. */
static const uint8_t wrong_targets[][3] = {
    { 7, 0x31, 0xf5 }, { 9, 0x74, 0x26 }, { 22, 0x34, 0x4d }
};

static uint32_t tick, delay_ms, linger_ms, resets, closes, received, released;
static uint8_t other_host;
static uint32_t timeouts_left;
static err_t close_result;
static size_t output_size, fail_at, size_at_close, size_at_reset;
static uint8_t output[128];
static struct netconn client;
static struct pbuf input[3];
static uint32_t queued;

uint32_t HAL_GetTick(void) { return tick; }
void osDelay(uint32_t ms) { tick += ms; }
void NVIC_SystemReset(void) { ++resets; size_at_reset = output_size; }
struct netconn *netconn_new(int type) { return type == NETCONN_TCP ? &client : NULL; }
err_t netconn_bind(struct netconn *c, const ip_addr_t *a, uint16_t port)
{ return c && !a && port == 5000 ? ERR_OK : ERR_ABRT; }
err_t netconn_listen_with_backlog(struct netconn *c, uint8_t backlog)
{ return c && backlog == 1 ? ERR_OK : ERR_ABRT; }
err_t netconn_accept(struct netconn *c, struct netconn **p)
{ (void)c; (void)p; return ERR_CLSD; }
err_t netconn_delete(struct netconn *c) { (void)c; return ERR_OK; }
err_t netconn_peer(struct netconn *c, ip_addr_t *a, u16_t *port)
{
    (void)c;
    IP_ADDR4(a, 192, 168, 110, other_host ? 81 : 80);
    *port = 54321;
    return ERR_OK;
}
err_t netconn_recv_tcp_pbuf(struct netconn *c, struct pbuf **packet)
{
    if (received == queued && timeouts_left != 0U) {
        --timeouts_left;
        tick += c->recv_timeout;
        return ERR_TIMEOUT;
    }
    if (received == queued) return ERR_CLSD;
    if (received != 0U) tick += delay_ms;
    *packet = input + received++;
    return ERR_OK;
}
uint8_t pbuf_free(struct pbuf *p)
{
    if (p) ++released;
    return 1U;
}
err_t netconn_write_partly(struct netconn *c, const void *src, size_t size,
                           uint8_t flags, size_t *written)
{
    if (!c->send_timeout || flags != NETCONN_COPY || output_size >= fail_at) return ERR_TIMEOUT;
    *written = size > 3U ? 3U : size; /* Simulate partial TCP sends. */
    if (*written > sizeof(output) - output_size) return ERR_MEM;
    memcpy(output + output_size, src, *written);
    output_size += *written;
    return ERR_OK;
}
err_t netconn_close(struct netconn *c)
{
    ++closes;
    size_at_close = output_size;
    tick += linger_ms;
    return c->linger > 0 && resets == 0U ? close_result : ERR_ABRT;
}

static void prepare(const uint8_t *src, uint16_t len)
{
    delay_ms = resets = closes = received = released = other_host = 0;
    timeouts_left = 0;
    output_size = size_at_close = size_at_reset = 0;
    fail_at = sizeof(output);
    close_result = ERR_OK;
    linger_ms = 10;
    memset(&client, 0, sizeof(client));
    memset(input, 0, sizeof(input));
    input[0].payload = src;
    input[0].len = len;
    queued = 1U;
}
static int response(size_t offset, const uint8_t *bytes, size_t size)
{
    size_t i;
    if (offset + size > output_size) return 0;
    for (i = 0; i < size; ++i) if (output[offset + i] != bytes[i]) return 0;
    return 1;
}

int main(void)
{
    uint8_t data[64];
    unsigned i;
    CHECK(open_listener() == &client);
    init_identity();

    /* An idle socket is released after 3 s. A recognised client gets 30 s. */
    prepare(NULL, 0);
    queued = 0;
    timeouts_left = 400U;
    serve_client(&client);
    CHECK(!output_size && !resets && tick == 3000U);

    prepare(query, sizeof(query));
    timeouts_left = 400U;
    serve_client(&client);
    CHECK(output_size == sizeof(info) && response(0, info, sizeof(info)));
    CHECK(released == 1 && !resets && tick == 33000U);

    prepare(enter, sizeof(enter));
    other_host = 1;
    serve_client(&client);
    CHECK(!received && !output_size && !resets);

    /* Bad CRC on a reset request must never change mode. */
    memcpy(data, enter, sizeof(enter));
    data[24] ^= 1U;
    memcpy(data + sizeof(enter), query, sizeof(query));
    prepare(data, sizeof(enter) + sizeof(query));
    serve_client(&client);
    CHECK(!resets && output_size == sizeof(info) && response(0, info, sizeof(info)));

    for (i = 0; i < 3U; ++i) {
        memcpy(data, enter, sizeof(enter));
        data[wrong_targets[i][0]] ^= 1U;
        data[23] = wrong_targets[i][1];
        data[24] = wrong_targets[i][2];
        prepare(data, sizeof(enter));
        serve_client(&client);
        CHECK(output_size == sizeof(rejected) && response(0, rejected, sizeof(rejected)));
        CHECK(!resets);
    }

    test_flash_capacity = 2048;
    init_identity();
    prepare(enter, sizeof(enter));
    serve_client(&client);
    CHECK(!resets && output_size == 10 && output[3] == 0x97 && output[7] == 2);
    test_flash_capacity = 1024;
    init_identity();

    /* A new client may not complete a previous client's partial reset. */
    prepare(enter, 13);
    serve_client(&client);
    CHECK(!output_size && !resets);
    prepare(enter + 13, sizeof(enter) - 13U);
    serve_client(&client);
    CHECK(!output_size && !resets);

    /* Split the first query across receives and pbufs. Include a second
     * complete query in the same final pbuf. Cross HAL_GetTick wrap. */
    memcpy(data, query, sizeof(query));
    memcpy(data + sizeof(query), query, sizeof(query));
    prepare(data, 1U);
    queued = 2;
    tick = 0xfffffff0U;
    delay_ms = 80U;
    input[1].payload = data + 1; input[1].len = 5; input[1].next = input + 2;
    input[2].payload = data + 6; input[2].len = 12;
    serve_client(&client);
    CHECK(received == 2 && released == 2 && !resets);
    CHECK(output_size == 2U * sizeof(info) && response(0, info, sizeof(info)));
    CHECK(response(sizeof(info), info, sizeof(info)));

    /* A stale partial reset cannot be completed just before the idle limit. */
    prepare(enter, 13);
    queued = 2;
    delay_ms = 2000;
    input[1].payload = enter + 13; input[1].len = sizeof(enter) - 13;
    serve_client(&client);
    CHECK(received == 2 && released == 2 && !resets && !output_size);

    prepare(enter, sizeof(enter));
    fail_at = 3;
    serve_client(&client);
    CHECK(output_size == 3 && !resets);

    prepare(enter, sizeof(enter));
    close_result = ERR_RST;
    serve_client(&client);
    CHECK(closes == 1 && !resets);

    prepare(enter, sizeof(enter));
    linger_ms = 3000U;
    serve_client(&client);
    CHECK(closes == 1 && !resets);

    /* A command after accepted ENTER must not be processed. */
    memcpy(data, enter, sizeof(enter));
    memcpy(data + sizeof(enter), query, sizeof(query));
    prepare(data, sizeof(enter) + sizeof(query));
    serve_client(&client);
    CHECK(output_size == sizeof(accepted) && response(0, accepted, sizeof(accepted)));
    CHECK(released == 1 && closes == 1 && resets == 1);
    CHECK(size_at_close == sizeof(accepted) && size_at_reset == sizeof(accepted));
    return 0;
}
