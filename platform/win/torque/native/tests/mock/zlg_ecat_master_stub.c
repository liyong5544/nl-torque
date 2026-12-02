#include <string.h>

#include "zlg_ecat_master.h"

void zlg_ecat_master_init(zlg_ecat_master_t *master)
{
    if (master != NULL) memset(master, 0, sizeof(*master));
}

int zlg_ecat_master_open(zlg_ecat_master_t *master,
                         const zlg_ecat_config_t *config)
{
    (void)master;
    (void)config;
    return ZLG_ECAT_ERR_UNAVAILABLE;
}

int zlg_ecat_master_poll(zlg_ecat_master_t *master, uint32_t timeout_ms)
{
    (void)master;
    (void)timeout_ms;
    return ZLG_ECAT_ERR_UNAVAILABLE;
}

int zlg_ecat_ft6a_read_channel_config(zlg_ecat_master_t *master,
                                      uint8_t channel,
                                      ft6a_channel_config_t *config,
                                      uint32_t timeout_ms)
{
    (void)master;
    (void)channel;
    (void)config;
    (void)timeout_ms;
    return ZLG_ECAT_ERR_UNAVAILABLE;
}

int zlg_ecat_ft6a_apply_channel_config(zlg_ecat_master_t *master,
                                       uint8_t channel,
                                       const ft6a_channel_config_t *config,
                                       uint32_t timeout_ms)
{
    (void)master;
    (void)channel;
    (void)config;
    (void)timeout_ms;
    return ZLG_ECAT_ERR_UNAVAILABLE;
}

int zlg_ecat_ft6a_zero_channel(zlg_ecat_master_t *master,
                               uint8_t channel, uint32_t timeout_ms)
{
    (void)master;
    (void)channel;
    (void)timeout_ms;
    return ZLG_ECAT_ERR_UNAVAILABLE;
}

void zlg_ecat_master_close(zlg_ecat_master_t *master)
{
    if (master != NULL) master->handle = NULL;
}

int zlg_ecat_master_diagnose(zlg_ecat_master_t *m, nl_ecat_diagnostics_t *d, int p) { (void)m; (void)d; (void)p; return ZLG_ECAT_ERR_UNAVAILABLE; }
int zlg_ecat_master_enter_op(zlg_ecat_master_t *m) { (void)m; return ZLG_ECAT_ERR_UNAVAILABLE; }
int zlg_ecat_master_request_preop(zlg_ecat_master_t *m) { (void)m; return ZLG_ECAT_ERR_UNAVAILABLE; }

int zlg_ecat_master_pause_pdo(zlg_ecat_master_t *m) { (void)m; return ZLG_ECAT_ERR_UNAVAILABLE; }
int zlg_ecat_ft6a_save_eeprom(zlg_ecat_master_t *m, nl_eeprom_result_t *r) { (void)m; (void)r; return ZLG_ECAT_ERR_UNAVAILABLE; }
int zlg_ecat_ft6a_restore_channel_config(zlg_ecat_master_t *m, uint8_t c, const ft6a_channel_config_t *v, uint32_t t) { return zlg_ecat_ft6a_apply_channel_config(m,c,v,t); }
int zlg_ecat_ft6a_write_channel_mode(zlg_ecat_master_t *m, uint8_t c, uint8_t v, uint32_t t)
{ (void)m; (void)c; (void)v; (void)t; return ZLG_ECAT_ERR_UNAVAILABLE; }
