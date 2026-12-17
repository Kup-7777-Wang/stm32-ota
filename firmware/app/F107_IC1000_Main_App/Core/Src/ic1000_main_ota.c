#include "ic1000_main_ota.h"
#include "cmsis_os.h"
#include "main.h"
#include "ota_app.h"
#include "ota_route.h"
#include "usart.h"

#define HEARTBEAT_INTERVAL_MS 500U
#define UART_REPLY_MARGIN_MS 20U
#define RX_QUEUE_SIZE 512U
/* PD10 is inverted before MAX485 DE and /RE. */
#define BUS_TX_LEVEL GPIO_PIN_RESET
#define BUS_RX_LEVEL GPIO_PIN_SET

typedef struct {
    uint32_t tick;
    uint8_t byte;
} ReceivedByte;

static OtaAppIdentity identity = {
    .chip = 0x0107U,
    .version_major = IC1000_MAIN_APP_VERSION_MAJOR,
    .version_minor = IC1000_MAIN_APP_VERSION_MINOR,
    .version_patch = IC1000_MAIN_APP_VERSION_PATCH,
    .instrument = 0x0003U,
    .role = 0x0004U,
    .node = 107U,
    .board = 9U
};
static OtaApp parser;
static OtaAppReply reply;
static ReceivedByte queue[RX_QUEUE_SIZE];
static volatile uint16_t head;
static volatile uint16_t tail;
static volatile bool rx_lost;
static uint8_t rx_byte;
static uint32_t last_blink;
static uint32_t last_pc_rx;
static OtaRouteReceiver pc_rx;
static OtaRouteReceiver bus_rx;
static uint8_t downstream_request[OTA_ROUTE_INNER_MAX];
static uint8_t route_error[OTA_ROUTE_REPLY_MAX];

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* This APP has no process-control or downstream jobs yet. */
    return true;
}

static void arm_receive(void)
{
    if (HAL_UART_Receive_IT(&huart1, &rx_byte, 1U) != HAL_OK) {
        rx_lost = true;
    }
}

void HAL_UART_RxCpltCallback(UART_HandleTypeDef *uart)
{
    uint16_t next;

    if (uart != &huart1 || uart->ErrorCode != HAL_UART_ERROR_NONE) {
        return;
    }
    if (!rx_lost) {
        next = (uint16_t)((head + 1U) % RX_QUEUE_SIZE);
        if (next != tail) {
            queue[head].byte = rx_byte;
            queue[head].tick = HAL_GetTick();
            head = next;
        } else {
            rx_lost = true;
        }
    }
    arm_receive();
}

void HAL_UART_ErrorCallback(UART_HandleTypeDef *uart)
{
    if (uart == &huart1) {
        rx_lost = true;
        if (uart->RxState == HAL_UART_STATE_READY) {
            __HAL_UART_CLEAR_OREFLAG(uart);
            arm_receive();
        }
    }
}

static bool receive_byte(ReceivedByte *received)
{
    uint32_t irq_mask = __get_PRIMASK();
    bool available = false;

    __disable_irq();
    if (rx_lost) {
        tail = head;
        parser.received = 0U;
        pc_rx.count = 0U;
        rx_lost = false;
    } else if (tail != head) {
        *received = queue[tail];
        tail = (uint16_t)((tail + 1U) % RX_QUEUE_SIZE);
        available = true;
    }
    __set_PRIMASK(irq_mask);
    return available;
}

static void update_heartbeat(void)
{
    uint32_t now = HAL_GetTick();

    if (now - last_blink >= HEARTBEAT_INTERVAL_MS) {
        last_blink = now;
        HAL_GPIO_TogglePin(LED_GPIO_Port, LED_Pin);
    }
}

static HAL_StatusTypeDef send_frame(UART_HandleTypeDef *uart, const uint8_t *bytes, uint16_t size)
{
    uint32_t baud = uart->Init.BaudRate;
    uint32_t timeout = UART_REPLY_MARGIN_MS + (size * 10000U + baud - 1U) / baud;
    return HAL_UART_Transmit(uart, bytes, size, timeout);
}

