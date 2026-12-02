#include <assert.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include "ecat_enc4a.h"
#include "ecat_ft6a.h"
#include "sensor_connection.h"

static void write_le_u32(uint8_t *target, uint32_t value)
{
    target[0] = (uint8_t)value;
    target[1] = (uint8_t)(value >> 8);
    target[2] = (uint8_t)(value >> 16);
    target[3] = (uint8_t)(value >> 24);
}

static void test_enc4a(void)
{
    uint8_t pdo[ENC4A_INPUT_PDO_SIZE] = {0};
    enc4a_data_t data;
    size_t i;

    for (i = 0; i < ENC4A_CHANNEL_COUNT; ++i) {
        uint8_t *channel = pdo + i * 10u;
        channel[0] = (uint8_t)(i == 0 ? 0x0Du : 0x04u);
        channel[1] = (uint8_t)(10u + i);
        write_le_u32(channel + 2, 0x01020304u + (uint32_t)i);
        write_le_u32(channel + 6, 0xA0B0C0D0u + (uint32_t)i);
    }

    assert(enc4a_parse(pdo, sizeof(pdo), 123u, &data) == 0);
    assert(data.timestamp_ns == 123u);
    assert(data.channel[0].warning == 1u);
    assert(data.channel[0].error == 0u);
    assert(data.channel[0].ready == 1u);
    assert(data.channel[0].crc_error == 1u);
    assert(data.channel[2].cycle_counter == 12u);
    assert(data.channel[2].multiturn_position == 0x01020306u);
    assert(data.channel[3].singleturn_position == 0xA0B0C0D3u);
    assert(enc4a_parse(pdo, sizeof(pdo) - 1u, 0u, &data) == -1);
}

static void test_ft6a(void)
{
    static const float expected[FT6A_CHANNEL_COUNT] = {
        1.25f, -2.5f, 3.75f, -4.0f, 5.5f, -6.25f
    };
    uint8_t pdo[FT6A_INPUT_PDO_SIZE] = {0};
    ft6a_data_t data;
    size_t i;

    for (i = 0; i < FT6A_CHANNEL_COUNT; ++i) {
        uint8_t *channel = pdo + i * 6u;
        uint32_t bits;
        channel[0] = 1u;
        channel[1] = (uint8_t)(20u + i);
        memcpy(&bits, &expected[i], sizeof(bits));
        write_le_u32(channel + 2, bits);
    }

    assert(ft6a_parse(pdo, sizeof(pdo), 456u, &data) == 0);
    assert(data.timestamp_ns == 456u);
    for (i = 0; i < FT6A_CHANNEL_COUNT; ++i) {
        assert(data.channel[i].ready == 1u);
        assert(data.channel[i].cycle_counter == 20u + i);
        assert(data.channel[i].value == expected[i]);
    }
    assert(ft6a_parse(NULL, sizeof(pdo), 0u, &data) == -1);
}

static void test_connection_states(void)
{
    enc4a_channel_data_t enc = {0};
    ft6a_channel_data_t ft = {0};
    assert(enc4a_connection_state(0, 0, &enc) == SENSOR_DISCONNECTED);
    assert(enc4a_connection_state(1, 1, &enc) == SENSOR_WAITING);
    enc.ready = 1u;
    assert(enc4a_connection_state(1, 1, &enc) == SENSOR_READY);
    enc.warning = 1u;
    assert(enc4a_connection_state(1, 1, &enc) == SENSOR_WARNING);
    enc.error = 1u;
    assert(enc4a_connection_state(1, 1, &enc) == SENSOR_ERROR);
    assert(ft6a_connection_state(1, 1, &ft) == SENSOR_WAITING);
    ft.ready = 1u;
    assert(ft6a_connection_state(1, 1, &ft) == SENSOR_READY);
}

int main(void)
{
    test_enc4a();
    test_ft6a();
    test_connection_states();
    puts("parser tests passed");
    return 0;
}
