#include <assert.h>
#include <stdint.h>
#include <string.h>

#include "zlg_ecat_master.h"
#include "nl_acquisition.h"
#include <math.h>
#include "pci_zecm.h"

static uint8_t eeprom[7][4];
static int eeprom_triggers, eeprom_reply_failure, eeprom_error, eeprom_test, eeprom_stall, eeprom_op_failure;
static int handle_token;
static int single_slave;
static int encoder_callbacks_before_single;
static uint8_t input_pi[ENC4A_INPUT_PDO_SIZE + FT6A_INPUT_PDO_SIZE];
static int enc4a_callback_count;
static int ft6a_callback_count;
static int close_count;
static int fail_next_open;
static int32_t queue_result;
static uint8_t sdo_data[FT6A_CHANNEL_COUNT][11][sizeof(float)];
static int sdo_download_count;
static int sdo_upload_count;
static int corrupt_next_sdo_upload;
static int auto_reset_clear_command;
static uint32_t expected_sdo_timeout_ms = 3000u;
static uint8_t master_state;
static int require_op_for_slave_info;
static int diagnostic_test;
static int fail_preop_request;
static uint16_t diagnostic_al_code;
static uint8_t slave_state = EcatStateO;
static int hold_master_preop;
static int bus_run_result;
static int bus_run_count;
static int state_read_result;
static int mock_events[512];
static int fail_download_at, fail_download_from, expect_clear_input;
static unsigned int mock_event_count;
static enc4a_data_t last_enc4a;
static ft6a_data_t last_ft6a;

enum {
    MOCK_BUS_RUN = 1,
    MOCK_REQUEST_PREOP,
    MOCK_SDO_DOWNLOAD,
    MOCK_SDO_UPLOAD,
    MOCK_PIN_MAP,
    MOCK_REQUEST_OP,
    MOCK_PI_ENABLE
};

static void record_event(int event)
{
    assert(mock_event_count < sizeof(mock_events) / sizeof(mock_events[0]));
    mock_events[mock_event_count++] = event;
}

static void write_le_u32(uint8_t *target, uint32_t value)
{
    target[0] = (uint8_t)value;
    target[1] = (uint8_t)(value >> 8);
    target[2] = (uint8_t)(value >> 16);
    target[3] = (uint8_t)(value >> 24);
}

static void write_float(uint8_t *target, float value)
{
    uint32_t bits;
    memcpy(&bits, &value, sizeof(bits));
    write_le_u32(target, bits);
}

static void on_enc4a(const enc4a_data_t *data, void *user_data)
{
    (void)user_data;
    last_enc4a = *data;
    ++enc4a_callback_count;
}

static void on_ft6a(const ft6a_data_t *data, void *user_data)
{
    (void)user_data;
    last_ft6a = *data;
    ++ft6a_callback_count;
}

static uint32_t sdo_data_size(uint8_t subindex)
{
    assert(subindex >= 1u && subindex <= 10u);
    return subindex <= 2u ? 1u : (uint32_t)sizeof(float);
}

static uint8_t sdo_channel(uint16_t index)
{
    assert(index >= 0x8000u && index <= 0x8050u);
    assert((index - 0x8000u) % 0x10u == 0u);
    return (uint8_t)((index - 0x8000u) / 0x10u);
}

int32_t EcatOpen(ECAT_HANDLE *handle, const char *board, uint32_t channel)
{
    assert(strcmp(board, "AL1") == 0);
    assert(channel == 0u);
    if (fail_next_open) {
        fail_next_open = 0;
        *handle = NULL;
        return -123;
    }
    *handle = &handle_token;
    return 0;
}

int32_t EcatClose(ECAT_HANDLE handle)
{
    assert(handle == &handle_token);
    ++close_count;
    return 0;
}

int32_t EcatBusRun(ECAT_HANDLE handle, const char *eni_path)
{
    assert(handle == &handle_token);
    assert(strcmp(eni_path, "test.xml") == 0);
    master_state = EcatStateI;
    record_event(MOCK_BUS_RUN);
    ++bus_run_count;
    return bus_run_result;
}

int32_t EcatBusStop(ECAT_HANDLE handle)
{
    assert(handle == &handle_token);
    return 0;
}

int32_t EcatGetEniInfo(ECAT_HANDLE handle, ECAT_ENI_INFO *info)
{
    assert(handle == &handle_token);
    memset(info, 0, sizeof(*info));
    info->u32MainCycle = 1000u;
    info->u32PIInputByteSize = sizeof(input_pi);
    return 0;
}

int32_t EcatGetSlaveCount(ECAT_HANDLE handle, uint16_t *count)
{
    assert(handle == &handle_token);
    *count = single_slave ? 1u : 2u;
    return 0;
}