static uint16_t receive_downstream_reply(OtaRouteAddress target, uint8_t sequence, uint8_t command)
{
    uint32_t start = HAL_GetTick();
    uint32_t last_byte = start;
    uint32_t timeout = OtaRoute_ReplyTimeoutMs(command);

    bus_rx.count = 0U;
    while (HAL_GetTick() - start < timeout) {
        uint8_t byte;
        update_heartbeat();
        if (HAL_UART_Receive(&huart3, &byte, 1U, 10U) == HAL_OK) {
            uint32_t now = HAL_GetTick();
            uint16_t size;
            if (now - last_byte >= OTA_APP_FRAME_TIMEOUT_MS) {
                bus_rx.count = 0U;
            }
            last_byte = now;
            size = OtaRoute_ReceiveByte(&bus_rx, byte);
            if (size != 0U && OtaRoute_CheckReply(bus_rx.bytes, size, target, sequence, (uint8_t)(command | 0x80U))) {
                return size;
            }
        }
    }
    return 0U;
}

static void forward_downstream(const uint8_t *frame, uint16_t size)
{
    OtaRouteAddress target = {0U, 0U};
    uint16_t inner_size = OtaRoute_UnwrapIc1000Request(frame, size, &target,
                                                      downstream_request, sizeof(downstream_request));
    OtaRouteStatus status = OTA_ROUTE_BAD_REQUEST;
    uint16_t reply_size;
    uint8_t sequence = frame[4];

    if (inner_size != 0U) {
        HAL_StatusTypeDef sent;

        HAL_GPIO_WritePin(USART3_EN_GPIO_Port, USART3_EN_Pin, BUS_TX_LEVEL);
        sent = send_frame(&huart3, frame, size);
        /* Discard any transmit echo before enabling the RS485 receiver. */
        __HAL_UART_CLEAR_OREFLAG(&huart3);
        HAL_GPIO_WritePin(USART3_EN_GPIO_Port, USART3_EN_Pin, BUS_RX_LEVEL);
        if (sent == HAL_OK) {
            reply_size = receive_downstream_reply(target, sequence, downstream_request[3]);
            if (reply_size != 0U) {
                (void)send_frame(&huart1, bus_rx.bytes, reply_size);
                return;
            }
            status = OTA_ROUTE_NO_REPLY;
        } else {
            status = OTA_ROUTE_LINK_ERROR;
        }
    }
    reply_size = OtaRoute_WrapReply(target.board, target.node, sequence, status, NULL, 0U, route_error);
    (void)send_frame(&huart1, route_error, reply_size);
}

void IC1000_MainOtaInit(void)
{
    const volatile uint8_t *uid = (const volatile uint8_t *)UID_BASE;
    size_t index;

    identity.flash_kib = *(const volatile uint16_t *)FLASHSIZE_BASE;
    for (index = 0U; index < OTA_APP_UID_SIZE; ++index) {
        identity.uid[index] = uid[index];
    }
    OtaApp_Init(&parser, &identity, can_enter_bootloader, NULL);
    last_blink = HAL_GetTick();
    HAL_GPIO_WritePin(USART3_EN_GPIO_Port, USART3_EN_Pin, BUS_RX_LEVEL);
    __HAL_UART_CLEAR_OREFLAG(&huart1);
    arm_receive();
}

void IC1000_MainOtaPoll(void)
{
    ReceivedByte received;
    uint16_t size;
    uint16_t index;

    update_heartbeat();
    if (!receive_byte(&received)) {
        osDelay(1U);
        return;
    }
    if (received.tick - last_pc_rx >= OTA_APP_FRAME_TIMEOUT_MS) {
        pc_rx.count = 0U;
    }
    last_pc_rx = received.tick;
    size = OtaRoute_ReceiveByte(&pc_rx, received.byte);
    if (size != 0U && pc_rx.bytes[3] == OTA_ROUTE_REQUEST) {
        forward_downstream(pc_rx.bytes, size);
        return;
    }
    if (size > OTA_APP_MAX_REQUEST_SIZE) {
        return;
    }
    for (index = 0U; index < size; ++index) {
        if (OtaApp_ReceiveByte(&parser, pc_rx.bytes[index], received.tick, &reply) &&
            send_frame(&huart1, reply.bytes, (uint16_t)reply.length) == HAL_OK && reply.reset_after_tx) {
            NVIC_SystemReset();
        }
    }
}
