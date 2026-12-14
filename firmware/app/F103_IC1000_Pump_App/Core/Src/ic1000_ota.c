#include "ic1000_ota.h"
#include "cmsis_os.h"
#include "main.h"
#include "ota_app.h"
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
        port->rx_lost = false;
    } else if (port->tail != port->head) {
        *received = port->queue[port->tail];
        port->tail = (uint8_t)((port->tail + 1U) % RX_QUEUE_SIZE);
        available = true;
    }
    __set_PRIMASK(irq_mask);
    return available;
}

static HAL_StatusTypeDef send_reply(OtaSerialPort *port, const OtaAppReply *response)
{
    uint32_t baud = port->uart->Init.BaudRate;
    uint32_t timeout_ms = UART_REPLY_MARGIN_MS + (response->length * 10000U + baud - 1U) / baud;
    HAL_StatusTypeDef status;

    if (port->rs485) {
        port->transmitting = true;
        HAL_GPIO_WritePin(UASRT1_EN_GPIO_Port, UASRT1_EN_Pin, GPIO_PIN_SET);
    }
    /* HAL_UART_Transmit waits for TC, including the last stop bit. */
    status = HAL_UART_Transmit(port->uart, response->bytes, (uint16_t)response->length, timeout_ms);
    if (port->rs485) {
        HAL_GPIO_WritePin(UASRT1_EN_GPIO_Port, UASRT1_EN_Pin, GPIO_PIN_RESET);
        port->transmitting = false;
    }
    return status;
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

        if (!receive_byte(port, &received)) {
            continue;
        }
        had_input = true;
        if (OtaApp_ReceiveByte(&port->parser, received.byte, received.tick, &reply) &&
            send_reply(port, &reply) == HAL_OK && reply.reset_after_tx) {
            NVIC_SystemReset();
        }
    }
    if (!had_input) {
        osDelay(1U);
    }
}
