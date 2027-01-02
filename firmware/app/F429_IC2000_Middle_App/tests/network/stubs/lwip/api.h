#pragma once
#include <stdint.h>
#include <string.h>
#include "pbuf.h"

#define LWIP_NETCONN 1
#define LWIP_TCP 1
#define LWIP_IPV4 1
#define LWIP_SO_RCVTIMEO 1
#define LWIP_SO_SNDTIMEO 1
#define LWIP_SO_LINGER 1
#define NETCONN_TCP 1
#define NETCONN_COPY 1
#define IP_ADDR_ANY NULL
#define IP_ADDR4(addr,a,b,c,d) do { (*(addr))[0] = (a); (*(addr))[1] = (b); \
                                    (*(addr))[2] = (c); (*(addr))[3] = (d); } while (0)
#define ip_addr_cmp(a,b) ((*(a))[0] == (*(b))[0] && (*(a))[1] == (*(b))[1] && \
                          (*(a))[2] == (*(b))[2] && (*(a))[3] == (*(b))[3])

typedef int err_t;
enum { ERR_OK = 0, ERR_TIMEOUT, ERR_MEM, ERR_ABRT, ERR_RST, ERR_CLSD };
typedef uint16_t u16_t;
typedef int32_t s32_t;
typedef uint8_t ip_addr_t[4];
struct netconn {
    int linger;
    uint32_t send_timeout;
    uint32_t recv_timeout;
};
#define netconn_set_recvtimeout(c,t) ((c)->recv_timeout = (t))
#define netconn_set_sendtimeout(c,t) ((c)->send_timeout = (t))
struct netconn *netconn_new(int type);
err_t netconn_bind(struct netconn *c, const ip_addr_t *a, uint16_t port);
err_t netconn_listen_with_backlog(struct netconn *c, uint8_t backlog);
err_t netconn_accept(struct netconn *c, struct netconn **peer);
err_t netconn_delete(struct netconn *c);
err_t netconn_peer(struct netconn *c, ip_addr_t *a, u16_t *port);
err_t netconn_recv_tcp_pbuf(struct netconn *c, struct pbuf **packet);
err_t netconn_write_partly(struct netconn *c, const void *src, size_t size, uint8_t flags, size_t *written);
err_t netconn_close(struct netconn *c);
