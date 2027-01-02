#include "boot_tcp.h"
#include "boot_target.h"
#include "boot_app.h"
#include "boot_flash.h"
#include "boot_info.h"
#include "main.h"
#include "cmsis_os.h"
#include "lwip/api.h"
#include "lwip/pbuf.h"
#include <string.h>

#if !LWIP_NETCONN || !LWIP_TCP || !LWIP_IPV4 || !LWIP_SO_RCVTIMEO || !LWIP_SO_SNDTIMEO || !LWIP_SO_LINGER
#error "Boot TCP requires IPv4 TCP netconn, receive/send timeouts and linger"
#endif

#define POLL_MS             100U
#define FIRST_REQUEST_MS   3000U
#define CLIENT_IDLE_MS    30000U
#define WRITE_MS           1000U
#define RUN_LINGER_SECONDS    1

static const uint8_t host_ip[4] = { BOOT_TCP_ALLOWED_HOST };

/* Only the boot task owns these objects. No Flash operations in tcpip_thread. */
static BootDeviceIdentity device;
static BootInfoReceiver receiver;
static BootInfoSession session;
static uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];
static uint32_t window_start;
static uint8_t auto_pending;

static void start_app(void)
{
    BootJump_Request();
    NVIC_SystemReset();
}

static void arm_auto_start(void)
{
    window_start = HAL_GetTick();
    auto_pending = 1U;
}

static void check_auto_start(void)
{
    if (auto_pending && HAL_GetTick() - window_start >= BOOT_AUTO_RUN_DELAY_MS) {
        auto_pending = 0U;
        /* Validate once per window. Blank or interrupted boards stay reachable. */
        if (BootApp_Validate(NULL) == BOOT_APP_OK) {
            start_app();
        }
    }
}

static struct netconn *open_listener(void)
{
    struct netconn *listener = netconn_new(NETCONN_TCP);
    if (listener != NULL) {
        netconn_set_recvtimeout(listener, POLL_MS);
        if (netconn_bind(listener, IP_ADDR_ANY, BOOT_TCP_PORT) != ERR_OK ||
            netconn_listen_with_backlog(listener, 1U) != ERR_OK) {
            netconn_delete(listener);
            return NULL;
        }
    }
    return listener;
}

static uint8_t write_reply(struct netconn *client, size_t length)
{
    size_t sent = 0U;
    uint32_t start = HAL_GetTick();
    while (sent < length) {
        size_t written = 0U;
        uint32_t elapsed = HAL_GetTick() - start;
        if (elapsed >= WRITE_MS) {
            return 0U;
        }
        /* A send timeout permits short writes. Copy before reusing reply[]. */
        netconn_set_sendtimeout(client, (s32_t)(WRITE_MS - elapsed));
        if (netconn_write_partly(client, reply + sent, length - sent,
                                 NETCONN_COPY, &written) != ERR_OK || written == 0U) {
            return 0U;
        }
        sent += written;
    }
    return 1U;
}

static void serve_client(struct netconn *client)
{
    ip_addr_t peer, allowed_host;
    u16_t port;
    uint32_t last_request = HAL_GetTick();
    uint32_t idle_limit = FIRST_REQUEST_MS;
    uint8_t held = 0U;
    uint8_t done = 0U;
    uint8_t run = 0U;

    netconn_set_recvtimeout(client, POLL_MS);
    netconn_set_sendtimeout(client, WRITE_MS);
    IP_ADDR4(&allowed_host, host_ip[0], host_ip[1], host_ip[2], host_ip[3]);
    if (netconn_peer(client, &peer, &port) != ERR_OK || !ip_addr_cmp(&peer, &allowed_host)) {
        return;
    }

    /* A reconnect always needs a fresh BEGIN. Never inherit another socket's
     * partial frame, transfer token or pending RUN_APP. */
    memset(&receiver, 0, sizeof(receiver));
    memset(&session, 0, sizeof(session));
    while (!done) {
        struct pbuf *packet = NULL;
        const struct pbuf *part;
        err_t err;

        check_auto_start();
        if (HAL_GetTick() - last_request >= idle_limit) {
            break;
        }
        err = netconn_recv_tcp_pbuf(client, &packet);
        if (err == ERR_TIMEOUT) {
            continue;
        }
        if (err != ERR_OK) {
            break;
        }

        /* TCP has no OTA message boundaries. Keep the parser across segments
         * and process every complete frame, including several in one pbuf. */
        for (part = packet; part != NULL && !done; part = part->next) {
            const uint8_t *bytes = (const uint8_t *)part->payload;
            uint16_t i;
            for (i = 0U; i < part->len; ++i) {
                uint16_t length = BootInfo_ReceiveByte(&receiver, &session, bytes[i], &device, reply);
                if (length == 0U) {
                    continue;
                }
                if (receiver.hold_boot) {
                    held = 1U;
                    auto_pending = 0U;
                }
                if (!write_reply(client, length)) {
                    done = 1U;
                    break;
                }
                if (receiver.run_requested) {
                    run = 1U;
                    done = 1U;
                    break;
                }
                last_request = HAL_GetTick();
                idle_limit = CLIENT_IDLE_MS;
                /* Even a continuous stream of APP_STATUS must not hold Boot. */
                check_auto_start();
            }
        }
        pbuf_free(packet);
    }

    if (run) {
        /* netconn_write_partly only queues bytes. A blocking linger lets TCP
         * drain them before reset. lwIP can also report OK on linger timeout. */
        uint32_t start = HAL_GetTick();
        client->linger = RUN_LINGER_SECONDS;
        if (netconn_close(client) == ERR_OK &&
            HAL_GetTick() - start < RUN_LINGER_SECONDS * 1000U) {
            start_app();
        }
    }
    if (held) {
        arm_auto_start();
    }
}

void BootTcp_Run(void)
{
    struct netconn *listener = NULL;
    device.flash_kib = BootFlash_DeviceSizeKiB();
    device.instrument_type = BOOT_INSTRUMENT_F429_NETWORK;
    device.module_role = BOOT_MODULE_F429_GATEWAY;
    device.node_id = BOOT_NODE_ID;
    device.board_type = BOOT_BOARD_IC2000_MID_CONTROLLER;
    device.uid[0] = HAL_GetUIDw0();
    device.uid[1] = HAL_GetUIDw1();
    device.uid[2] = HAL_GetUIDw2();

    arm_auto_start();
    for (;;) {
        struct netconn *client = NULL;
        err_t err;
        check_auto_start();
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
        } else if (err != ERR_TIMEOUT && err != ERR_ABRT && err != ERR_RST && err != ERR_MEM) {
            netconn_delete(listener);
            listener = NULL;
            osDelay(POLL_MS);
        }
    }
}
