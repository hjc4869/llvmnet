/* Indirect-call signature policy; see docs/dev/calling-convention.md. */
#include <string.h>
typedef int (*int_function)(int);
typedef float v4f __attribute__((vector_size(16)));
typedef long long v2l __attribute__((vector_size(16)));
typedef int (*vector_function)(v2l);
static long widen(long value) { return value + 1; }
static int first_lane(v4f value) { return (int)value[0]; }
static int add_one(int value) { return value + 1; }
static int first_byte(const char *text) { return text[0]; }
int main(int argc, char **argv)
{
    int (*through_void)(void *) = (int (*)(void *))first_byte;  /* pointer types: same CIL signature */
    char byte = 5;
    if (through_void(&byte) != 5) return 1;
    int_function direct = add_one;
    if (direct(1) != 2) return 2;
    if (argc > 1 && strcmp(argv[1], "mismatch") == 0) {
        int_function wrong = (int_function)widen;           /* long(long) called as int(int) */
        return wrong(41) == 42 ? 0 : 3;
    }
    if (argc > 1 && strcmp(argv[1], "vector") == 0) {
        vector_function wrong = (vector_function)first_lane; /* int(v4f) called as int(v2l) (BE-49) */
        return wrong((v2l){ 1, 2 }) == 0 ? 0 : 4;
    }
    return 0;
}
