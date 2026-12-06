/* Vectors and over-aligned aggregates through variadic calls (BE-49, review 1.38 and 1.39): x86-64 passes a 16-byte
 * vector of any lane type in one 16-byte floating-point slot of the register save area, an 8-byte one in one
 * eightbyte, and a 32-byte vector or an over-aligned aggregate in memory, where va_arg rounds the overflow area's
 * pointer itself up to the type's alignment. The calls run at several stack depths, so that the area's address takes
 * different alignments. The program prints the same natively and in both modes. */
#include <stdarg.h>
#include <stdio.h>

typedef int v4i __attribute__((vector_size(16)));
typedef float v4f __attribute__((vector_size(16)));
typedef double v2d __attribute__((vector_size(16)));
typedef long long v2l __attribute__((vector_size(16)));
typedef unsigned char v16b __attribute__((vector_size(16)));
typedef float v2f __attribute__((vector_size(8)));
typedef float v8f __attribute__((vector_size(32)));
struct wide { char text[60]; int tail; } __attribute__((aligned(64)));
struct pair { double first, second; } __attribute__((aligned(32)));

static void show(v4f fixed, int count, ...)
{
    va_list arguments;
    va_start(arguments, count);
    printf("fixed(%g,%g,%g,%g):", fixed[0], fixed[1], fixed[2], fixed[3]);
    for (int index = 0; index < count; index++) {
        int kind = va_arg(arguments, int);
        switch (kind) {
        case 0: { v4i value = va_arg(arguments, v4i); printf(" v4i(%d,%d,%d,%d)", value[0], value[1], value[2], value[3]); break; }
        case 1: { v4f value = va_arg(arguments, v4f); printf(" v4f(%g,%g,%g,%g)", value[0], value[1], value[2], value[3]); break; }
        case 2: { v2d value = va_arg(arguments, v2d); printf(" v2d(%g,%g)", value[0], value[1]); break; }
        case 3: { v2l value = va_arg(arguments, v2l); printf(" v2l(%lld,%lld)", value[0], value[1]); break; }
        case 4: { v16b value = va_arg(arguments, v16b); printf(" v16b(%d,%d,%d)", value[0], value[7], value[15]); break; }
        case 5: { v2f value = va_arg(arguments, v2f); printf(" v2f(%g,%g)", value[0], value[1]); break; }
        case 6: { v8f value = va_arg(arguments, v8f); printf(" v8f(%g,%g,%g)", value[0], value[3], value[7]); break; }
        case 7: { struct wide value = va_arg(arguments, struct wide); printf(" wide(%s,%d)", value.text, value.tail); break; }
        case 8: { struct pair value = va_arg(arguments, struct pair); printf(" pair(%g,%g)", value.first, value.second); break; }
        case 9: printf(" int(%d)", va_arg(arguments, int)); break;
        case 10: printf(" double(%g)", va_arg(arguments, double)); break;
        }
    }
    va_end(arguments);
    printf("\n");
}

static void calls(int depth)
{
    v4i integers = { 1, -2, 3, -4 };
    v4f floats = { 0.5f, 1.5f, 2.5f, 3.5f + depth };
    v2d doubles = { -0.25, 1e10 };
    v2l longs = { 1LL << 40, -7 };
    v16b bytes = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
    v2f halves = { 0.125f, -8.0f };
    v8f eight = { 1, 2, 3, 4, 5, 6, 7, 8 };
    struct wide wide = { "sixty-four byte aligned", 64 + depth };
    struct pair pair = { 3.25, -1.75 };
    v4f fixed = { 9, 8, 7, 6 };
    printf("depth %d\n", depth);
    show(fixed, 7, 0, integers, 1, floats, 2, doubles, 3, longs, 4, bytes, 5, halves, 9, 77);
    /* Vectors among doubles: each 16-byte vector takes one slot, so the doubles after it stay in place. */
    show(fixed, 6, 10, 1.0, 1, floats, 10, 2.0, 0, integers, 10, 3.0, 2, doubles);
    /* More than eight slots: the later vectors go to the overflow area. */
    show(fixed, 10, 1, floats, 0, integers, 2, doubles, 3, longs, 4, bytes, 1, floats, 10, 4.0, 0, integers, 2, doubles, 9, 5);
    /* Memory arguments aligned to 32 and 64 bytes, between ones aligned to 8. */
    show(fixed, 6, 9, 1, 7, wide, 9, 2, 6, eight, 8, pair, 7, wide);
}

/* A variadic call in a loop, whose call area stays a localloc block under the JIT (PF-24). */
static void looped(int times)
{
    struct wide wide = { "in a loop", 0 };
    v8f eight = { 8, 7, 6, 5, 4, 3, 2, 1 };
    v4f fixed = { 1, 2, 3, 4 };
    for (int round = 0; round < times; round++) {
        wide.tail = round;
        show(fixed, 5, 7, wide, 6, eight, 1, fixed, 9, round, 7, wide);
    }
}

static void nest(int depth, int limit)
{
    volatile char pad[16];
    pad[0] = (char)depth;
    if (depth < limit)
        nest(depth + 1, limit);
    else
        calls(depth + pad[0] - depth);
}

int main(void)
{
    for (int limit = 0; limit < 4; limit++)
        nest(0, limit);
    looped(2);
    return 0;
}
