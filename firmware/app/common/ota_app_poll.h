#ifndef OTA_APP_POLL_H
#define OTA_APP_POLL_H

#include "ota_app.h"
#include "ota_route.h"

/* Combine flags to select the accepted formats and behavior for each port. */
#define OTA_APP_POLL_RAW       0x01U
#define OTA_APP_POLL_ADDRESSED 0x02U
/* PC-facing IC1000 gateway port only. Forward read-only APP_IDENTIFY to pump or EG. */
#define OTA_APP_POLL_GATEWAY_READ 0x04U
#define OTA_APP_POLL_MAX_REQUEST_SIZE (OTA_ROUTE_OVERHEAD + 4U + 2U * OTA_APP_MAX_REQUEST_SIZE)

typedef enum {
    OTA_APP_POLL_NOT_OTA,    /* Leave the entire buffer with the business parser. */
    OTA_APP_POLL_WAIT,       /* Keep the bytes and retry when more data arrives. */
    OTA_APP_POLL_CONSUMED,   /* Remove exactly result.consumed bytes. */
    OTA_APP_POLL_FORWARD     /* Forward the original result.consumed bytes to the downstream bus. */
} OtaAppPollStatus;

typedef struct {
    size_t consumed;
    size_t reply_length;
    bool reset_after_tx;
    uint8_t reply[OTA_ROUTE_REPLY_MAX];
    OtaRouteAddress forward_target; /* Valid only on OTA_APP_POLL_FORWARD. */
    uint8_t forward_sequence;
} OtaAppPollResult;

/*
 * Inspect one candidate at the front of a stable, contiguous RX snapshot.
 * Call only between business frames. partial_expired means the candidate can
 * no longer receive bytes, based on the RX idle timeout chosen by the caller.
 * On CONSUMED with reply_length == 0, silently discard the addressed frame.
 * On FORWARD, the caller owns the bus exchange and returns the routed response.
 * When reset_after_tx is true, reset only after the reply physically finishes.
 * The function uses app's identity and readiness callback without changing its
 * streaming parser state or retaining a pointer to buffer.
 */
OtaAppPollStatus OtaApp_PollBuffer(const OtaApp *app, const uint8_t *buffer, size_t available,
                                  uint8_t accepted_formats, bool partial_expired, OtaAppPollResult *result);

#endif
