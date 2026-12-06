/* rename and rmdir of directories, the same on every host (review 1.86, LC-35): a new name that differs from the source
 * only in case renames it (where the file system ignores case, both names are one entry), and a directory replaces an
 * empty one but not a full one. The output lists the directories, because whether the old name still opens after a
 * rename that changed only its case depends on the host's file system. */
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static int names(const void *left, const void *right) { return strcmp(*(char *const *)left, *(char *const *)right); }

/* The entries of a directory other than "." and "..", sorted, so a left-over temporary name would show. */
static void list(const char *label, const char *path)
{
    char *entries[16];
    int count = 0;
    DIR *stream = opendir(path);
    for (struct dirent *entry; stream && (entry = readdir(stream)) && count < 16;)
        if (strcmp(entry->d_name, ".") != 0 && strcmp(entry->d_name, "..") != 0) entries[count++] = strdup(entry->d_name);
    if (stream) closedir(stream);
    qsort(entries, count, sizeof *entries, names);
    printf("%-40s", label);
    for (int index = 0; index < count; index++) {
        printf(" %s", entries[index]);
        free(entries[index]);
    }
    printf("\n");
}

static void check(const char *label, int result)
{
    const char *error = errno == ENOTEMPTY ? "ENOTEMPTY" : errno == ENOENT ? "ENOENT" : errno == EACCES ? "EACCES" : "other";
    printf("%-40s %d %s\n", label, result, result == -1 ? error : "-");
}

static void create(const char *path) { close(open(path, O_CREAT | O_WRONLY, 0644)); }

int main(void)
{
    mkdir("work", 0755);
    chdir("work");
    mkdir("lower", 0755);
    check("rename an empty directory's case", rename("lower", "LOWER"));
    mkdir("full", 0755);
    create("full/kept");
    check("rename a full directory's case", rename("full", "Full"));
    create("file");
    check("rename a file's case", rename("file", "FILE"));
    list("entries", ".");
    list("entries of Full", "Full");
    mkdir("source", 0755);
    create("source/moved");
    mkdir("empty", 0755);
    check("rename over an empty directory", rename("source", "empty"));
    list("entries", ".");
    list("entries of the replaced directory", "empty");
    mkdir("other", 0755);
    check("rename over a full directory", rename("other", "Full"));
    list("entries", ".");
    list("entries of Full", "Full");
    check("rmdir a full directory", rmdir("Full"));
    check("rmdir an empty directory", rmdir("LOWER"));
    list("entries", ".");
    return 0;
}
