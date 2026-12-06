/* Defines source() weakly, as an archive member linked with -Wl,--whole-archive before it does: the definition linked
   first is the one kept, so the library's applies when -l names it first (TC-26, review 4.15). */
#include <stdio.h>
__attribute__((weak)) const char *source(void) { return "program"; }
int main(void)
{
    printf("source %s\n", source());
    return 0;
}
