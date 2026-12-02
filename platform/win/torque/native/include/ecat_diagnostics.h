#ifndef ECAT_DIAGNOSTICS_H
#define ECAT_DIAGNOSTICS_H
#include <stdint.h>
/* Fixed four-byte fields; mirrored by the managed interop declarations. */
typedef struct { int32_t state_result, al_result; uint32_t state, al_code; } nl_slave_diagnostic_t;
typedef struct { int32_t result, vendor_error; uint32_t mode; float sensitivity, range; } nl_channel_diagnostic_t;
typedef struct {
    int32_t master_result;
    uint32_t master_state;
    nl_slave_diagnostic_t slaves[2];
    nl_channel_diagnostic_t channels[6];
} nl_ecat_diagnostics_t;
#endif
