#include "boot_serial.h"
#include "main.h"
#include "usart.h"

#define BOOT_SERIAL_QUEUE_SIZE 256U
#define BOOT_SERIAL_GAP_MS 20U
#define BOOT_SERIAL_GAP_FLAG 0x100U

typedef struct {
    UART_HandleTypeDef *uart;
    GPIO_TypeDef *direction_port;
    uint16_t direction_pin;
    GPIO_PinState direction_rx_level; /* Defaults to GPIO_PIN_RESET. */
    uint16_t queue[BOOT_SERIAL_QUEUE_SIZE];
    volatile uint8_t head;
    volatile uint8_t tail;
    volatile uint8_t rx_lost;
    volatile uint8_t tx_active;
    uint8_t rx_byte;
    uint32_t last_rx_tick;
} BootSerialPort;

/* The uint8_t positions wrap at the end of the 256-entry queues. */
static BootSerialPort ports[BOOT_SERIAL_COUNT] = BOOT_SERIAL_PORTS;

static BootSerialPort *find_port(UART_HandleTypeDef *uart)
{
    unsigned link;

    for (link = 0U; link < BOOT_SERIAL_COUNT; ++link) {
        if (ports[link].uart == uart) {
            return &ports[link];
        }
    }
    return 0;
}

static void arm_receive(BootSerialPort *port)
{
    if (HAL_UART_Receive_IT(port->uart, &port->rx_byte, 1U) != HAL_OK) {
        port->rx_lost = 1U;
    }
}

void BootSerial_Start(void)
{
    unsigned link;

    for (link = 0U; link < BOOT_SERIAL_COUNT; ++link) {
        BootSerialPort *port = &ports[link];

        if (port->direction_port != 0) {
            HAL_GPIO_WritePin(port->direction_port, port->direction_pin, port->direction_rx_level);
        }
        __HAL_UART_CLEAR_OREFLAG(port->uart);
        arm_receive(port);
    }
}

void HAL_UART_RxCpltCallback(UART_HandleTypeDef *uart)
{
    BootSerialPort *port = find_port(uart);

    /* Let the HAL error callback handle bytes received with a UART error. */
    if (port == 0 || uart->ErrorCode != HAL_UART_ERROR_NONE) {
        return;
    }
    if (port->tx_active == 0U && port->rx_lost == 0U) {
        uint8_t head = port->head;
        uint8_t next = (uint8_t)(head + 1U);

        if (next != port->tail) {
            uint32_t now = HAL_GetTick();
            uint16_t event = port->rx_byte;
            if ((now - port->last_rx_tick) >= BOOT_SERIAL_GAP_MS) {
                event |= BOOT_SERIAL_GAP_FLAG;
            }
            port->last_rx_tick = now;
            port->queue[head] = event;
            port->head = next;
        } else {
            port->rx_lost = 1U;
        }
    }
    arm_receive(port);
}

void HAL_UART_ErrorCallback(UART_HandleTypeDef *uart)
{
    BootSerialPort *port = find_port(uart);

    if (port != 0) {
        port->rx_lost = 1U;
        if (uart->RxState == HAL_UART_STATE_READY) {
            __HAL_UART_CLEAR_OREFLAG(uart);
            arm_receive(port);
        }
    }
}

BootSerialReadResult BootSerial_Read(BootSerialLink link, uint8_t *byte)
{
    BootSerialPort *port = &ports[link];
    uint32_t irq_mask = __get_PRIMASK();
    uint16_t event;
    BootSerialReadResult result = BOOT_SERIAL_EMPTY;

    __disable_irq();
    if (port->rx_lost != 0U) {
        /* Drop the incomplete stream before re-entering the frame parser. */
        port->tail = port->head;
        port->rx_lost = 0U;
        result = BOOT_SERIAL_RX_LOST;
    } else if (port->tail != port->head) {
        event = port->queue[port->tail];
        ++port->tail;
        *byte = (uint8_t)event;
        result = (event & BOOT_SERIAL_GAP_FLAG) != 0U ? BOOT_SERIAL_NEW_FRAME : BOOT_SERIAL_BYTE;
    }
    __set_PRIMASK(irq_mask);
    return result;
}

#ifdef BOOT_GATEWAY_BUS_LINK
void BootSerial_DiscardInput(BootSerialLink link)
{
    BootSerialPort *port = &ports[link];
    uint32_t irq_mask = __get_PRIMASK();

    __disable_irq();
    port->tail = port->head;
    port->rx_lost = 0U;
    __set_PRIMASK(irq_mask);
}
#endif

HAL_StatusTypeDef BootSerial_Reply(BootSerialLink link, const uint8_t *data, uint16_t size)
{
    BootSerialPort *port = &ports[link];
    uint32_t baud = port->uart->Init.BaudRate;
    uint32_t timeout = 20U + (size * 10000U + baud - 1U) / baud;
    HAL_StatusTypeDef status;

    if (port->direction_port != 0) {
        GPIO_PinState tx_level = port->direction_rx_level == GPIO_PIN_SET ? GPIO_PIN_RESET : GPIO_PIN_SET;
        port->tx_active = 1U;
        HAL_GPIO_WritePin(port->direction_port, port->direction_pin, tx_level);
    }
    /* HAL_UART_Transmit waits for TC, including the final stop bit. */
    status = HAL_UART_Transmit(port->uart, data, size, timeout);
    if (port->direction_port != 0) {
        HAL_GPIO_WritePin(port->direction_port, port->direction_pin, port->direction_rx_level);
        port->tx_active = 0U;
    }
    return status;
}
