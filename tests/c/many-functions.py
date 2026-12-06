#!/usr/bin/env python3
"""Writes a C program (or with --library, a library and its consumer) with more functions than the CLR allows in one
type, for tests/many-functions.sh. Usage: many-functions.py <count> <program.c> | --library <count> <library.c> <consumer.c>
| --exports <count> <library.c> <consumer.c> <classes.txt> [--add-export]

Function f<i> calls f<i-1> unless i is a multiple of 8, so calls cross every boundary between the classes the backend
spreads functions over; all of them are reached through a table of function pointers, count their calls in a
thread-local variable and read an initialized global. The program's last functions call the C library: printf, and
qsort with a callback. The library exports every odd-numbered function, more exports than Program has room for beside
half of its internal methods (BE-49), and the consumer calls the last one too.

With --exports the library exports every function, more exports than Program holds (65,527), so they spread over
Program and the classes Program01 to ProgramFF by the first byte of the SHA-256 of each export's name (BE-50). It also
exports an alias of an exported function, which is a second name of the function's method in the function's class,
and an alias of a static function, which has a method of its own in the class of the alias's name. The consumer first
calls an export outside Program that reads only a global past Program's 32,768 address fields, which needs Program's
type initializer to have run, then exports in Program and in other classes, and the two aliases (the library's first
33,000 functions each keep a total in a global of their own, which puts that global there). <classes.txt> gets the
class of each export by that rule, in the form of `LlvmNet.Checks export-classes`. --add-export exports one more
function, which must leave every other export in its class."""
import hashlib
import sys

library = sys.argv[1] in ('--library', '--exports')
spread = sys.argv[1] == '--exports'
args = sys.argv[2:] if library else sys.argv[1:]
count = int(args[0])
add_export = spread and args[4:] == ['--add-export']


def class_of(name):
    """The class of an export method by the rule of BE-50: Program for 0, else Program and two hexadecimal digits."""
    index = hashlib.sha256(name.encode()).digest()[0]
    return 'Program' if index == 0 else f'Program{index:02X}'


def functions(out, tracked=0):
    """The functions; the first <tracked> each also keep a running total in a global of their own."""
    out.write('typedef unsigned long (*step)(unsigned long);\n')
    out.write('static _Thread_local unsigned long calls;\n')
    out.write('static const unsigned char salt[256] = {%s};\n' % ', '.join(str((i * 167 + 13) & 255) for i in range(256)))
    for i in range(count):
        body = f'f{i - 1}(x ^ {i}ul)' if i % 8 else 'x * 31ul'
        linkage = '__attribute__((noinline, visibility("default")))' if spread or library and i % 2 else '__attribute__((noinline)) static'
        if i < tracked:
            out.write(f'static unsigned long seen{i};\n{linkage} unsigned long f{i}(unsigned long x) '
                      f'{{ calls++; seen{i} += x; return {body} + salt[{i & 255}] + seen{i}; }}\n')
        else:
            out.write(f'{linkage} unsigned long f{i}(unsigned long x) '
                      f'{{ calls++; return {body} + salt[{i & 255}]; }}\n')
    out.write('static const step table[%d] = {%s};\n' % (count, ', '.join(f'f{i}' for i in range(count))))
    out.write('static unsigned long sum_all(void) {\n'
              '    unsigned long sum = 0;\n'
              f'    for (unsigned long i = 0; i < {count}ul; i++) sum = sum * 1099511628211ul + table[i](i);\n'
              '    return sum;\n'
              '}\n')


