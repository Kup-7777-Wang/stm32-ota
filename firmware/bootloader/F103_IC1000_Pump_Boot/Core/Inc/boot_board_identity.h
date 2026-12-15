#ifndef BOOT_BOARD_IDENTITY_H
#define BOOT_BOARD_IDENTITY_H

#include "boot_info.h"

/* Default identity for the standalone F103 bench target. */
#define BOOT_BOARD_INSTRUMENT BOOT_INSTRUMENT_F103_BENCH
#define BOOT_BOARD_ROLE       BOOT_MODULE_F103_LEAF
#define BOOT_BOARD_NODE_ID    103U
#define BOOT_BOARD_TYPE       BOOT_BOARD_IC1000_HIGH_PRESSURE_PUMP

#endif
