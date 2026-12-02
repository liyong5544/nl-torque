#include "ecat_ft6a.h"

#include <string.h>

static uint32_t read_le_u32(const uint8_t *data)
{
    return (uint32_t)data[0]
         | ((uint32_t)data[1] << 8)
         | ((uint32_t)data[2] << 16)
         | ((uint32_t)data[3] << 24);
}

int ft6a_parse(const uint8_t *pdo, size_t length, uint64_t timestamp_ns,
                ft6a_data_t *output)
{
    size_t i;

    if (pdo == NULL || output == NULL || length != FT6A_INPUT_PDO_SIZE) {
        return -1;
    }

    output->timestamp_ns = timestamp_ns;
    for (i = 0; i < FT6A_CHANNEL_COUNT; ++i) {
        const uint8_t *channel = pdo + i * 6u;
        ft6a_channel_data_t *value = &output->channel[i];
        uint32_t bits = read_le_u32(channel + 2);

        value->ready = (uint8_t)(channel[0] & 1u);
        value->cycle_counter = channel[1];
        memcpy(&value->value, &bits, sizeof(value->value));
    }

    return 0;
}
