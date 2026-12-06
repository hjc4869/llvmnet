/* /proc and /proc/self on every host (review 4.12, LC-35): hosts without /proc (macOS, Windows) answer for these two
 * directories and the /proc/self link, which musl's realpath and getcwd fallbacks read, as Linux does. */
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

int main(void)
{
    struct stat metadata;
    printf("%-28s %d\n", "stat /proc is a directory", stat("/proc", &metadata) == 0 && S_ISDIR(metadata.st_mode));
    printf("%-28s %d\n", "stat /proc/self follows", stat("/proc/self", &metadata) == 0 && S_ISDIR(metadata.st_mode));
    printf("%-28s %d\n", "lstat /proc/self is a link", lstat("/proc/self", &metadata) == 0 && S_ISLNK(metadata.st_mode));
    char target[32] = "", expected[32];
    ssize_t length = readlink("/proc/self", target, sizeof target - 1);
    if (length > 0) target[length] = 0;
    snprintf(expected, sizeof expected, "%d", (int)getpid());
    printf("%-28s %d\n", "readlink /proc/self is pid", strcmp(target, expected) == 0);
    printf("%-28s %d\n", "access /proc/self X_OK", access("/proc/self", X_OK));
    return 0;
}
