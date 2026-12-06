#include <stdint.h>
#include <stdio.h>
struct pair { long integer; double real; };
struct large { long fields[5]; };
extern int external_counter;
extern struct pair external_pair(struct pair);
extern struct large external_large(struct large);
extern double external_variadic(int, ...);
extern long external_callback(long (*)(long), long);
extern int32_t (*external_narrow_pointer(void))(uint8_t, int16_t, int8_t);
extern uint8_t (*external_low_pointer(void))(uint32_t);
extern int32_t external_narrow_callback(int32_t (*)(int16_t, uint8_t, int8_t));
struct quad { long fields[4]; };
extern long external_unpack(int, ...);
extern int external_twice(int);
extern struct large (*external_fill_pointer(void))(long);
extern long (*external_sum_pointer(void))(struct large);
static long callback(long value) { return value * 3; }
static int32_t (*narrow_target)(uint8_t, int16_t, int8_t);
static uint8_t (*low_target)(uint32_t);
__attribute__((noinline)) static int32_t narrow_tail(uint8_t byte, int16_t half, int8_t small)
{
    __attribute__((musttail)) return narrow_target(byte, half, small);
}
__attribute__((noinline)) static uint8_t low_tail(uint32_t value)
{
    __attribute__((musttail)) return low_target(value);
}
static int32_t narrow_callback(int16_t half, uint8_t byte, int8_t small)
{
    return half == -1 && (uint16_t)half == 65535 && byte == 255 && small == -2 ? 42 : 0;
}
int main(int argc, char **argv)
{
    struct pair small = external_pair((struct pair){14, 1.25});
    if (small.integer != 17 || small.real != 2.5) return 1;
    struct large original = {{3, 4, 5, 6, 7}};
    struct large copied = external_large(original);
    if (copied.fields[4] != 10 || original.fields[4] != 7) return 2;
    if (external_variadic(3, 1.25, 2.5, 3.75) != 7.5) return 3;
    external_counter = 9;
    if (external_callback(callback, 11) != 42) return 4;
    if (external_narrow_pointer()(255, -1, -2) != 252) return 5;
    if (external_low_pointer()(0x1ff) != 255) return 6;
    if (external_narrow_callback(narrow_callback) != 42) return 7;
    int value = 41;
    struct quad quad = {{10, 11, 12, 13}};
    if (external_unpack(0, &value) != 41 || external_unpack(1, quad) != 46) return 8;
    if (((int (*)(int, int))external_twice)(21, 99) != 42) return 9;
    narrow_target = external_narrow_pointer();
    low_target = external_low_pointer();
    if (narrow_tail(255, -1, -2) != 252) return 10;
    if (low_tail(0x1ff) != 255) return 11;
    struct large filled = external_fill_pointer()(20);
    if (filled.fields[0] != 20 || filled.fields[4] != 24) return 12;
    /* With an argument: a byval argument through a pointer to native code, which is rejected. */
    if (argc > 1 && argv[1][0] == 'b') return (int)external_sum_pointer()(original);
    puts("native C library: aggregates, sret/byval, varargs, global data, callbacks, narrow integers through pointers, byval varargs");
    return 0;
}