int32_t EcatGetSlaveInfo(ECAT_HANDLE handle, uint16_t index,
                         ECAT_SLAVE_INFO *info)
{
    assert(handle == &handle_token);
    if (require_op_for_slave_info && master_state != EcatStateO) return 32794;
    assert(index < (single_slave ? 1u : 2u));
    memset(info, 0, sizeof(*info));
    info->u32Vendor = ZLG_ECAT_VENDOR_ID;
    info->u32ProductCode = !single_slave && index == 0u
        ? ENC4A_PRODUCT_CODE : FT6A_PRODUCT_CODE;
    return 0;
}

int32_t EcatSlavePIGetRange(ECAT_HANDLE handle, uint32_t area,
                            uint32_t index, uint32_t *offset,
                            uint32_t *length)
{
    assert(handle == &handle_token);
    assert(area == PI_AREA_LOCAL_INPUT);
    assert(index < (single_slave ? 1u : 2u));
    *offset = single_slave || index == 0u ? 0u : ENC4A_INPUT_PDO_SIZE;
    *length = !single_slave && index == 0u ? ENC4A_INPUT_PDO_SIZE : FT6A_INPUT_PDO_SIZE;
    return 0;
}

int32_t EcatPINMap(ECAT_HANDLE handle, uint32_t area, void **data)
{
    assert(handle == &handle_token);
    assert(area == PI_AREA_LOCAL_INPUT);
    record_event(MOCK_PIN_MAP);
    *data = input_pi;
    return 0;
}

int32_t EcatRequestMasterState(ECAT_HANDLE handle, uint8_t state)
{
    assert(handle == &handle_token);
    assert(state == EcatStateP || state == EcatStateO);
    record_event(state == EcatStateP ? MOCK_REQUEST_PREOP : MOCK_REQUEST_OP);
    if (state == EcatStateP && fail_preop_request) return 32794;
    if (state == EcatStateO && eeprom_op_failure) return 32794;
    master_state = hold_master_preop ? EcatStateP : state;
    return 0;
}

int32_t EcatGetMasterState(ECAT_HANDLE handle, uint8_t *state)
{
    assert(handle == &handle_token);
    *state = master_state;
    return state_read_result;
}

int32_t EcatGetSlaveState(ECAT_HANDLE handle, uint16_t index, uint8_t *state)
{
    assert(handle == &handle_token);
    assert(index < (single_slave ? 1u : 2u));
    *state = diagnostic_test ? master_state : (single_slave || index == 1u) ? slave_state : EcatStateO;
    return state_read_result;
}

int32_t EcatGetSlaveALStatusCode(ECAT_HANDLE handle, uint16_t index, uint16_t *code)
{
    assert(handle == &handle_token && index < (single_slave ? 1u : 2u));
    *code = (single_slave || index == 1u) ? diagnostic_al_code : 0u;
    return state_read_result;
}

int32_t EcatPIEnable(ECAT_HANDLE handle)
{
    assert(handle == &handle_token);
    assert(master_state == EcatStateO);
    record_event(MOCK_PI_ENABLE);
    return 0;
}

int32_t EcatPIDisable(ECAT_HANDLE handle)
{
    assert(handle == &handle_token);
    return 0;
}

int32_t EcatPIInputQueuePop(ECAT_HANDLE handle, bool clear_remain,
                            uint32_t timeout_ms)
{
    assert(handle == &handle_token);
    assert(clear_remain == (expect_clear_input != 0));
    expect_clear_input = 0;
    assert(timeout_ms == 100u);
    return queue_result;
}

int32_t EcatCoeSDODownload(ECAT_HANDLE handle, uint16_t slave_id,
                           uint16_t index, uint8_t subindex,
                           uint32_t data_length, const void *data,
                           uint32_t timeout_ms)
{
    if (index == 0xF008u) {
        assert(master_state == EcatStateP);
        assert(subindex == 1u || subindex == 3u || subindex == 4u);
        assert(data_length == (subindex == 1u ? 4u : 1u));
        assert(timeout_ms == 1000u);
        memcpy(eeprom[subindex], data, data_length);
        if (subindex == 4u && *(const uint8_t *)data == 1u) {
            uint16_t count;
            uint32_t password;
            memcpy(&password, eeprom[1], 4u); assert(password == 0x12345678u);
            assert(eeprom[3][0] == 0u);
            ++eeprom_triggers;
            if (eeprom_error) eeprom[5][0] = 1u;
            else if (!eeprom_stall) { memcpy(&count, eeprom[2], 2u); ++count; memcpy(eeprom[2], &count, 2u); }
            if (eeprom_reply_failure) return 32794;
        }
        return 0;
    }
    uint8_t channel = sdo_channel(index);
    assert(handle == &handle_token);
    assert(slave_id == (single_slave ? 0u : 1u));
    assert(data != NULL);
    assert(data_length == sdo_data_size(subindex));
    assert(timeout_ms == expected_sdo_timeout_ms || (eeprom_test && (timeout_ms == 200u || timeout_ms == 1000u)));
    assert(master_state == EcatStateP || master_state == EcatStateO);
    record_event(MOCK_SDO_DOWNLOAD);
    ++sdo_download_count;
    if (fail_download_from && sdo_download_count >= fail_download_from) return 32794;
    memcpy(sdo_data[channel][subindex], data, data_length);
    if (auto_reset_clear_command && subindex == 2u &&
        *(const uint8_t *)data == 1u) {
        sdo_data[channel][subindex][0] = 0u;
    }
    /* The failing response can arrive after the device accepted the data. */
    return sdo_download_count == fail_download_at ? 32794 : 0;
}

