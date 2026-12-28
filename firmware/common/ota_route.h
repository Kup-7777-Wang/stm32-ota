#ifndef OTA_ROUTE_H
#define OTA_ROUTE_H

#include <stdint.h>

#define OTA_ROUTE_REQUEST       0x18U
#define OTA_ROUTE_REPLY         0x98U
#define OTA_ROUTE_PUMP_BOARD    16U
#define OTA_ROUTE_PUMP_NODE     103U
#define OTA_ROUTE_EG_BOARD      11U
#define OTA_ROUTE_EG_NODE       108U
#define OTA_ROUTE_HEADER_SIZE   7U
#define OTA_ROUTE_OVERHEAD      9U
#define OTA_ROUTE_INNER_MAX     145U
#define OTA_ROUTE_APP_MAX       37U
#define OTA_ROUTE_REQUEST_SIZE(inner_size) (OTA_ROUTE_OVERHEAD + 4U + 2U * (inner_size))
#define OTA_ROUTE_FRAME_MAX     OTA_ROUTE_REQUEST_SIZE(OTA_ROUTE_INNER_MAX)
#define OTA_ROUTE_REPLY_MAX     (OTA_ROUTE_OVERHEAD + 5U + 2U * OTA_ROUTE_APP_MAX)

typedef enum {
    OTA_ROUTE_OK = 0,
    OTA_ROUTE_NO_REPLY,
    OTA_ROUTE_BAD_REQUEST,
    OTA_ROUTE_LINK_ERROR
} OtaRouteStatus;

typedef struct {
    uint16_t count;
    uint8_t bytes[OTA_ROUTE_FRAME_MAX];
} OtaRouteReceiver;

typedef struct {
    uint16_t board;
    uint16_t node;
} OtaRouteAddress;

/* Returns the size of a complete CRC-checked frame, including ordinary OTA frames. */
uint16_t OtaRoute_ReceiveByte(OtaRouteReceiver *receiver, uint8_t byte);
/* Same decoder with caller-owned frame storage. Initialize count to zero. */
uint16_t OtaRoute_ReceiveByteInto(uint8_t *frame, uint16_t capacity, uint16_t *count, uint8_t byte);
uint16_t OtaRoute_UnwrapRequest(const uint8_t *frame, uint16_t size, uint16_t board, uint16_t node,
                               uint8_t *inner, uint16_t capacity);
uint16_t OtaRoute_WrapReply(uint16_t board, uint16_t node, uint8_t sequence, OtaRouteStatus status,
                           const uint8_t *inner, uint16_t length, uint8_t reply[OTA_ROUTE_REPLY_MAX]);
/* Only known downstream modules may be reached from the IC1000 host. */
uint16_t OtaRoute_UnwrapIc1000Request(const uint8_t *frame, uint16_t size, OtaRouteAddress *target,
                                     uint8_t *inner, uint16_t capacity);
uint32_t OtaRoute_ReplyTimeoutMs(uint8_t command);
uint8_t OtaRoute_CheckReply(const uint8_t *frame, uint16_t size, OtaRouteAddress target,
                            uint8_t sequence, uint8_t expectedCommand);

uint16_t OtaRoute_UnwrapPumpRequest(const uint8_t *frame, uint16_t size, uint8_t *inner, uint16_t capacity);
uint16_t OtaRoute_WrapPumpReply(uint8_t sequence, OtaRouteStatus status, const uint8_t *inner, uint16_t length,
                               uint8_t reply[OTA_ROUTE_REPLY_MAX]);
/* Checks address, outer sequence and both CRCs before accepting a reply from the bus. */
uint8_t OtaRoute_CheckPumpReply(const uint8_t *frame, uint16_t size, uint8_t sequence, uint8_t expectedCommand);

#endif
