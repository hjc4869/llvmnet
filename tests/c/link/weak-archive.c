/* A weak source() in an archive: see weak-main.c. */
__attribute__((weak)) const char *source(void) { return "archive"; }