int32_t EcatCoeSDOUpload(ECAT_HANDLE handle, uint16_t slave_id,
                         uint16_t index, uint8_t subindex,
                         uint32_t *data_length, void *data,
                         uint32_t timeout_ms)
{
    if (index == 0xF008u) {
        uint32_t size = subindex == 2u ? 2u : subindex == 1u ? 4u : 1u;
        assert(subindex <= 6u && *data_length >= size && master_state == EcatStateP);
        assert(timeout_ms == 1000u);
        memcpy(data, eeprom[subindex], size); *data_length = size;
        return 0;
    }
    uint8_t channel = sdo_channel(index);
    uint32_t size = sdo_data_size(subindex);
    assert(handle == &handle_token);
    assert(slave_id == (single_slave ? 0u : 1u));
    assert(data_length != NULL && *data_length >= size);
    assert(data != NULL);
    assert(timeout_ms == expected_sdo_timeout_ms || (eeprom_test && (timeout_ms == 200u || timeout_ms == 1000u)));
    assert(master_state == EcatStateP || master_state == EcatStateO);
    record_event(MOCK_SDO_UPLOAD);
    memcpy(data, sdo_data[channel][subindex], size);
    *data_length = size;
    if (corrupt_next_sdo_upload) {
        if (size == sizeof(float)) {
            float value;
            memcpy(&value, data, sizeof(value));
            value += 1.0f;
            memcpy(data, &value, sizeof(value));
        } else {
            ((uint8_t *)data)[0] ^= 1u;
        }
        corrupt_next_sdo_upload = 0;
    }
    ++sdo_upload_count;
    return 0;
}

int main(void)
{
    zlg_ecat_master_t master;
    zlg_ecat_config_t config;
    ft6a_channel_config_t ft6a_config;
    ft6a_channel_config_t requested;
    uint8_t *ft6a_pdo = input_pi + ENC4A_INPUT_PDO_SIZE;
    unsigned int i;

    memset(&config, 0, sizeof(config));
    memset(input_pi, 0, sizeof(input_pi));
    input_pi[0] = 0x04u;
    input_pi[1] = 1u;
    write_le_u32(input_pi + 2, 123u);
    ft6a_pdo[0] = 1u;
    ft6a_pdo[1] = 2u;
    write_float(ft6a_pdo + 2, 3.5f);

    config.board_alias = 1u;
    config.eni_path = "test.xml";
    config.enc4a_slave_index = 0u;
    config.ft6a_slave_index = 1u;
    config.enc4a_callback = on_enc4a;
    config.ft6a_callback = on_ft6a;
    config.ft6a_startup_config_mask = (uint8_t)(1u << 5u);
    config.ft6a_startup_config[5].mode = FT6A_DECOUPLING_STRUCTURAL;
    config.ft6a_startup_config[5].sensitivity = 2.0f;
    config.ft6a_startup_config[5].range = 100.0f;

    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_OK);
    assert(master.main_cycle_us == 1000u);
    assert(mock_event_count == 12u);
    assert(mock_events[0] == MOCK_BUS_RUN);
    assert(mock_events[1] == MOCK_REQUEST_PREOP);
    assert(mock_events[2] == MOCK_SDO_UPLOAD); /* Do not replace matrix mode. */
    assert(mock_events[3] == MOCK_SDO_DOWNLOAD);
    assert(mock_events[4] == MOCK_SDO_UPLOAD);
    assert(mock_events[5] == MOCK_SDO_DOWNLOAD);
    assert(mock_events[6] == MOCK_SDO_UPLOAD);
    assert(mock_events[7] == MOCK_SDO_DOWNLOAD);
    assert(mock_events[8] == MOCK_SDO_UPLOAD);
    assert(mock_events[9] == MOCK_PIN_MAP);
    assert(mock_events[10] == MOCK_REQUEST_OP);
    assert(mock_events[11] == MOCK_PI_ENABLE);
    assert(sdo_download_count == 3);
    assert(sdo_upload_count == 4);
    expected_sdo_timeout_ms = 500u;
#ifdef _WIN32
    {
        zlg_ecat_master_t duplicate;
        assert(zlg_ecat_master_open(&duplicate, &config) ==
               ZLG_ECAT_ERR_BUSY);
    }
