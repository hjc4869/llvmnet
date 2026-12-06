#include <stdint.h>

int64_t vector_kernel(const int32_t *restrict, int32_t *restrict, int);
void vector_float(const float *restrict, float *restrict, int);
void vector_narrow(const uint16_t *restrict, uint8_t *restrict, int);

typedef int32_t v4i __attribute__((vector_size(16)));
typedef float v4f __attribute__((vector_size(16)));
v4i vector_make(int32_t);
v4i vector_zero(void);
v4f vector_scale(v4f, float);

__attribute__((noinline)) static v4i make_tail(int32_t first)
{
    __attribute__((musttail)) return vector_make(first);
}

int main(void)
{
    int32_t input[131], output[131];
    float floats[131], float_output[131];
    uint16_t wide[131];
    uint8_t narrow[131];
    for (int index = 0; index < 131; index++) {
        input[index] = index % 17 - 8;
        floats[index] = (float)index * 0.5f;
        wide[index] = (uint16_t)(index * 7);
    }
    v4i made = make_tail(5), zero = vector_zero();
    v4f scaled = vector_scale((v4f){ 1, 2, 3, 4 }, 0.5f);
    if (made[0] != 5 || made[3] != 8) return 5;
    if (zero[0] | zero[1] | zero[2] | zero[3]) return 6;
    if (scaled[1] != 1.0f || scaled[3] != 2.0f) return 7;
    int64_t actual = vector_kernel(input, output, 131);
    vector_float(floats, float_output, 131);
    vector_narrow(wide, narrow, 131);
    int64_t expected = 0;
    for (int index = 0; index < 131; index++) {
        int32_t value = (index % 17 - 8) * 3 + 9;
        if (value < 0) value = -value;
        if (output[index] != value) return 1;
        if (float_output[index] != (float)index - 3.0f) return 2;
        if (narrow[index] != (index * 7 > 255 ? 255 : index * 7)) return 3;
        expected += value;
    }
    return actual == expected ? 0 : 4;
}