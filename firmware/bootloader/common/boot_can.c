#include "boot_can.h"

#include <string.h>
#include "can.h"
#include "cmsis_os.h"
#include "ota_route.h"

#define CAN_FRAME_BYTES      8U
#define CAN_FIRST_BYTES      6U
#define CAN_FOLLOWING_BYTES  7U
#define CAN_SEGMENT_TIMEOUT  250U
#define CAN_REPLY_TIMEOUT    3000U
#define CAN_RX_STMIN         2U
#define CAN_RX_FIFO_DEPTH    3U

enum {
    CAN_TP_SINGLE = 0x00U,
    CAN_TP_FIRST = 0x10U,
    CAN_TP_FOLLOWING = 0x20U,
    CAN_TP_CONTINUE = 0x30U,
    CAN_TP_WAIT = 0x31U,
    CAN_TP_OVERFLOW = 0x32U
};

typedef struct {
    uint32_t rx_id;
    uint32_t tx_id;
    uint32_t fifo;
    uint32_t overrun_flag;
    uint8_t active;
    uint16_t expected;
    uint16_t received;
    uint8_t next_sequence;
    uint32_t last_rx;
    uint8_t packet[OTA_ROUTE_FRAME_MAX];
} BootCanLink;

static BootCanLink local_link;
#ifdef BOOT_CAN_RELAY_TX_ID
static BootCanLink downstream_link;
#endif

static void configure_link(BootCanLink *link, uint32_t rx_id, uint32_t tx_id, uint32_t fifo, uint32_t bank)
{
    const uint32_t filter_id = (rx_id << 3U) | CAN_ID_EXT;
    CAN_FilterTypeDef filter = {0};

    link->expected = 0U;
    link->rx_id = rx_id;
    link->tx_id = tx_id;
    link->fifo = fifo;
    link->overrun_flag = fifo == CAN_RX_FIFO0 ? CAN_FLAG_FOV0 : CAN_FLAG_FOV1;
    filter.FilterBank = bank;
    filter.FilterMode = CAN_FILTERMODE_IDMASK;
    filter.FilterScale = CAN_FILTERSCALE_32BIT;
    filter.FilterIdHigh = filter_id >> 16U;
    filter.FilterIdLow = filter_id & 0xFFFFU;
    filter.FilterMaskIdHigh = 0xFFFFU;
    filter.FilterMaskIdLow = 0xFFFEU; /* Match the ID, IDE and RTR bits. */
    filter.FilterFIFOAssignment = fifo == CAN_RX_FIFO0 ? CAN_FILTER_FIFO0 : CAN_FILTER_FIFO1;
    filter.FilterActivation = ENABLE;
    filter.SlaveStartFilterBank = 14U;

    link->active = HAL_CAN_ConfigFilter(&hcan, &filter) == HAL_OK;
}

void BootCan_Start(uint32_t request_id, uint32_t reply_id)
{
    configure_link(&local_link, request_id, reply_id, CAN_RX_FIFO0, 0U);
#ifdef BOOT_CAN_RELAY_TX_ID
    configure_link(&downstream_link, BOOT_CAN_RELAY_RX_ID, BOOT_CAN_RELAY_TX_ID, CAN_RX_FIFO1, 1U);
#endif
    if (HAL_CAN_Start(&hcan) != HAL_OK) {
        local_link.active = 0U;
#ifdef BOOT_CAN_RELAY_TX_ID
        downstream_link.active = 0U;
#endif
    }
}

static void discard_input(BootCanLink *link)
{
    CAN_RxHeaderTypeDef header;
    uint8_t ignored[CAN_FRAME_BYTES];
    unsigned i;
    link->expected = 0U;
    __HAL_CAN_CLEAR_FLAG(&hcan, link->overrun_flag);
    for (i = 0U; i < CAN_RX_FIFO_DEPTH && HAL_CAN_GetRxFifoFillLevel(&hcan, link->fifo) > 0U; ++i) {
        (void)HAL_CAN_GetRxMessage(&hcan, link->fifo, &header, ignored);
    }
}

static uint8_t read_frame(BootCanLink *link, uint8_t data[CAN_FRAME_BYTES])
{
    CAN_RxHeaderTypeDef header;

    if (__HAL_CAN_GET_FLAG(&hcan, link->overrun_flag)) {
        discard_input(link);
        return 0U;
    }
    if (HAL_CAN_GetRxFifoFillLevel(&hcan, link->fifo) == 0U ||
        HAL_CAN_GetRxMessage(&hcan, link->fifo, &header, data) != HAL_OK ||
        header.IDE != CAN_ID_EXT || header.RTR != CAN_RTR_DATA ||
        header.ExtId != link->rx_id || header.DLC > CAN_FRAME_BYTES) {
        return 0U;
    }
    return (uint8_t)header.DLC;
}