#endif

    sdo_data[5][1][0] = FT6A_DECOUPLING_STRUCTURAL;
    write_float(sdo_data[5][3], 2.0f);
    for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
        write_float(sdo_data[5][4u + i], (float)i);
    }
    write_float(sdo_data[5][10], 100.0f);
    assert(zlg_ecat_ft6a_read_channel_config(&master, 5u, &ft6a_config,
                                              500u) == ZLG_ECAT_OK);
    assert(ft6a_config.mode == FT6A_DECOUPLING_STRUCTURAL);
    assert(ft6a_config.sensitivity == 2.0f);
    assert(ft6a_config.matrix[5] == 5.0f);
    assert(ft6a_config.range == 100.0f);
    assert(sdo_upload_count == 13);

    memset(&requested, 0, sizeof(requested));
    requested.mode = FT6A_DECOUPLING_STRUCTURAL;
    requested.sensitivity = 2.5f;
    requested.range = 120.0f;
    assert(zlg_ecat_ft6a_apply_channel_config(&master, 5u, &requested,
                                               500u) == ZLG_ECAT_OK);
    assert(sdo_download_count == 6);
    assert(sdo_upload_count == 16);

    requested.mode = FT6A_DECOUPLING_MATRIX;
    requested.range = 80.0f;
    for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
        requested.matrix[i] = 10.0f + (float)i;
    }
    assert(zlg_ecat_ft6a_apply_channel_config(&master, 5u, &requested,
                                               500u) == ZLG_ECAT_OK);
    assert(sdo_download_count == 14);
    assert(sdo_upload_count == 24);
    assert(zlg_ecat_ft6a_read_channel_config(&master, 5u, &ft6a_config,
                                              500u) == ZLG_ECAT_OK);
    assert(ft6a_config.mode == FT6A_DECOUPLING_MATRIX);
    assert(ft6a_config.matrix[0] == 10.0f);
    assert(ft6a_config.matrix[5] == 15.0f);
    assert(ft6a_config.range == 80.0f);

    auto_reset_clear_command = 1;
    assert(zlg_ecat_ft6a_zero_channel(&master, 5u, 500u) == ZLG_ECAT_OK);
    assert(sdo_data[5][2][0] == 0u);
    assert(sdo_download_count == 16);

    requested.mode = FT6A_DECOUPLING_STRUCTURAL;
    requested.sensitivity = 2.0f;
    requested.range = 100.0f;
    corrupt_next_sdo_upload = 1;
    assert(zlg_ecat_ft6a_apply_channel_config(&master, 5u, &requested,
                                               500u) ==
           ZLG_ECAT_ERR_VERIFY);
    requested.range = 0.0f;
    assert(zlg_ecat_ft6a_apply_channel_config(&master, 5u, &requested,
                                               500u) ==
           ZLG_ECAT_ERR_ARGUMENT);
    assert(zlg_ecat_ft6a_read_channel_config(&master, FT6A_CHANNEL_COUNT,
                                              &ft6a_config, 500u) ==
           ZLG_ECAT_ERR_ARGUMENT);

    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_OK);
    assert(enc4a_callback_count == 1);
    assert(ft6a_callback_count == 1);
    assert(last_enc4a.timestamp_ns != 0u);
    assert(last_enc4a.channel[0].multiturn_position == 123u);
    assert(last_ft6a.channel[FT6A_FX].value == 3.5f);

    queue_result = ECAT_S_TIMEOUT;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_OK);
    assert(enc4a_callback_count == 1);
    assert(ft6a_callback_count == 1);
    queue_result = 0;

    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_OK);
    assert(enc4a_callback_count == 2);
    assert(ft6a_callback_count == 2);

    ft6a_pdo[1] = 3u;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_OK);
    assert(enc4a_callback_count == 3);
    assert(ft6a_callback_count == 3);

    zlg_ecat_master_close(&master);
    assert(close_count == 1);

    mock_event_count = 0u;
    sdo_data[5][1][0] = FT6A_DECOUPLING_STRUCTURAL;
    corrupt_next_sdo_upload = 1;
    expected_sdo_timeout_ms = 3000u;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_ERR_SENSOR_MODE);
    assert(mock_event_count == 3u);
    assert(mock_events[0] == MOCK_BUS_RUN);
    assert(mock_events[1] == MOCK_REQUEST_PREOP);
    assert(mock_events[2] == MOCK_SDO_UPLOAD);
    assert(master.handle == NULL);
    assert(close_count == 2);

    fail_next_open = 1;
    assert(zlg_ecat_master_open(&master, &config) ==
           ZLG_ECAT_ERR_VENDOR_API);
    assert(master.handle == NULL);
    assert(master.last_vendor_error == -123);
#ifdef _WIN32
    assert(master.ownership_mutex == NULL);