if spread:
    # Three functions in Program and three in other classes, the last ones of each, and an exported function whose
    # alias's name hashes to another class than the function's.
    in_program = [i for i in reversed(range(count)) if class_of(f'f{i}') == 'Program'][:3]
    elsewhere = [i for i in reversed(range(count)) if class_of(f'f{i}') != 'Program'][:3]
    aliased = next(i for i in reversed(range(count)) if class_of(f'f{i}') != 'Program' and class_of(f'alias_of_f{i}') != class_of(f'f{i}'))
    classes = {f'f{i}': class_of(f'f{i}') for i in range(count)}
    classes['many_sum'] = class_of('many_sum')
    classes[f'alias_of_f{aliased}'] = classes[f'f{aliased}']
    classes['alias_of_hidden'] = class_of('alias_of_hidden')
    # An export outside Program that reads only a global whose address field is in a class without a type initializer,
    # past Program's 32,768 fields: the consumer calls it first, so it returns the global's value only if its class
    # runs Program's type initializer before it.
    first = next(name for name in ('first_call', *(f'first_call{n}' for n in range(1, 100))) if class_of(name) != 'Program')
    classes[first] = class_of(first)
    with open(args[1], 'w') as out:
        functions(out, tracked=33000)
        out.write(f'volatile unsigned long late_global = 4242ul;\n__attribute__((visibility("default"))) unsigned long {first}(void) {{ return late_global; }}\n')
        out.write('__attribute__((visibility("default"))) unsigned long many_sum(void) { return sum_all() ^ calls; }\n')
        out.write(f'__attribute__((visibility("default"), alias("f{aliased}"))) unsigned long alias_of_f{aliased}(unsigned long);\n')
        out.write('__attribute__((noinline)) static unsigned long hidden(unsigned long x) { return x * 3ul + salt[x & 255]; }\n')
        out.write('__attribute__((visibility("default"), alias("hidden"))) unsigned long alias_of_hidden(unsigned long);\n')
        if add_export:
            out.write('__attribute__((visibility("default"))) unsigned long added_export(unsigned long x) { return x + 7ul; }\n')
            classes['added_export'] = class_of('added_export')
    called = [f'f{i}' for i in in_program + elsewhere] + [f'alias_of_f{aliased}', 'alias_of_hidden']
    with open(args[2], 'w') as out:
        out.write(f'#include <stdio.h>\nunsigned long {first}(void);\nunsigned long many_sum(void);\n')
        out.write(''.join(f'unsigned long {name}(unsigned long);\n' for name in called))
        out.write(f'int main(void) {{\n    printf("{first} %lu\\n", {first}());\n    printf("%lu\\n", many_sum());\n')
        out.write(''.join(f'    printf("{name} %lu\\n", {name}({index + 5}ul));\n' for index, name in enumerate(called)))
        out.write('    return 0;\n}\n')
    with open(args[3], 'w') as out:
        out.write(''.join(f'{name} {classes[name]}\n' for name in sorted(classes)))
elif library:
    with open(args[1], 'w') as out:
        functions(out)
        out.write('__attribute__((visibility("default"))) unsigned long many_sum(void) { return sum_all() ^ calls; }\n')
    with open(args[2], 'w') as out:
        last = count - 1 if (count - 1) % 2 else count - 2
        out.write(f'#include <stdio.h>\nunsigned long many_sum(void);\nunsigned long f{last}(unsigned long);\n'
                  f'int main(void) {{ printf("%lu\\n", many_sum()); printf("%lu\\n", f{last}(5)); return 0; }}\n')
else:
    with open(args[1], 'w') as out:
        out.write('#include <stdio.h>\n#include <stdlib.h>\n')
        functions(out)
        out.write('static int compare(const void *a, const void *b) {\n'
                  '    unsigned long x = *(const unsigned long *)a, y = *(const unsigned long *)b;\n'
                  '    return (x > y) - (x < y);\n'
                  '}\n'
                  'static int report(unsigned long sum) {\n'
                  '    unsigned long values[8];\n'
                  '    for (int i = 0; i < 8; i++) values[i] = table[(sum >> (i * 7)) % ' + str(count) + 'ul](i);\n'
                  '    qsort(values, 8, sizeof values[0], compare);\n'
                  '    printf("%lu %lu %lu %lu\\n", sum, calls, values[0], values[7]);\n'
                  '    return 0;\n'
                  '}\n'
                  'int main(void) { return report(sum_all()); }\n')