static uint32_t remaining_time(uint32_t start, uint32_t timeout_ms)
{
    uint32_t elapsed = HAL_GetTick() - start;
    return elapsed < timeout_ms ? timeout_ms - elapsed : 0U;
}

static HAL_StatusTypeDef send_frame(const BootCanLink *link, uint8_t data[CAN_FRAME_BYTES],
                                   uint8_t size, uint32_t timeout_ms)
{
    static const uint32_t complete[] = {CAN_FLAG_RQCP0, CAN_FLAG_RQCP1, CAN_FLAG_RQCP2};
    static const uint32_t success[] = {CAN_FLAG_TXOK0, CAN_FLAG_TXOK1, CAN_FLAG_TXOK2};
    CAN_TxHeaderTypeDef header = {0};
    HAL_StatusTypeDef status;
    uint32_t mailbox;
    uint32_t start;
    unsigned index;

    if (timeout_ms == 0U) {
        return HAL_TIMEOUT;
    }
    header.ExtId = link->tx_id;
    header.IDE = CAN_ID_EXT;
    header.RTR = CAN_RTR_DATA;
    header.DLC = size;
    status = HAL_CAN_AddTxMessage(&hcan, &header, data, &mailbox);
    if (status != HAL_OK) {
        return status;
    }

    index = mailbox == CAN_TX_MAILBOX0 ? 0U : (mailbox == CAN_TX_MAILBOX1 ? 1U : 2U);
    start = HAL_GetTick();
    while (HAL_CAN_IsTxMessagePending(&hcan, mailbox) != 0U) {
        if (HAL_GetTick() - start >= timeout_ms || HAL_GetTick() - start >= CAN_SEGMENT_TIMEOUT) {
            (void)HAL_CAN_AbortTxRequest(&hcan, mailbox);
            return HAL_TIMEOUT;
        }
        osDelay(1U);
    }
    status = __HAL_CAN_GET_FLAG(&hcan, success[index]) ? HAL_OK : HAL_ERROR;
    __HAL_CAN_CLEAR_FLAG(&hcan, complete[index]);
    return status;
}

static uint16_t read_packet(BootCanLink *link, const uint8_t **packet, uint32_t flow_timeout_ms)
{
    uint8_t data[CAN_FRAME_BYTES];
    uint8_t size;
    uint8_t type;
    uint16_t count;

    if (link->active == 0U) {
        return 0U;
    }
    if (link->expected != 0U && HAL_GetTick() - link->last_rx >= CAN_SEGMENT_TIMEOUT) {
        link->expected = 0U;
    }
    size = read_frame(link, data);
    if (size == 0U) {
        return 0U;
    }
    type = data[0] & 0xF0U;
    if (type == CAN_TP_FIRST) {
        uint16_t length;
        uint8_t flow[CAN_FRAME_BYTES] = {CAN_TP_CONTINUE, 0U, CAN_RX_STMIN};

        link->expected = 0U;
        if (size != CAN_FRAME_BYTES) {
            return 0U;
        }
        length = (uint16_t)(((uint16_t)(data[0] & 0x0FU) << 8U) | data[1]);
        if (length <= CAN_FOLLOWING_BYTES) {
            return 0U;
        }
        if (length > sizeof(link->packet)) {
            flow[0] = CAN_TP_OVERFLOW;
            (void)send_frame(link, flow, 3U, flow_timeout_ms);
            return 0U;
        }
        if (send_frame(link, flow, 3U, flow_timeout_ms) == HAL_OK) {
            memcpy(link->packet, data + 2U, CAN_FIRST_BYTES);
            link->received = CAN_FIRST_BYTES;
            link->expected = length;
            link->next_sequence = 1U;
            link->last_rx = HAL_GetTick();
        }
        return 0U;
    }
    if (type == CAN_TP_SINGLE) {
        link->expected = 0U;
        count = data[0] & 0x0FU;
        if (count == 0U || count > size - 1U) {
            return 0U;
        }
        memcpy(link->packet, data + 1U, count);
        *packet = link->packet;
        return count;
    }
    if (type != CAN_TP_FOLLOWING || link->expected == 0U) {
        return 0U;
    }

    count = link->expected - link->received;
    if (count > CAN_FOLLOWING_BYTES) {
        count = CAN_FOLLOWING_BYTES;
    }
    if ((data[0] & 0x0FU) != link->next_sequence || size < count + 1U) {
        link->expected = 0U;
        return 0U;
    }
    memcpy(link->packet + link->received, data + 1U, count);
    link->received += count;
    link->next_sequence = (link->next_sequence + 1U) & 0x0FU;
    link->last_rx = HAL_GetTick();
    if (link->received != link->expected) {
        return 0U;
    }
    link->expected = 0U;
    *packet = link->packet;
    return link->received;
}

