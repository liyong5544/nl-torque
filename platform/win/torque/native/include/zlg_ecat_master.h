#ifndef ZLG_ECAT_MASTER_H
#define ZLG_ECAT_MASTER_H

#include <stdint.h>

#include "ecat_enc4a.h"
#include "ecat_ft6a.h"
#include "ecat_diagnostics.h"
#include "nl_acquisition.h"

#ifdef __cplusplus
extern "C" {
#endif

#define ZLG_ECAT_SLAVE_NONE UINT16_MAX /* Optional encoder is absent. */
#define ZLG_ECAT_VENDOR_ID 0x00078B0Eu
#define ENC4A_PRODUCT_CODE 0x454E4334u
#define FT6A_PRODUCT_CODE 0x46543641u

enum {
    ZLG_ECAT_OK = 0,
    ZLG_ECAT_ERR_ARGUMENT = -1,
    ZLG_ECAT_ERR_VENDOR_API = -2,
    ZLG_ECAT_ERR_SLAVE = -3,
    ZLG_ECAT_ERR_PDO_LAYOUT = -4,
    ZLG_ECAT_ERR_OP_TIMEOUT = -5,
    ZLG_ECAT_ERR_BUSY = -6,
    ZLG_ECAT_ERR_VERIFY = -7,
    ZLG_ECAT_ERR_UNAVAILABLE = -8,
    ZLG_ECAT_ERR_NOT_OP = -9,
    ZLG_ECAT_ERR_DATA_TIMEOUT = -10,
    ZLG_ECAT_ERR_SENSOR_MODE = -11
};

typedef struct {
    uint32_t board_alias;
    uint32_t channel;
    const char *eni_path;
    uint16_t enc4a_slave_index;
    uint16_t ft6a_slave_index;
    uint32_t op_timeout_ms; /* 0 uses 10 seconds. */
    uint8_t diagnostic_only; /* Retain the session in Pre-OP; never write parameters. */
    uint8_t ft6a_startup_config_mask; /* Bit N applies channel N in Pre-OP. */
    ft6a_channel_config_t ft6a_startup_config[FT6A_CHANNEL_COUNT];
    enc4a_data_callback_t enc4a_callback;
    void *enc4a_user_data;
    ft6a_data_callback_t ft6a_callback;
    void *ft6a_user_data;
} zlg_ecat_config_t;

typedef struct {
    void *handle;
    void *ownership_mutex;
    uint8_t *input_pi;
    uint32_t input_pi_size;
    uint32_t main_cycle_us;
    uint64_t last_state_check_ns;
    uint64_t last_pdo_ns;
    uint32_t enc4a_offset;
    uint32_t ft6a_offset;
    uint16_t enc4a_slave_index;
    uint16_t ft6a_slave_index;
    int32_t last_vendor_error;
    uint8_t bus_started;
    uint8_t pi_enabled;
    uint8_t enc4a_seen;
    uint8_t ft6a_seen;
    uint8_t discard_input; /* Discard samples spanning a configuration write. */
    uint8_t last_enc4a_pdo[ENC4A_INPUT_PDO_SIZE];
    uint8_t last_ft6a_pdo[FT6A_INPUT_PDO_SIZE];
    enc4a_data_callback_t enc4a_callback;
    void *enc4a_user_data;
    ft6a_data_callback_t ft6a_callback;
    void *ft6a_user_data;
} zlg_ecat_master_t;

void zlg_ecat_master_init(zlg_ecat_master_t *master);
int zlg_ecat_master_open(zlg_ecat_master_t *master,
                         const zlg_ecat_config_t *config);
int zlg_ecat_master_poll(zlg_ecat_master_t *master, uint32_t timeout_ms);
int zlg_ecat_master_diagnose(zlg_ecat_master_t *master, nl_ecat_diagnostics_t *diagnostics, int read_parameters);
int zlg_ecat_master_enter_op(zlg_ecat_master_t *master);
int zlg_ecat_master_request_preop(zlg_ecat_master_t *master);

/* Call these serially from the thread that owns the EtherCAT handle. */
int zlg_ecat_ft6a_read_channel_config(zlg_ecat_master_t *master,
                                      uint8_t channel,
                                      ft6a_channel_config_t *config,
                                      uint32_t timeout_ms);
int zlg_ecat_ft6a_apply_channel_config(zlg_ecat_master_t *master,
                                       uint8_t channel,
                                       const ft6a_channel_config_t *config,
                                       uint32_t timeout_ms);
int zlg_ecat_ft6a_restore_channel_config(zlg_ecat_master_t *master, uint8_t channel,
    const ft6a_channel_config_t *config, uint32_t timeout_ms);
int zlg_ecat_ft6a_write_channel_mode(zlg_ecat_master_t *master, uint8_t channel,
    uint8_t mode, uint32_t timeout_ms);

int zlg_ecat_master_pause_pdo(zlg_ecat_master_t *master);
int zlg_ecat_ft6a_save_eeprom(zlg_ecat_master_t *master, nl_eeprom_result_t *result);

int zlg_ecat_ft6a_zero_channel(zlg_ecat_master_t *master,
                               uint8_t channel, uint32_t timeout_ms);
void zlg_ecat_master_close(zlg_ecat_master_t *master);

#ifdef __cplusplus
}
#endif

#endif
