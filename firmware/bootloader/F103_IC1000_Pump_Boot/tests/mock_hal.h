#ifndef MOCK_HAL_H
#define MOCK_HAL_H

#include <stdint.h>

#define MOCK_FLASH_BASE 0x08000000U
#define MOCK_FLASH_SIZE 0x40000U

/* Re-allocates/erases the simulated 256 KiB Flash and clears failure injection. */
int mock_flash_reset(void);

/* -1 disables the limit. When set to N, the N-th and later half-word programs fail. */
void mock_flash_fail_program_after(int half_words);

/* Makes the next page erase fail without touching Flash content. */
void mock_flash_fail_next_erase(void);

/* Number of half words programmed since the last reset. */
int mock_flash_program_count(void);

#endif
