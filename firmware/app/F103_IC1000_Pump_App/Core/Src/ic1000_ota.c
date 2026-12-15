#include "ic1000_ota.h"
#include "cmsis_os.h"
#include "main.h"
#include "ota_app.h"
#include "ota_route.h"
#include "usart.h"

#define HEARTBEAT_INTERVAL_MS 500U
#define UART_REPLY_MARGIN_MS 20U
#define RX_QUEUE_SIZE 64U

typedef struct {
    uint32_t tick;
    uint8_t byte;
} ReceivedByte;

typedef struct {
    UART_HandleTypeDef *uart;
    bool rs485;
    OtaApp parser;
    ReceivedByte queue[RX_QUEUE_SIZE];
    volatile uint8_t head;
    volatile uint8_t tail;
    volatile bool rx_lost;
    volatile bool transmitting;
    uint8_t rx_byte;
} OtaSerialPort;

static OtaAppIdentity identity;
static OtaAppReply reply;
static uint32_t last_blink;
static uint32_t last_route_rx;
static OtaRouteReceiver route_rx;
static uint8_t route_inner[OTA_APP_MAX_REQUEST_SIZE];
static uint8_t route_reply[OTA_ROUTE_REPLY_MAX];
static OtaSerialPort ports[] = {
    { .uart = &huart1, .rs485 = true },
    { .uart = &huart3 }
};

static OtaSerialPort *find_port(const UART_HandleTypeDef *uart)
{
    size_t index;

    for (index = 0U; index < sizeof(ports) / sizeof(ports[0]); ++index) {
        if (ports[index].uart == uart) {
            return &ports[index];
        }
    }
    return NULL;
}

static void arm_receive(OtaSerialPort *port)
{
    if (HAL_UART_Receive_IT(port->uart, &port->rx_byte, 1U) != HAL_OK) {
        port->rx_lost = true;
    }
}

void HAL_UART_RxCpltCallback(UART_HandleTypeDef *uart)
{
    OtaSerialPort *port = find_port(uart);

    if (port == NULL || uart->ErrorCode != HAL_UART_ERROR_NONE) {
        return;
    }
    if (!port->transmitting && !port->rx_lost) {
        uint8_t head = port->head;
        uint8_t next = (uint8_t)((head + 1U) % RX_QUEUE_SIZE);

        if (next != port->tail) {
            port->queue[head].byte = port->rx_byte;
            port->queue[head].tick = HAL_GetTick();
            port->head = next;
        } else {
            port->rx_lost = true;
        }
    }
    arm_receive(port);
}

void HAL_UART_ErrorCallback(UART_HandleTypeDef *uart)
{
    OtaSerialPort *port = find_port(uart);

    if (port != NULL) {
        port->rx_lost = true;
        if (uart->RxState == HAL_UART_STATE_READY) {
            __HAL_UART_CLEAR_OREFLAG(uart);
            arm_receive(port);
        }
    }
}

static bool receive_byte(OtaSerialPort *port, ReceivedByte *received)
{
    uint32_t irq_mask = __get_PRIMASK();
    bool available = false;

    __disable_irq();
    if (port->rx_lost) {
        port->tail = port->head;
        port->parser.received = 0U;
        if (port->rs485) {
            route_rx.count = 0U;
        }
        port->rx_lost = false;
    } else if (port->tail != port->head) {
        *received = port->queue[port->tail];
        port->tail = (uint8_t)((port->tail + 1U) % RX_QUEUE_SIZE);
        available = true;
    }
    __set_PRIMASK(irq_mask);
    return available;
}

static HAL_StatusTypeDef send_reply(OtaSerialPort *port, const uint8_t *bytes, uint16_t size)
{
    uint32_t baud = port->uart->Init.BaudRate;
    uint32_t timeout_ms = UART_REPLY_MARGIN_MS + (size * 10000U + baud - 1U) / baud;
    HAL_StatusTypeDef status;

    if (port->rs485) {
        port->transmitting = true;
        HAL_GPIO_WritePin(UASRT1_EN_GPIO_Port, UASRT1_EN_Pin, GPIO_PIN_SET);
    }
    /* HAL_UART_Transmit waits for TC, including the last stop bit. */
    status = HAL_UART_Transmit(port->uart, bytes, size, timeout_ms);
    if (port->rs485) {
        HAL_GPIO_WritePin(UASRT1_EN_GPIO_Port, UASRT1_EN_Pin, GPIO_PIN_RESET);
        port->transmitting = false;
    }
    return status;
}

