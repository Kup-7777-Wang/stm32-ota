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

static uint32_t rx_id;
static uint32_t tx_id;
static uint8_t active;
static uint16_t expected;
static uint16_t received;
static uint8_t next_sequence;
static uint32_t last_rx;
static uint8_t rx_packet[OTA_ROUTE_FRAME_MAX];

void BootCan_Start(uint32_t request_id, uint32_t reply_id)
{
    const uint32_t filter_id = (request_id << 3U) | CAN_ID_EXT;
    CAN_FilterTypeDef filter = {0};

    active = 0U;
    expected = 0U;
    rx_id = request_id;
    tx_id = reply_id;
    filter.FilterMode = CAN_FILTERMODE_IDMASK;
    filter.FilterScale = CAN_FILTERSCALE_32BIT;
    filter.FilterIdHigh = filter_id >> 16U;
    filter.FilterIdLow = filter_id & 0xFFFFU;
    filter.FilterMaskIdHigh = 0xFFFFU;
    filter.FilterMaskIdLow = 0xFFFEU; /* Match the ID, IDE and RTR bits. */
    filter.FilterFIFOAssignment = CAN_FILTER_FIFO0;
    filter.FilterActivation = ENABLE;
    filter.SlaveStartFilterBank = 14U;

    if (HAL_CAN_ConfigFilter(&hcan, &filter) == HAL_OK &&
        HAL_CAN_Start(&hcan) == HAL_OK) {
        active = 1U;
    }
}

static uint8_t read_frame(uint8_t data[CAN_FRAME_BYTES])
{
    CAN_RxHeaderTypeDef header;

    if (__HAL_CAN_GET_FLAG(&hcan, CAN_FLAG_FOV0)) {
        unsigned i;
        __HAL_CAN_CLEAR_FLAG(&hcan, CAN_FLAG_FOV0);
        expected = 0U;
        for (i = 0U; i < CAN_RX_FIFO_DEPTH && HAL_CAN_GetRxFifoFillLevel(&hcan, CAN_RX_FIFO0) > 0U; ++i) {
            (void)HAL_CAN_GetRxMessage(&hcan, CAN_RX_FIFO0, &header, data);
        }
        return 0U;
    }
    if (HAL_CAN_GetRxFifoFillLevel(&hcan, CAN_RX_FIFO0) == 0U ||
        HAL_CAN_GetRxMessage(&hcan, CAN_RX_FIFO0, &header, data) != HAL_OK ||
        header.IDE != CAN_ID_EXT || header.RTR != CAN_RTR_DATA ||
        header.ExtId != rx_id || header.DLC > CAN_FRAME_BYTES) {
        return 0U;
    }
    return (uint8_t)header.DLC;
}

static HAL_StatusTypeDef send_frame(uint8_t data[CAN_FRAME_BYTES], uint8_t size)
{
    static const uint32_t complete[] = {CAN_FLAG_RQCP0, CAN_FLAG_RQCP1, CAN_FLAG_RQCP2};
    static const uint32_t success[] = {CAN_FLAG_TXOK0, CAN_FLAG_TXOK1, CAN_FLAG_TXOK2};
    CAN_TxHeaderTypeDef header = {0};
    HAL_StatusTypeDef status;
    uint32_t mailbox;
    uint32_t start;
    unsigned index;

    header.ExtId = tx_id;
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
        if (HAL_GetTick() - start >= CAN_SEGMENT_TIMEOUT) {
            (void)HAL_CAN_AbortTxRequest(&hcan, mailbox);
            return HAL_TIMEOUT;
        }
        osDelay(1U);
    }
    status = __HAL_CAN_GET_FLAG(&hcan, success[index]) ? HAL_OK : HAL_ERROR;
    __HAL_CAN_CLEAR_FLAG(&hcan, complete[index]);
    return status;
}

