#ifndef IC2000_PILLAR_CAN_H
#define IC2000_PILLAR_CAN_H

/* Common to both ends. Rebuild the F407 target and F429 gateway after a
 * node change. The CAN source address is independent of OTA node 429. */
#define IC2000_PILLAR_NODE_ID     205U  /* 0xCD: column oven, board type 5 */
#define IC2000_GATEWAY_CAN_ADDR   0xF1U

#if IC2000_PILLAR_NODE_ID == 0U || IC2000_PILLAR_NODE_ID > 0xFEU || \
    IC2000_GATEWAY_CAN_ADDR == 0U || IC2000_GATEWAY_CAN_ADDR > 0xFEU || \
    IC2000_PILLAR_NODE_ID == IC2000_GATEWAY_CAN_ADDR
#error Invalid IC2000 CAN physical addresses
#endif

/* Classic CAN, 29-bit ISO-TP physical addressing 0x18DA<dest><source>. */
#define IC2000_PILLAR_REQUEST_ID (0x18DA0000U | (IC2000_PILLAR_NODE_ID << 8) | IC2000_GATEWAY_CAN_ADDR)
#define IC2000_PILLAR_REPLY_ID   (0x18DA0000U | (IC2000_GATEWAY_CAN_ADDR << 8) | IC2000_PILLAR_NODE_ID)

#endif
