static int implementation(int value) { return value * 3; }
int public_alias(int value) __attribute__((alias("implementation")));
/* A public alias of a hidden function (BE-49, review 1.50), which LLVM's global optimizer leaves an alias, as it
 * leaves every alias at -O0: the library exports a wrapper of the alias's name. */
__attribute__((visibility("hidden"))) int hidden_implementation(int value) { return value + 8; }
int hidden_alias(int value) __attribute__((alias("hidden_implementation")));