static HAL_StatusTypeDef wait_flow_control(BootCanLink *link, uint8_t *block_size, uint8_t *separation_ms,
                                           uint32_t tx_start, uint32_t timeout_ms)
{
    uint32_t start = HAL_GetTick();
    uint8_t data[CAN_FRAME_BYTES];

    while (HAL_GetTick() - start < CAN_SEGMENT_TIMEOUT &&
           HAL_GetTick() - tx_start < timeout_ms) {
        if (read_frame(link, data) >= 3U) {
            if (data[0] == CAN_TP_CONTINUE) {
                uint8_t timing = data[2];
                *block_size = data[1];
                if (timing <= 0x7FU) {
                    *separation_ms = timing;
                } else {
                    /* Round sub-millisecond values up to the RTOS time base. */
                    *separation_ms = timing >= 0xF1U && timing <= 0xF9U ? 1U : 127U;
                }
                return HAL_OK;
            }
            if (data[0] == CAN_TP_OVERFLOW) {
                return HAL_ERROR;
            }
            if (data[0] == CAN_TP_WAIT) {
                start = HAL_GetTick();
            }
        }
        osDelay(1U);
    }
    return HAL_TIMEOUT;
}

static HAL_StatusTypeDef send_packet(BootCanLink *link, const uint8_t *packet,
                                     uint16_t size, uint32_t timeout_ms)
{
    uint8_t data[CAN_FRAME_BYTES] = {0};
    uint16_t offset;
    uint8_t sequence = 1U;
    uint8_t remaining_in_block = 0U;
    uint8_t separation_ms = 0U;
    uint32_t start = HAL_GetTick();
    HAL_StatusTypeDef status;

    if (link->active == 0U || size == 0U || size > OTA_ROUTE_FRAME_MAX) {
        return HAL_ERROR;
    }
    if (size <= CAN_FOLLOWING_BYTES) {
        data[0] = (uint8_t)size;
        memcpy(data + 1U, packet, size);
        return send_frame(link, data, (uint8_t)(size + 1U), timeout_ms);
    }
    data[0] = CAN_TP_FIRST | (uint8_t)(size >> 8U);
    data[1] = (uint8_t)size;
    memcpy(data + 2U, packet, CAN_FIRST_BYTES);
    status = send_frame(link, data, CAN_FRAME_BYTES, timeout_ms);
    if (status != HAL_OK) {
        return status;
    }

    for (offset = CAN_FIRST_BYTES; offset < size;) {
        uint16_t count = size - offset;
        if (remaining_in_block == 0U) {
            status = wait_flow_control(link, &remaining_in_block, &separation_ms, start, timeout_ms);
            if (status != HAL_OK) {
                return status;
            }
            if (remaining_in_block == 0U) {
                /* All supported packets use fewer than 255 consecutive frames. */
                remaining_in_block = 255U;
            }
        }
        if (separation_ms != 0U) {
            if (remaining_time(start, timeout_ms) <= separation_ms) {
                return HAL_TIMEOUT;
            }
            osDelay(separation_ms + 1U);
        }
        if (count > CAN_FOLLOWING_BYTES) {
            count = CAN_FOLLOWING_BYTES;
        }
        data[0] = CAN_TP_FOLLOWING | sequence;
        memcpy(data + 1U, packet + offset, count);
        status = send_frame(link, data, (uint8_t)(count + 1U), remaining_time(start, timeout_ms));
        if (status != HAL_OK) {
            return status;
        }
        --remaining_in_block;
        sequence = (sequence + 1U) & 0x0FU;
        offset += count;
    }
    return HAL_OK;
}

uint16_t BootCan_Read(const uint8_t **packet)
{
    return read_packet(&local_link, packet, CAN_SEGMENT_TIMEOUT);
}

HAL_StatusTypeDef BootCan_Reply(const uint8_t *packet, uint16_t size)
{
    if (size > OTA_ROUTE_REPLY_MAX) {
        return HAL_ERROR;
    }
    return send_packet(&local_link, packet, size, CAN_REPLY_TIMEOUT);
}

#ifdef BOOT_CAN_RELAY_TX_ID
HAL_StatusTypeDef BootCan_SendDownstream(const uint8_t *packet, uint16_t size, uint32_t timeout_ms)
{
    if (downstream_link.active == 0U) {
        return HAL_ERROR;
    }
    discard_input(&downstream_link);
    return send_packet(&downstream_link, packet, size, timeout_ms);
}

uint16_t BootCan_ReadDownstream(const uint8_t **packet, uint32_t timeout_ms)
{
    return read_packet(&downstream_link, packet, timeout_ms);
}
#endif
