#pragma once
#include <stdint.h>
struct pbuf {
    struct pbuf *next;
    const void *payload;
    uint16_t len;
};
uint8_t pbuf_free(struct pbuf *p);
