/* fstat of an open file reports the mode stat reports for its path, on every host (review 4.12, LC-35): on Windows,
 * where the mode comes from the name (.exe) and the read-only attribute, fstat reported 0644 for every file. The output
 * says only whether the two agree, since the bits themselves depend on the host and the umask. */
#include <fcntl.h>
#include <stdio.h>
#include <sys/stat.h>
#include <unistd.h>

static void compare(const char *path)
{
    struct stat named, opened;
    int descriptor = open(path, O_RDONLY);
    int same = descriptor >= 0 && stat(path, &named) == 0 && fstat(descriptor, &opened) == 0 && named.st_mode == opened.st_mode;
    printf("%-36s %s\n", path, same ? "fstat agrees with stat" : "fstat differs");
    close(descriptor);
}

int main(void)
{
    close(open("tool.exe", O_CREAT | O_WRONLY, 0755));
    close(open("plain.txt", O_CREAT | O_WRONLY, 0644));
    close(open("read-only.txt", O_CREAT | O_WRONLY, 0444));
    chmod("read-only.txt", 0444);
    compare("tool.exe");
    compare("plain.txt");
    compare("read-only.txt");
    return 0;
}
