#ifndef BOOT_INFO_H
#define BOOT_INFO_H

#include <stdint.h>
#include "boot_upgrade.h"

#define BOOT_INFO_MAX_REQUEST_SIZE (17U + BOOT_UPGRADE_BLOCK_SIZE)
#define BOOT_INFO_MAX_REPLY_SIZE 37U
#define BOOT_INFO_APP_STATUS_REQUEST 0x19U

typedef enum {
    BOOT_INSTRUMENT_F429_NETWORK = 0x0001,
    BOOT_INSTRUMENT_DUAL_F107 = 0x0002,
    BOOT_INSTRUMENT_IC1000_HOST = 0x0003,
    BOOT_INSTRUMENT_F103_BENCH = 0x7FFF
} BootInstrumentType;

typedef enum {
    BOOT_MODULE_F429_GATEWAY = 0x0001,
    BOOT_MODULE_F407_CONTROLLER = 0x0002,
    BOOT_MODULE_F103_LEAF = 0x0003,
    BOOT_MODULE_F107_GATEWAY = 0x0004,
    BOOT_MODULE_F107_LEAF = 0x0005
} BootModuleRole;

typedef enum {
    BOOT_BOARD_INVALID = 0,
    BOOT_BOARD_IC2000_MID_CONTROLLER = 1,
    BOOT_BOARD_IC2000_DETECTOR_MODULE = 2,
    BOOT_BOARD_IC2000_AS160_SAMPLER = 3,
    BOOT_BOARD_IC2000_GENERATOR = 4,
    BOOT_BOARD_IC2000_COLUMN_OVEN = 5,
    BOOT_BOARD_IC2000_HIGH_PRESSURE_PUMP = 6,
    BOOT_BOARD_IC2000_CONDUCTIVITY_DETECTOR = 7,
    BOOT_BOARD_IC2000_AMPEROMETRIC_DETECTOR = 8,
    BOOT_BOARD_IC1000_HOST = 9,
    BOOT_BOARD_IC1000_AS160_SAMPLER = 10,
    BOOT_BOARD_IC1000_GENERATOR = 11,
    BOOT_BOARD_IC3000_MID_CONTROLLER = 12,
    BOOT_BOARD_IC3000_HOST = 13,
    BOOT_BOARD_IC3000_ONLINE_SAMPLER = 14,
    BOOT_BOARD_IC3000_AS160_SAMPLER = 15,
    BOOT_BOARD_IC1000_HIGH_PRESSURE_PUMP = 16,
    BOOT_BOARD_IC1000_QUATERNARY_PUMP = 17
} BootBoardType;

typedef struct {
    uint16_t flash_kib;
    uint16_t instrument_type;
    uint16_t module_role;
    uint16_t node_id;
    uint32_t uid[3];
    uint16_t board_type;
} BootDeviceIdentity;

typedef struct {
    uint8_t bytes[BOOT_INFO_MAX_REQUEST_SIZE];
    uint16_t count;
    uint8_t run_requested;
    uint8_t allow_text_probe;
    uint8_t hold_boot; /* The most recent reply should cancel pending automatic startup. */
} BootInfoReceiver;

typedef struct {
    BootUpgradeSession upgrade;
    const BootInfoReceiver *owner;
} BootInfoSession;

uint16_t BootInfo_ReceiveByte(BootInfoReceiver *receiver, BootInfoSession *session, uint8_t byte,
                              const BootDeviceIdentity *device,
                              uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE]);

#endif
