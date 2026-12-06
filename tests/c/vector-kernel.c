#include <stdint.h>

__attribute__((noinline)) int64_t vector_kernel(const int32_t *restrict input, int32_t *restrict output, int count)
{
    int64_t total = 0;
    for (int index = 0; index < count; index++) {
        int32_t value = input[index] * 3 + 9;
        output[index] = value < 0 ? -value : value;
        total += output[index];
    }
    return total;
}

__attribute__((noinline)) void vector_float(const float *restrict input, float *restrict output, int count)
{
    for (int index = 0; index < count; index++)
        output[index] = input[index] * 2.0f - 3.0f;
}

__attribute__((noinline)) void vector_narrow(const uint16_t *restrict input, uint8_t *restrict output, int count)
{
    for (int index = 0; index < count; index++)
        output[index] = (uint8_t)(input[index] > 255 ? 255 : input[index]);
}
/* Vector results across assemblies (BE-49, review 1.46): a library returns them as their CIL vector type, which a
 * program that references it calls, also without arguments and from a musttail call. */
typedef int32_t v4i __attribute__((vector_size(16)));
typedef float v4f __attribute__((vector_size(16)));

__attribute__((noinline)) v4i vector_make(int32_t first)
{
    v4i result = { first, first + 1, first + 2, first + 3 };
    return result;
}

__attribute__((noinline)) v4i vector_zero(void)
{
    v4i result = { 0, 0, 0, 0 };
    return result;
}

__attribute__((noinline)) v4f vector_scale(v4f value, float factor)
{
    return value * factor;
}
