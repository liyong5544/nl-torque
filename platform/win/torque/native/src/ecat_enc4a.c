#include "ecat_enc4a.h"

static uint32_t read_le_u32(const uint8_t *data)
{
    return (uint32_t)data[0]
         | ((uint32_t)data[1] << 8)
         | ((uint32_t)data[2] << 16)
         | ((uint32_t)data[3] << 24);
}

int enc4a_parse(const uint8_t *pdo, size_t length, uint64_t timestamp_ns,
                 enc4a_data_t *output)
{
    size_t i;

    if (pdo == NULL || output == NULL || length != ENC4A_INPUT_PDO_SIZE) {
        return -1;
    }

    output->timestamp_ns = timestamp_ns;
    for (i = 0; i < ENC4A_CHANNEL_COUNT; ++i) {
        const uint8_t *channel = pdo + i * 10u;
        enc4a_channel_data_t *value = &output->channel[i];

        value->warning = (uint8_t)((channel[0] >> 0) & 1u);
        value->error = (uint8_t)((channel[0] >> 1) & 1u);
        value->ready = (uint8_t)((channel[0] >> 2) & 1u);
        value->crc_error = (uint8_t)((channel[0] >> 3) & 1u);
        value->cycle_counter = channel[1];
        value->multiturn_position = read_le_u32(channel + 2);
        value->singleturn_position = read_le_u32(channel + 6);
    }

    return 0;
}