static uint16_t receive_rs485(OtaApp *parser, ReceivedByte received, const uint8_t **response)
{
    const uint8_t *frame = route_rx.bytes;
    uint16_t size;
    uint16_t index;
    bool routed;

    if (received.tick - last_route_rx >= OTA_APP_FRAME_TIMEOUT_MS) {
        route_rx.count = 0U;
    }
    last_route_rx = received.tick;
    size = OtaRoute_ReceiveByte(&route_rx, received.byte);
    if (size == 0U) {
        return 0U;
    }
    routed = frame[3] == OTA_ROUTE_REQUEST;
    if (routed) {
        size = OtaRoute_UnwrapPumpRequest(frame, size, route_inner, sizeof(route_inner));
        frame = route_inner;
    } else if (size > OTA_APP_MAX_REQUEST_SIZE) {
        return 0U;
    }
    for (index = 0U; index < size; ++index) {
        if (OtaApp_ReceiveByte(parser, frame[index], received.tick, &reply)) {
            if (routed) {
                *response = route_reply;
                return OtaRoute_WrapPumpReply(frame[4], OTA_ROUTE_OK, reply.bytes, (uint16_t)reply.length, route_reply);
            }
            return (uint16_t)reply.length;
        }
    }
    return 0U;
}

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* Integrate the pump's idle/safe-state check here when its control logic is present. */
    return true;
}

void IC1000_OtaInit(void)
{
    const volatile uint8_t *uid = (const volatile uint8_t *)UID_BASE;
    size_t index;

    identity.chip = 0x0103U;
    identity.version_major = IC1000_APP_VERSION_MAJOR;
    identity.version_minor = IC1000_APP_VERSION_MINOR;
    identity.version_patch = IC1000_APP_VERSION_PATCH;
    identity.flash_kib = *(const volatile uint16_t *)FLASHSIZE_BASE;
    identity.instrument = 0x7FFFU;
    identity.role = 3U;
    identity.node = 103U;
    identity.board = 16U;
    for (index = 0U; index < OTA_APP_UID_SIZE; ++index) {
        identity.uid[index] = uid[index];
    }
    HAL_GPIO_WritePin(UASRT1_EN_GPIO_Port, UASRT1_EN_Pin, GPIO_PIN_RESET);
    for (index = 0U; index < sizeof(ports) / sizeof(ports[0]); ++index) {
        OtaSerialPort *port = &ports[index];

        OtaApp_Init(&port->parser, &identity, can_enter_bootloader, NULL);
        __HAL_UART_CLEAR_OREFLAG(port->uart);
        arm_receive(port);
    }
    last_blink = HAL_GetTick();
}

void IC1000_OtaPoll(void)
{
    uint32_t now_ms = HAL_GetTick();
    bool had_input = false;
    size_t index;

    if (now_ms - last_blink >= HEARTBEAT_INTERVAL_MS) {
        last_blink = now_ms;
        HAL_GPIO_TogglePin(LED_GPIO_Port, LED_Pin);
    }
    for (index = 0U; index < sizeof(ports) / sizeof(ports[0]); ++index) {
        OtaSerialPort *port = &ports[index];
        ReceivedByte received;
        const uint8_t *response = reply.bytes;
        uint16_t size = 0U;

        if (!receive_byte(port, &received)) {
            continue;
        }
        had_input = true;
        if (port->rs485) {
            size = receive_rs485(&port->parser, received, &response);
        } else if (OtaApp_ReceiveByte(&port->parser, received.byte, received.tick, &reply)) {
            size = (uint16_t)reply.length;
        }
        if (size != 0U && send_reply(port, response, size) == HAL_OK && reply.reset_after_tx) {
            NVIC_SystemReset();
        }
    }
    if (!had_input) {
        osDelay(1U);
    }
}