#endif
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_OK);
    zlg_ecat_master_close(&master);
    assert(close_count == 3);

    config.ft6a_startup_config_mask = 0;
    require_op_for_slave_info = 1;
    config.op_timeout_ms = 1;
    mock_event_count = 0;
    bus_run_result = 32773;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_ERR_VENDOR_API);
    assert(master.handle == NULL && master.last_vendor_error == 32773);
    bus_run_result = 0;
    hold_master_preop = 1;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_ERR_OP_TIMEOUT);
    assert(master.handle == NULL && !master.pi_enabled);
    hold_master_preop = 0;
    slave_state = EcatStateP;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_ERR_OP_TIMEOUT);
    assert(master.handle == NULL && !master.pi_enabled);
    slave_state = EcatStateO | EcatStateErrorFlag;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_ERR_OP_TIMEOUT);
    slave_state = EcatStateO;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_OK);
    master_state = EcatStateP;
    master.last_state_check_ns = 0;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_ERR_NOT_OP);
    master_state = EcatStateO;
    slave_state = EcatStateP;
    master.last_state_check_ns = 0;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_ERR_NOT_OP);
    slave_state = EcatStateO;
    state_read_result = 80014;
    master.last_state_check_ns = 0;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_ERR_VENDOR_API);
    assert(master.last_vendor_error == 80014);
    state_read_result = 0;
    queue_result = ECAT_S_TIMEOUT;
    master.last_pdo_ns = 1;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_ERR_DATA_TIMEOUT);
    zlg_ecat_master_close(&master);
    /* Recovery must reload ENI and run the entire state sequence again. */
    i = (unsigned)bus_run_count;
    assert(zlg_ecat_master_open(&master, &config) == ZLG_ECAT_OK);
    assert(bus_run_count == (int)i + 1);
    queue_result = 0;
    assert(zlg_ecat_master_poll(&master, 100u) == ZLG_ECAT_OK);
    zlg_ecat_master_close(&master);
    single_slave = 1;
    encoder_callbacks_before_single = enc4a_callback_count;
    memmove(input_pi, ft6a_pdo, FT6A_INPUT_PDO_SIZE);
    /* Exercise the actual DLL adapter, SDO serialization and rollback together. */
    {
        nl_acquisition_t *context = nl_acquisition_create();
        nl_ft6a_config_result_t write;
        int count;
        mock_event_count = 0;
        expected_sdo_timeout_ms = 1000u;
        assert(sizeof(write) == 40u);
        assert(nl_acquisition_configure_ft6a(context, 0, 2, 100, &write) == ZLG_ECAT_ERR_NOT_OP);
        assert(nl_acquisition_open(context, 1, 0, "test.xml") == ZLG_ECAT_OK);
        for (i = 0; i < FT6A_CHANNEL_COUNT; ++i) {
            sdo_data[i][1][0] = FT6A_DECOUPLING_STRUCTURAL;
            sdo_data[i][2][0] = 42; /* Configuration must never issue zero-clear. */
            write_float(sdo_data[i][3], 1.0f);
            write_float(sdo_data[i][10], 10.0f);
        }
        for (i = 0; i < FT6A_CHANNEL_COUNT; ++i) {
            mock_event_count = 0;
            count = sdo_download_count;
            assert(nl_acquisition_read_ft6a(context, i, &write) == 0);
            assert(write.readback_valid && write.sensitivity == 1.0f && write.range == 10.0f);
            assert(!write.write_attempted && sdo_download_count == count);
            assert(nl_acquisition_configure_ft6a(context, i, 1.607f, 123.45f, &write) == 0);
            assert(write.changed && write.readback_valid && write.write_attempted);
            assert(write.sensitivity == 1.607f && write.range == 123.45f);
            assert(write.previous_sensitivity == 1.0f && write.previous_range == 10.0f);
            assert(sdo_data[i][2][0] == 42);
            expect_clear_input = 1;
            assert(nl_acquisition_poll(context, 100) == 0);
        }
        count = sdo_download_count;
        assert(nl_acquisition_configure_ft6a(context, 6, 2, 100, &write) == ZLG_ECAT_ERR_ARGUMENT);
        assert(nl_acquisition_configure_ft6a(context, 0, NAN, 100, &write) == ZLG_ECAT_ERR_ARGUMENT);
        assert(nl_acquisition_configure_ft6a(context, 0, 2, INFINITY, &write) == ZLG_ECAT_ERR_ARGUMENT);
        assert(nl_acquisition_configure_ft6a(context, 0, 0, 100, &write) == ZLG_ECAT_ERR_ARGUMENT);
        sdo_data[0][1][0] = FT6A_DECOUPLING_MATRIX;
        assert(nl_acquisition_read_ft6a(context, 0, &write) == ZLG_ECAT_ERR_SENSOR_MODE);
        assert(!write.readback_valid && sdo_download_count == count);
        mock_event_count = 0;
        fail_download_at = sdo_download_count + 2;
        assert(nl_acquisition_configure_ft6a(context, 0, 2, 100, &write) == ZLG_ECAT_ERR_VENDOR_API);
        assert(write.rollback_status == 0 && sdo_data[0][1][0] == FT6A_DECOUPLING_MATRIX);
        assert(write.sensitivity == 1.607f && write.range == 123.45f);
        mock_event_count = 0;
        assert(nl_acquisition_configure_ft6a(context, 0, 1.607f, 123.45f, &write) == 0);
        assert(write.write_attempted && write.changed && sdo_data[0][1][0] == FT6A_DECOUPLING_STRUCTURAL);
        sdo_data[0][1][0] = FT6A_DECOUPLING_STRUCTURAL;
        mock_event_count = 0;
        fail_download_at = sdo_download_count + 2;
        assert(nl_acquisition_configure_ft6a(context, 0, 2, 100, &write) == ZLG_ECAT_ERR_VENDOR_API);
        assert(write.vendor_error == 32794 && write.rollback_status == 0);
        assert(write.readback_valid && write.sensitivity == 1.607f && write.range == 123.45f);
        mock_event_count = 0;
        fail_download_at = sdo_download_count + 2;
        fail_download_from = fail_download_at + 1;
        assert(nl_acquisition_configure_ft6a(context, 0, 3, 200, &write) == ZLG_ECAT_ERR_VENDOR_API);
        assert(write.rollback_status != 0 && write.rollback_vendor_error == 32794);
        assert(write.readback_valid && write.sensitivity == 3 && write.range == 200);
        fail_download_at = fail_download_from = 0;
        nl_acquisition_destroy(context);
    }
    /* Startup adapter restores only saved channels on every initialization. */
    {
        nl_acquisition_t *context = nl_acquisition_create();
        nl_acquisition_snapshot_t snapshot;
        float sensitivity[6] = {1.2f, NAN, NAN, NAN, NAN, 2.5f};
        float range[6] = {50.0f, NAN, NAN, NAN, NAN, 200.0f};
        uint8_t untouched[sizeof(sdo_data[1])];
        int count = sdo_download_count;
        memcpy(untouched, sdo_data[1], sizeof(untouched));
        require_op_for_slave_info = 0;
        expected_sdo_timeout_ms = 3000u;
        for (i = 0; i < 2; ++i) {
            mock_event_count = 0;
            /* Simulate power loss between opens. */
            write_float(sdo_data[0][3], 1.0f);
            assert(nl_acquisition_open_configured(context, 1, 0, "test.xml",
                33u, sensitivity, range) == ZLG_ECAT_OK);
            assert(sdo_download_count == count + 3 * 2 * (int)(i + 1));
            assert(memcmp(sdo_data[0][3], sensitivity, sizeof(float)) == 0);
            assert(memcmp(sdo_data[5][10], range + 5, sizeof(float)) == 0);
            assert(memcmp(untouched, sdo_data[1], sizeof(untouched)) == 0);
            assert(sdo_data[0][2][0] == 42 && sdo_data[5][2][0] == 42);
            assert(mock_events[1] == MOCK_REQUEST_PREOP);
            assert(mock_events[mock_event_count - 1] == MOCK_PI_ENABLE);
            nl_acquisition_close(context);
        }
        count = sdo_download_count;
        assert(nl_acquisition_open_configured(context, 1, 0, "test.xml",
            64u, sensitivity, range) == ZLG_ECAT_ERR_ARGUMENT);
        assert(nl_acquisition_open_configured(context, 1, 0, "test.xml",
            2u, sensitivity, range) == ZLG_ECAT_ERR_ARGUMENT);
        assert(nl_acquisition_open_configured(context, 1, 0, "test.xml",
            1u, NULL, range) == ZLG_ECAT_ERR_ARGUMENT);
        assert(sdo_download_count == count);
        mock_event_count = 0;
        fail_download_at = count + 1;
        assert(nl_acquisition_open_configured(context, 1, 0, "test.xml",
            33u, sensitivity, range) == ZLG_ECAT_ERR_VENDOR_API);
        assert(nl_acquisition_get_snapshot(context, &snapshot) == 0);
        assert(snapshot.state == NL_ACQUISITION_ERROR && snapshot.ft6a_ready_mask == 0);
        assert(snapshot.vendor_error == 32794 && master_state == EcatStateP);
        fail_download_at = 0;
        nl_acquisition_destroy(context);
    }
    /* The new path stays in Pre-OP, reads parameters and AL codes, and never downloads SDOs. */
    {
        nl_acquisition_t *context = nl_acquisition_create();
        nl_acquisition_snapshot_t snap;
        nl_ecat_diagnostics_t d;
        int downloads = sdo_download_count;
        diagnostic_test = 1; state_read_result = 0; hold_master_preop = 0;
        expected_sdo_timeout_ms = 200u; mock_event_count = 0;
        for (i = 0; i < 6; ++i) { sdo_data[i][1][0] = 0; write_float(sdo_data[i][3], 2.0f); write_float(sdo_data[i][10], 100.0f); }
        assert(sizeof(nl_ecat_diagnostics_t) == 160u);
        fail_preop_request = 1; master_state = 1u;
        assert(nl_acquisition_prepare(context, 1u, 0u, "test.xml") != 0);
        assert(nl_acquisition_get_snapshot(context, &snap) == 0 && snap.state == NL_ACQUISITION_DIAGNOSTIC);
        assert(nl_acquisition_get_diagnostics(context, &d) == 0 && d.master_state == 1u && d.channels[0].result != 0);
        assert(sdo_download_count == downloads);
        fail_preop_request = 0; mock_event_count = 0;
        assert(nl_acquisition_prepare(context, 1u, 0u, "test.xml") == 0);
        assert(master_state == EcatStateP);
        assert(nl_acquisition_get_snapshot(context, &snap) == 0 && snap.state == NL_ACQUISITION_DIAGNOSTIC && snap.ft6a_sample_count == 0);
        assert(nl_acquisition_get_diagnostics(context, &d) == 0 && d.master_state == EcatStateP);
        assert(d.slaves[0].state_result == ZLG_ECAT_ERR_UNAVAILABLE);
        assert(d.channels[0].result == 0 && d.channels[0].sensitivity == 2.0f);
        assert(sdo_download_count == downloads);
        diagnostic_al_code = 0x1Cu; mock_event_count = 0;
        assert(nl_acquisition_get_diagnostics(context, &d) == 0 && d.slaves[1].al_code == 0x1Cu);
        assert(d.channels[0].result != 0);
        assert(nl_acquisition_enter_op(context) != 0 && master_state == EcatStateP);
        assert(sdo_download_count == downloads);
        diagnostic_al_code = 0u; mock_event_count = 0;
        /* Matrix-mode cards can stream without rewriting the saved mode or matrix. */
        for (i = 0; i < 6; ++i) sdo_data[i][1][0] = FT6A_DECOUPLING_MATRIX;
        assert(nl_acquisition_get_diagnostics(context, &d) == 0 && d.channels[0].mode == FT6A_DECOUPLING_MATRIX);
        assert(nl_acquisition_enter_op(context) == 0 && master_state == EcatStateO);
        assert(nl_acquisition_get_snapshot(context, &snap) == 0 && snap.state == NL_ACQUISITION_RUNNING);
        assert(nl_acquisition_poll(context, 100u) == 0);
        assert(nl_acquisition_get_snapshot(context, &snap) == 0 && snap.ft6a_sample_count == 1u);
        assert(snap.enc4a_ready_mask == 0u && snap.fx == 3.5);
        assert(enc4a_callback_count == encoder_callbacks_before_single);
        assert(sdo_download_count == downloads);
        nl_acquisition_destroy(context);
        diagnostic_test = 0;
    }
    /* Matrix calibration reads remain read-only; explicit saves select structural mode. */
    {
        nl_acquisition_t *context = nl_acquisition_create();
        nl_ft6a_calibration_input_t input;
        nl_ft6a_config_result_t scalar;
        int downloads = sdo_download_count;
        expected_sdo_timeout_ms = 1000u; mock_event_count = 0;
        assert(sizeof(input) == 40u);
        assert(nl_acquisition_open(context, 1u, 0u, "test.xml") == 0);
        assert(nl_acquisition_read_calibration_input(context, 0u, &input) == 0);
        assert(input.mode == FT6A_DECOUPLING_MATRIX && input.range == 100.0f);
        {
            nl_acquisition_snapshot_t snapshot;
            assert(nl_acquisition_poll(context, 100u) == 0);
            input_pi[1] = (uint8_t)(input_pi[1] + 2u);
            assert(nl_acquisition_poll(context, 100u) == 0);
            assert(nl_acquisition_get_snapshot(context, &snapshot) == 0);
            assert(snapshot.ft6a_sample_count == 2u && snapshot.ft6a_dropped_samples == 0u);
        }
        assert(nl_acquisition_read_ft6a(context, 0u, &scalar) == ZLG_ECAT_ERR_SENSOR_MODE);
        assert(sdo_download_count == downloads);
        mock_event_count = 0;
        assert(nl_acquisition_configure_ft6a(context, 0u, 1.0f, 10.0f, &scalar) == 0);
        assert(scalar.changed && scalar.readback_valid && sdo_data[0][1][0] == FT6A_DECOUPLING_STRUCTURAL);
        assert(sdo_download_count == downloads + 3); /* sensitivity, range, mode only */
        nl_acquisition_destroy(context);
    }
    /* Unconfigured startup channels write only the mode in PREOP. */
    {
        nl_acquisition_t *context = nl_acquisition_create();
        uint8_t previous[11][sizeof(float)];
        int downloads = sdo_download_count;
        expected_sdo_timeout_ms = 1000u; diagnostic_test = 1; mock_event_count = 0;
        sdo_data[1][1][0] = FT6A_DECOUPLING_MATRIX;
        write_float(sdo_data[1][3], 2.0f);
        write_float(sdo_data[1][10], 120.0f);
        memcpy(previous, sdo_data[1], sizeof(previous));
        assert(nl_acquisition_prepare(context, 1u, 0u, "test.xml") == 0);
        fail_download_at = downloads + 1;
        assert(nl_acquisition_set_ft6a_structural(context, 1u) == ZLG_ECAT_ERR_VENDOR_API);
        assert(sdo_download_count == downloads + 2);
        assert(memcmp(previous, sdo_data[1], sizeof(previous)) == 0);
        fail_download_at = 0; mock_event_count = 0;
        assert(nl_acquisition_set_ft6a_structural(context, 1u) == 0);
        previous[1][0] = FT6A_DECOUPLING_STRUCTURAL;
        assert(memcmp(previous, sdo_data[1], sizeof(previous)) == 0);
        assert(sdo_download_count == downloads + 3);
        assert(nl_acquisition_set_ft6a_structural(context, 1u) == 0);
        assert(sdo_download_count == downloads + 3);
        expected_sdo_timeout_ms = 200u;
        assert(nl_acquisition_enter_op(context) == 0);
        assert(nl_acquisition_set_ft6a_structural(context, 1u) == ZLG_ECAT_ERR_NOT_OP);
        assert(sdo_download_count == downloads + 3);
        nl_acquisition_destroy(context);
        diagnostic_test = 0;
    }
    /* Explicit EEPROM transaction: PREOP, one save edge, counter/errors, OP restore. */
    {
        nl_acquisition_t *context = nl_acquisition_create();
        nl_eeprom_result_t result;
        nl_acquisition_snapshot_t snapshot;
        int triggers;
        assert(sizeof(result) == 36u);
        assert(nl_acquisition_save_eeprom(NULL, &result) == ZLG_ECAT_ERR_NOT_OP);
        expected_sdo_timeout_ms = 1000u; diagnostic_test = 1; eeprom_test = 1; mock_event_count = 0;
        memset(eeprom, 0, sizeof(eeprom)); eeprom[3][0] = 1u;
        assert(nl_acquisition_open(context, 1u, 0u, "test.xml") == 0);
        triggers = eeprom_triggers; mock_event_count = 0;
        assert(nl_acquisition_save_eeprom(context, &result) == 0);
        assert(result.saved && result.attempted && result.counter_before == 0u && result.counter_after == 1u);
        assert(result.resume_status == 0 && eeprom_triggers == triggers + 1);
        assert(eeprom[3][0] == 0u && eeprom[4][0] == 0u && eeprom[1][0] == 0u);
        assert(nl_acquisition_get_snapshot(context, &snapshot) == 0 && snapshot.state == 1);
        assert(snapshot.timestamp_ns == 0u && snapshot.ft6a_ready_mask == 0u);
        /* A lost trigger reply is unknown, even if the mock already persisted it. */
        eeprom_reply_failure = 1; mock_event_count = 0;
        assert(nl_acquisition_save_eeprom(context, &result) == ZLG_ECAT_ERR_VENDOR_API);
        assert(result.attempted && !result.saved && eeprom_triggers == triggers + 2);
        assert(nl_acquisition_get_snapshot(context, &snapshot) == 0 && snapshot.state == 3);
        /* A pending save request must not be re-triggered. */
        eeprom_reply_failure = 0; mock_event_count = 0;
        assert(nl_acquisition_save_eeprom(context, &result) == ZLG_ECAT_ERR_BUSY);
        assert(!result.attempted && eeprom_triggers == triggers + 2);
        eeprom[4][0] = 0; eeprom_error = 1; mock_event_count = 0;
        assert(nl_acquisition_save_eeprom(context, &result) == ZLG_ECAT_ERR_VERIFY);
        assert(result.attempted && !result.saved && result.save_error == 1);
        eeprom_error = 0; eeprom[4][0] = eeprom[5][0] = 0; eeprom[6][0] = 1; mock_event_count = 0;
        assert(nl_acquisition_save_eeprom(context, &result) == ZLG_ECAT_ERR_VERIFY);
        assert(!result.attempted && result.initialization_error == 1);
        eeprom[6][0] = 0; fail_preop_request = 1; mock_event_count = 0;
        triggers = eeprom_triggers;
        assert(nl_acquisition_save_eeprom(context, &result) == ZLG_ECAT_ERR_VENDOR_API);
        assert(!result.attempted && eeprom_triggers == triggers);
        fail_preop_request = 0;
        assert(nl_acquisition_enter_op(context) == 0);
        eeprom_op_failure = 1; mock_event_count = 0;
        assert(nl_acquisition_save_eeprom(context, &result) == 0);
        assert(result.saved && result.resume_status != 0);
        eeprom_op_failure = 0;
        eeprom_stall = 1; mock_event_count = 0;
        triggers = eeprom_triggers;
        assert(nl_acquisition_save_eeprom(context, &result) == ZLG_ECAT_ERR_VERIFY);
        assert(result.attempted && !result.saved && eeprom_triggers == triggers + 1);
        eeprom_stall = 0;
        nl_acquisition_destroy(context);
        diagnostic_test = 0;
    }
    return 0;
}