uint16_t BootCan_Read(const uint8_t **packet)
{
    uint8_t data[CAN_FRAME_BYTES];
    uint8_t size;
    uint8_t type;
    uint16_t count;

    if (active == 0U) {
        return 0U;
    }
    if (expected != 0U && HAL_GetTick() - last_rx >= CAN_SEGMENT_TIMEOUT) {
        expected = 0U;
    }
    size = read_frame(data);
    if (size == 0U) {
        return 0U;
    }
    type = data[0] & 0xF0U;
    if (type == CAN_TP_FIRST) {
        uint16_t length;
        uint8_t flow[CAN_FRAME_BYTES] = {CAN_TP_CONTINUE, 0U, CAN_RX_STMIN};

        expected = 0U;
        if (size != CAN_FRAME_BYTES) {
            return 0U;
        }
        length = (uint16_t)(((uint16_t)(data[0] & 0x0FU) << 8U) | data[1]);
        if (length <= CAN_FOLLOWING_BYTES) {
            return 0U;
        }
        if (length > sizeof(rx_packet)) {
            flow[0] = CAN_TP_OVERFLOW;
            (void)send_frame(flow, 3U);
            return 0U;
        }
        if (send_frame(flow, 3U) == HAL_OK) {
            memcpy(rx_packet, data + 2U, CAN_FIRST_BYTES);
            received = CAN_FIRST_BYTES;
            expected = length;
            next_sequence = 1U;
            last_rx = HAL_GetTick();
        }
        return 0U;
    }
    if (type == CAN_TP_SINGLE) {
        expected = 0U;
        count = data[0] & 0x0FU;
        if (count == 0U || count > size - 1U) {
            return 0U;
        }
        memcpy(rx_packet, data + 1U, count);
        *packet = rx_packet;
        return count;
    }
    if (type != CAN_TP_FOLLOWING || expected == 0U) {
        return 0U;
    }

    count = expected - received;
    if (count > CAN_FOLLOWING_BYTES) {
        count = CAN_FOLLOWING_BYTES;
    }
    if ((data[0] & 0x0FU) != next_sequence || size < count + 1U) {
        expected = 0U;
        return 0U;
    }
    memcpy(rx_packet + received, data + 1U, count);
    received += count;
    next_sequence = (next_sequence + 1U) & 0x0FU;
    last_rx = HAL_GetTick();
    if (received != expected) {
        return 0U;
    }
    expected = 0U;
    *packet = rx_packet;
    return received;
}

static HAL_StatusTypeDef wait_flow_control(uint8_t *block_size, uint8_t *separation_ms, uint32_t tx_start)
{
    uint32_t start = HAL_GetTick();
    uint8_t data[CAN_FRAME_BYTES];

    while (HAL_GetTick() - start < CAN_SEGMENT_TIMEOUT &&
           HAL_GetTick() - tx_start < CAN_REPLY_TIMEOUT) {
        if (read_frame(data) >= 3U) {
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

HAL_StatusTypeDef BootCan_Reply(const uint8_t *packet, uint16_t size)
{
    uint8_t data[CAN_FRAME_BYTES] = {0};
    uint16_t offset;
    uint8_t sequence = 1U;
    uint8_t remaining_in_block = 0U;
    uint8_t separation_ms = 0U;
    uint32_t start = HAL_GetTick();
    HAL_StatusTypeDef status;

    if (active == 0U || size == 0U || size > OTA_ROUTE_REPLY_MAX) {
        return HAL_ERROR;
    }
    if (size <= CAN_FOLLOWING_BYTES) {
        data[0] = (uint8_t)size;
        memcpy(data + 1U, packet, size);
        return send_frame(data, (uint8_t)(size + 1U));
    }
    data[0] = CAN_TP_FIRST | (uint8_t)(size >> 8U);
    data[1] = (uint8_t)size;
    memcpy(data + 2U, packet, CAN_FIRST_BYTES);
    status = send_frame(data, CAN_FRAME_BYTES);
    if (status != HAL_OK) {
        return status;
    }

    for (offset = CAN_FIRST_BYTES; offset < size;) {
        uint16_t count = size - offset;
        if (remaining_in_block == 0U) {
            status = wait_flow_control(&remaining_in_block, &separation_ms, start);
            if (status != HAL_OK) {
                return status;
            }
            if (remaining_in_block == 0U) {
                /* This project cannot send 255 consecutive frames in one reply. */
                remaining_in_block = 255U;
            }
        }
        if (separation_ms != 0U) {
            osDelay(separation_ms + 1U);
        }
        if (HAL_GetTick() - start >= CAN_REPLY_TIMEOUT) {
            return HAL_TIMEOUT;
        }
        if (count > CAN_FOLLOWING_BYTES) {
            count = CAN_FOLLOWING_BYTES;
        }
        data[0] = CAN_TP_FOLLOWING | sequence;
        memcpy(data + 1U, packet + offset, count);
        status = send_frame(data, (uint8_t)(count + 1U));
        if (status != HAL_OK) {
            return status;
        }
        --remaining_in_block;
        sequence = (sequence + 1U) & 0x0FU;
        offset += count;
    }
    return HAL_OK;
}
