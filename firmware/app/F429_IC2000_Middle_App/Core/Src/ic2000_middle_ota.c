#include "ic2000_middle_ota.h"
#include "ota_app.h"
#include "main.h"
#include "cmsis_os.h"
#include "lwip/api.h"
#include "lwip/pbuf.h"
#include <string.h>

#if !LWIP_NETCONN || !LWIP_TCP || !LWIP_IPV4 || !LWIP_SO_RCVTIMEO || !LWIP_SO_SNDTIMEO || !LWIP_SO_LINGER
#error "F429 APP requires IPv4 TCP netconn, send/receive timeouts and linger"
#endif

#define POLL_MS               100U
#define FIRST_REQUEST_MS     3000U
#define IDLE_MS             30000U
#define FRAME_GAP_MS         2000U
#define WRITE_MS             1000U
#define CLOSE_SECONDS           1

static const uint8_t host_ip[4] = { IC2000_APP_PC_IP };
static OtaAppIdentity identity = {
    .chip = 0x0429U,
    .version_major = IC2000_APP_VERSION_MAJOR,
    .version_minor = IC2000_APP_VERSION_MINOR,
    .version_patch = IC2000_APP_VERSION_PATCH,
    .instrument = 1U,
    .role = 1U,
    .node = 429U,
    .board = 1U
};

static void init_identity(void)
{
    /* F429 is little-endian. Preserve the Boot's byte order for all 96 bits. */
    uint32_t uid[3];
    uid[0] = HAL_GetUIDw0();
    uid[1] = HAL_GetUIDw1();
    uid[2] = HAL_GetUIDw2();
    memcpy(identity.uid, uid, sizeof(uid));
    identity.flash_kib = *(const volatile uint16_t *)(uintptr_t)FLASHSIZE_BASE;
}

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* This bring-up APP has no process-control jobs. Gate reset here when
     * integrating instrument control. A false result reports BUSY to the PC. */
    return identity.flash_kib == 1024U;
}

static bool send_reply(struct netconn *client, const OtaAppReply *reply)
{
    size_t sent = 0U;
    uint32_t started = HAL_GetTick();
    while (sent < reply->length) {
        uint32_t elapsed = HAL_GetTick() - started;
        size_t wrote = 0U;
        if (elapsed >= WRITE_MS) {
            return false;
        }
        netconn_set_sendtimeout(client, (s32_t)(WRITE_MS - elapsed));
        if (netconn_write_partly(client, reply->bytes + sent, reply->length - sent,
                                 NETCONN_COPY, &wrote) != ERR_OK || wrote == 0U) {
            return false;
        }
        sent += wrote;
    }
    return true;
}

static void serve_client(struct netconn *client)
{
    ip_addr_t peer, allowed;
    u16_t port;
    uint32_t last_command = HAL_GetTick();
    uint32_t last_data = last_command;
    uint32_t idle_limit = FIRST_REQUEST_MS;
    OtaApp parser;
    OtaAppReply reply;
    bool reset = false;
    bool failed = false;

    netconn_set_recvtimeout(client, POLL_MS);
    netconn_set_sendtimeout(client, WRITE_MS);
    IP_ADDR4(&allowed, host_ip[0], host_ip[1], host_ip[2], host_ip[3]);
    if (netconn_peer(client, &peer, &port) != ERR_OK || !ip_addr_cmp(&peer, &allowed)) {
        return;
    }

    /* A frame may span many pbufs, but never two connections. */
    OtaApp_Init(&parser, &identity, can_enter_bootloader, NULL);
    while (!failed && !reset && HAL_GetTick() - last_command < idle_limit) {
        struct pbuf *packet = NULL;
        const struct pbuf *part;
        err_t err = netconn_recv_tcp_pbuf(client, &packet);
        if (err == ERR_TIMEOUT) {
            continue;
        }
        if (err != ERR_OK || packet == NULL) {
            break;
        }

        /* TCP retransmissions can exceed the common UART inter-byte timeout.
         * Use a connection-local gap timer and feed one logical byte stream. */
        if (HAL_GetTick() - last_data >= FRAME_GAP_MS) {
            OtaApp_Init(&parser, &identity, can_enter_bootloader, NULL);
        }
        last_data = HAL_GetTick();
        for (part = packet; part != NULL && !failed && !reset; part = part->next) {
            const uint8_t *bytes = (const uint8_t *)part->payload;
            uint16_t i;
            for (i = 0U; i < part->len; ++i) {
                if (!OtaApp_ReceiveByte(&parser, bytes[i], 0U, &reply)) {
                    continue;
                }
                if (!send_reply(client, &reply)) {
                    failed = true;
                    break;
                }
                if (reply.reset_after_tx) {
                    reset = true;
                    break;
                }
                last_command = HAL_GetTick();
                idle_limit = IDLE_MS;
            }
        }
        pbuf_free(packet);
    }

    if (reset) {
        /* A successful write may only enqueue bytes. A blocking close with
         * linger waits for ACKs. lwIP may also return OK after a timeout. */
        uint32_t started = HAL_GetTick();
        client->linger = CLOSE_SECONDS;
        if (netconn_close(client) == ERR_OK &&
            HAL_GetTick() - started < CLOSE_SECONDS * 1000U) {
            /* Leave Boot's RUN_APP mailbox untouched. Normal reset enters
             * its 10 s window. The host must reconnect and identify Boot. */
            NVIC_SystemReset();
        }
    }
}

static struct netconn *open_listener(void)
{
    struct netconn *listener = netconn_new(NETCONN_TCP);
    if (listener != NULL) {
        netconn_set_recvtimeout(listener, 1000U);
        if (netconn_bind(listener, IP_ADDR_ANY, IC2000_APP_TCP_PORT) != ERR_OK ||
            netconn_listen_with_backlog(listener, 1U) != ERR_OK) {
            netconn_delete(listener);
            return NULL;
        }
    }
    return listener;
}

void IC2000_MiddleOtaRun(void)
{
    struct netconn *listener = NULL;
    init_identity();
    for (;;) {
        struct netconn *client = NULL;
        err_t err;
        if (listener == NULL) {
            listener = open_listener();
            if (listener == NULL) {
                osDelay(POLL_MS);
                continue;
            }
        }
        err = netconn_accept(listener, &client);
        if (err == ERR_OK) {
            serve_client(client);
            netconn_delete(client);
        } else if (err != ERR_TIMEOUT && err != ERR_RST && err != ERR_ABRT) {
            if (err != ERR_MEM) {
                netconn_delete(listener);
                listener = NULL;
            }
            osDelay(POLL_MS);
        }
    }
}
