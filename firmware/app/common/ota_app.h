#ifndef OTA_APP_H
#define OTA_APP_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#define OTA_APP_UID_SIZE 12U
#define OTA_APP_MAX_REQUEST_SIZE 25U
#define OTA_APP_MAX_REPLY_SIZE 37U
#define OTA_APP_FRAME_TIMEOUT_MS 20U

typedef struct {
    uint16_t chip;
    uint8_t version_major;
    uint8_t version_minor;
    uint8_t version_patch;
    uint16_t flash_kib;
    uint16_t instrument;
    uint16_t role;
    uint16_t node;
    uint8_t uid[OTA_APP_UID_SIZE];
    uint16_t board;
} OtaAppIdentity;

typedef struct {
    const OtaAppIdentity *identity;
    bool (*can_enter_bootloader)(void *context);
    void *context;
    uint32_t last_rx_ms;
    size_t received;
    uint8_t request[OTA_APP_MAX_REQUEST_SIZE];
} OtaApp;

typedef struct {
    uint8_t bytes[OTA_APP_MAX_REPLY_SIZE];
    size_t length;
    /* Reset only after this reply has physically finished transmitting. */
    bool reset_after_tx;
} OtaAppReply;

/* Keep identity valid for the session. The readiness callback can run again on a retry. */
void OtaApp_Init(OtaApp *app, const OtaAppIdentity *identity,
                 bool (*can_enter_bootloader)(void *context), void *context);

/* Feed OTA bytes from one caller. On true, send the returned reply on the same link. */
bool OtaApp_ReceiveByte(OtaApp *app, uint8_t byte, uint32_t now_ms, OtaAppReply *reply);

#endif
