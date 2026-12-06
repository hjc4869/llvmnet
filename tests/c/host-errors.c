/* Host interface conformance: results and errno values of the system services the portable
 * host layer provides, for success and error cases. The program runs natively and in portable mode in an
 * empty scratch directory; both outputs must be identical, because the host implements Linux semantics.
 * Values that legitimately differ between runs (times, sizes, ids) are reduced to facts that do not. */
#define _GNU_SOURCE
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fenv.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <pwd.h>
#include <signal.h>
#include <sys/sendfile.h>
#include <spawn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/random.h>
#include <sys/resource.h>
#include <sys/select.h>
#include <sys/stat.h>
#include <sys/statfs.h>
#include <sys/statvfs.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/uio.h>
#include <sys/utsname.h>
#include <sys/wait.h>
#include <time.h>
#include <pthread.h>
#include <unistd.h>

extern char **environ;

static const char *name(int error)
{
    switch (error) {
    case 0: return "0";
    case EPERM: return "EPERM";
    case ENOENT: return "ENOENT";
    case EINTR: return "EINTR";
    case EBADF: return "EBADF";
    case ECHILD: return "ECHILD";
    case EAGAIN: return "EAGAIN";
    case EACCES: return "EACCES";
    case EEXIST: return "EEXIST";
    case EXDEV: return "EXDEV";
    case ENOTDIR: return "ENOTDIR";
    case EISDIR: return "EISDIR";
    case EINVAL: return "EINVAL";
    case EMFILE: return "EMFILE";
    case ENOTTY: return "ENOTTY";
    case ESPIPE: return "ESPIPE";
    case EPIPE: return "EPIPE";
    case ERANGE: return "ERANGE";
    case ENAMETOOLONG: return "ENAMETOOLONG";
    case ENOSYS: return "ENOSYS";
    case ENOTEMPTY: return "ENOTEMPTY";
    case ELOOP: return "ELOOP";
    case ENXIO: return "ENXIO";
    case EOPNOTSUPP: return "EOPNOTSUPP";
    case EBUSY: return "EBUSY";
    case EFBIG: return "EFBIG";
    default: return "other";
    }
}

/* Prints the result and, for -1, the errno name. */
#define CHECK(label, expression) do { \
        errno = 0; \
        long result_ = (long)(expression); \
        printf("%-44s %ld %s\n", label, result_, result_ == -1 ? name(errno) : "-"); \
    } while (0)
#define FACT(label, condition) printf("%-44s %s\n", label, (condition) ? "yes" : "no")

static void write_file(const char *path, const char *text)
{
    FILE *file = fopen(path, "w");
    fputs(text, file);
    fclose(file);
}

static void files(void)
{
    char buffer[64];
    struct stat metadata;
    write_file("file", "abcdef");
    mkdir("dir", 0755);
    /* Both runs inherit one umask from the shell. */
    stat("file", &metadata);
    printf("%-44s %o\n", "fopen mode under the inherited umask", (unsigned)(metadata.st_mode & 07777));
    stat("dir", &metadata);
    printf("%-44s %o\n", "mkdir 0755 under the inherited umask", (unsigned)(metadata.st_mode & 07777));
    CHECK("open missing", open("missing", O_RDONLY));
    CHECK("open directory for writing", open("dir", O_WRONLY));
    CHECK("open below a file", open("file/x", O_RDONLY));
    CHECK("open existing with O_EXCL", open("file", O_WRONLY | O_CREAT | O_EXCL, 0644));
    /* O_CREAT creates the file with read-only access too, whatever its mode bits; the descriptor still only reads. */
    int created = open("created", O_RDONLY | O_CREAT | O_EXCL, 0);
    FACT("create read-only, mode 0, with O_EXCL", created >= 0);
    CHECK("write to the created read-only descriptor", write(created, "x", 1));
    close(created);
    unlink("created");
    CHECK("open file with O_DIRECTORY", open("file", O_RDONLY | O_DIRECTORY));
    CHECK("read bad descriptor", read(99, buffer, 1));
    CHECK("write bad descriptor", write(99, buffer, 1));
    CHECK("close bad descriptor", close(99));
    int reader = open("file", O_RDONLY);
    CHECK("write to read-only descriptor", write(reader, "x", 1));
    CHECK("ftruncate read-only descriptor", ftruncate(reader, 1));
    CHECK("lseek negative", lseek(reader, -1, SEEK_SET));
    CHECK("lseek to -2", lseek(reader, -2, SEEK_SET));
    CHECK("lseek before the start from the end", lseek(reader, -7, SEEK_END));
    CHECK("SEEK_DATA at -1", lseek(reader, -1, SEEK_DATA));
    CHECK("SEEK_HOLE at -1", lseek(reader, -1, SEEK_HOLE));
    CHECK("SEEK_DATA at the end", lseek(reader, 6, SEEK_DATA));
    CHECK("SEEK_HOLE at 2", lseek(reader, 2, SEEK_HOLE));
    CHECK("SEEK_DATA at 2", lseek(reader, 2, SEEK_DATA));
    CHECK("lseek end", lseek(reader, 0, SEEK_END));
    CHECK("pread at offset 2", pread(reader, buffer, 3, 2));
    FACT("pread data", memcmp(buffer, "cde", 3) == 0);
    CHECK("position unchanged by pread", lseek(reader, 0, SEEK_CUR));
    CHECK("isatty on a file", isatty(reader));
    struct winsize size;
    CHECK("TIOCGWINSZ on a file", ioctl(reader, TIOCGWINSZ, &size));
    CHECK("dup2 bad source", dup2(99, 20));
    CHECK("dup2 to a negative descriptor", dup2(reader, -1));
    CHECK("dup3 to a negative descriptor", dup3(reader, -1, 0));
    CHECK("dup2 to 20", dup2(reader, 20));
    CHECK("read through the duplicate", read(20, buffer, 2));
    CHECK("shared offset after the read", lseek(reader, 0, SEEK_CUR));
    CHECK("close duplicate", close(20));
    CHECK("F_DUPFD at least 30", fcntl(reader, F_DUPFD, 30));
    CHECK("F_GETFD", fcntl(reader, F_GETFD));
    CHECK("F_SETFD FD_CLOEXEC", fcntl(reader, F_SETFD, FD_CLOEXEC));
    CHECK("F_GETFD after F_SETFD", fcntl(reader, F_GETFD));
    CHECK("F_GETFL access mode", fcntl(reader, F_GETFL) & O_ACCMODE);
    close(30);
    close(reader);
    int directory = open("dir", O_RDONLY | O_DIRECTORY);
    CHECK("read a directory descriptor", read(directory, buffer, 1));
    close(directory);
    int writer = open("file", O_WRONLY | O_APPEND);
    CHECK("read write-only descriptor", read(writer, buffer, 1));
    CHECK("F_GETFL has O_APPEND", (fcntl(writer, F_GETFL) & O_APPEND) != 0);
    CHECK("append write", write(writer, "gh", 2));
    CHECK("pwrite at 0 with O_APPEND", pwrite(writer, "Z", 1, 0));
    close(writer);
    int updater = open("file", O_RDWR);
    CHECK("pwrite at 1", pwrite(updater, "B", 1, 1));
    CHECK("pread whole file", pread(updater, buffer, sizeof buffer, 0));
    buffer[9] = 0;
    printf("%-44s %.9s\n", "file contents", buffer);
    CHECK("ftruncate to 4", ftruncate(updater, 4));
    CHECK("ftruncate negative", ftruncate(updater, -1));
    close(updater);
    CHECK("truncate path to 3", truncate("file", 3));
    stat("file", &metadata);
    CHECK("size after truncate", metadata.st_size);
    /* sendfile and copy_file_range, which std::filesystem::copy_file uses. */
    write_file("source", "0123456789");
    int source = open("source", O_RDONLY), target = open("target", O_WRONLY | O_CREAT | O_TRUNC, 0644);
    off_t offset = 2;
    CHECK("sendfile from offset 2", sendfile(target, source, &offset, 5));
    CHECK("offset advanced", offset);
    CHECK("input position unchanged", lseek(source, 0, SEEK_CUR));
    CHECK("sendfile from the position", sendfile(target, source, NULL, 3));
    CHECK("input position advanced", lseek(source, 0, SEEK_CUR));
    off_t input = 8, output = 0;
    CHECK("copy_file_range at offsets", copy_file_range(source, &input, target, NULL, 100, 0));
    CHECK("copy_file_range with flags", copy_file_range(source, &input, target, &output, 1, 1));
    CHECK("sendfile to a read-only descriptor", sendfile(source, source, NULL, 1));
    close(target);
    target = open("target", O_RDONLY);
    CHECK("copied length", read(target, buffer, sizeof buffer));
    printf("%-44s %.10s\n", "copied contents", buffer);
    close(target);
    close(source);
    int ends[2];
    pipe(ends);
    write(ends[1], "xy", 2);
    target = open("target", O_WRONLY);
    CHECK("sendfile from a pipe", sendfile(target, ends[0], NULL, 2));
    close(target);
    close(ends[0]);
    close(ends[1]);
}

static void pipes(void)
{
    int ends[2];
    char buffer[16];
    CHECK("pipe", pipe(ends));
    CHECK("lseek on a pipe", lseek(ends[0], 0, SEEK_SET));
    CHECK("pread on a pipe", pread(ends[0], buffer, 1, 0));
    struct pollfd watch = {ends[0], POLLIN, 0};
    CHECK("poll empty pipe", poll(&watch, 1, 0));
    CHECK("write to pipe", write(ends[1], "hello", 5));
    CHECK("poll readable pipe", poll(&watch, 1, 1000));
    FACT("POLLIN reported", watch.revents & POLLIN);
    fd_set readable;
    FD_ZERO(&readable);
    FD_SET(ends[0], &readable);
    struct timeval zero = {0, 0};
    CHECK("select readable pipe", select(ends[0] + 1, &readable, 0, 0, &zero));
    int available = 0;
    CHECK("FIONREAD", ioctl(ends[0], FIONREAD, &available));
    CHECK("bytes available", available);
    CHECK("read from pipe", read(ends[0], buffer, sizeof buffer));
    CHECK("close write end", close(ends[1]));
    CHECK("read at end of pipe", read(ends[0], buffer, sizeof buffer));
    CHECK("poll at end of pipe", poll(&watch, 1, 0));
    FACT("POLLHUP reported", watch.revents & POLLHUP);
    close(ends[0]);
    signal(SIGPIPE, SIG_IGN);
    CHECK("pipe2 O_CLOEXEC", pipe2(ends, O_CLOEXEC));
    CHECK("F_GETFD of pipe2 end", fcntl(ends[0], F_GETFD));
    close(ends[0]);
    CHECK("write without a reader", write(ends[1], "x", 1));
    close(ends[1]);
    CHECK("pipe2 O_NONBLOCK", pipe2(ends, O_NONBLOCK));
    CHECK("read empty non-blocking pipe", read(ends[0], buffer, 1));
    close(ends[0]);
    close(ends[1]);
    pipe(ends);
    struct iovec one = {buffer, 1};
    CHECK("preadv2 RWF_NOWAIT on an empty pipe", preadv2(ends[0], &one, 1, -1, RWF_NOWAIT));
    close(ends[0]);
    close(ends[1]);
}

static char pattern(long index) { return (char)('a' + index % 23); }

struct record_writer { int descriptor; char letter; };

/* Writes 100 records of 1000 bytes, each as a 1-byte header and a 999-byte body in one writev. */
static void *write_records(void *argument)
{
    struct record_writer *writer = argument;
    char header = writer->letter, body[999];
    memset(body, writer->letter, sizeof body);
    struct iovec parts[2] = {{&header, 1}, {body, sizeof body}};
    for (int index = 0; index < 100; index++)
        if (writev(writer->descriptor, parts, 2) != 1000) return (void *)1;
    return 0;
}

/* readv, writev, preadv and pwritev make one transfer whatever the number of vectors: a pipe write of at most PIPE_BUF
 * bytes is atomic, counts are partial where one write's would be, and a read returns what a pipe holds. Linux counts
 * pipe space in pages, so the pipe checks fill whole pages or leave room in the last one. */
static void vectors(void)
{
    static char data[160000], back[160000], records[200000];
    for (long index = 0; index < (long)sizeof data; index++) data[index] = pattern(index);
    int file = open("vectors", O_RDWR | O_CREAT | O_TRUNC, 0644);
    struct iovec three[3] = {{data, 3}, {data + 3, 70000}, {data + 70003, 5}};
    CHECK("writev 3, 70000 and 5 bytes", writev(file, three, 3));
    struct iovec small[40];
    for (int index = 0; index < 40; index++) small[index] = (struct iovec){data + 70008 + index * 2000, 2000};
    CHECK("writev 40 vectors of 2000 bytes", writev(file, small, 40));
    CHECK("position after writev", lseek(file, 0, SEEK_CUR));
    CHECK("pread the vectors back", pread(file, back, sizeof back, 0));
    FACT("file holds the vectors in order", memcmp(back, data, 150008) == 0);
    lseek(file, 0, SEEK_SET);
    memset(back, 0, sizeof back);
    struct iovec refill[2] = {{back, 65535}, {back + 65535, 4096}};
    CHECK("readv 65535 and 4096 bytes", readv(file, refill, 2));
    struct iovec pieces[3] = {{back + 69631, 10}, {back + 69641, 100}, {back + 69741, 1000}};
    CHECK("readv 10, 100 and 1000 bytes", readv(file, pieces, 3));
    FACT("readv fills the vectors in order", memcmp(back, data, 70741) == 0);
    CHECK("position after readv", lseek(file, 0, SEEK_CUR));
    struct iovec tail[2] = {{back, 5}, {back + 5, 100}};
    CHECK("preadv 7 bytes before the end", preadv(file, tail, 2, 150001));
    FACT("preadv data", memcmp(back, data + 150001, 7) == 0);
    CHECK("position unchanged by preadv", lseek(file, 0, SEEK_CUR));
    CHECK("preadv at a negative offset", preadv(file, tail, 2, -5));
    CHECK("pwritev at a negative offset", pwritev(file, tail, 2, -5));
    CHECK("position unchanged by them", lseek(file, 0, SEEK_CUR));
    CHECK("preadv past the largest offset", preadv(file, tail, 2, LLONG_MAX - 50));
    CHECK("preadv2 at -1 reads at the position", preadv2(file, tail, 2, -1, 0));
    CHECK("position moved by preadv2 at -1", lseek(file, 0, SEEK_CUR));
    CHECK("preadv2 at -2", preadv2(file, tail, 2, -2, 0));
    CHECK("preadv2 with an unknown flag", preadv2(file, tail, 2, 0, 0x10000));
    CHECK("pwritev2 with an unknown flag", pwritev2(file, tail, 2, 0, 0x10000));
    CHECK("preadv2 RWF_HIPRI", preadv2(file, tail, 2, 150001, RWF_HIPRI));
    CHECK("pwritev2 RWF_DSYNC at the end", pwritev2(file, tail, 2, 160000, RWF_DSYNC));
    CHECK("pwritev2 RWF_APPEND ignores the offset", pwritev2(file, tail, 2, 0, RWF_APPEND));
    CHECK("size after RWF_APPEND", lseek(file, 0, SEEK_END));
    ftruncate(file, 150008);
    lseek(file, 70741, SEEK_SET);
    struct iovec patch[2] = {{(void *)"XY", 2}, {(void *)"Z", 1}};
    CHECK("pwritev 3 bytes at 1", pwritev(file, patch, 2, 1));
    CHECK("pread the patch", pread(file, back, 5, 0));
    printf("%-44s %.5s\n", "patched contents", back);
    CHECK("readv no vectors", readv(file, pieces, 0));
    CHECK("readv no vectors, bad descriptor", readv(99, pieces, 0));
    CHECK("writev 1025 vectors", writev(file, small, 1025));
    struct iovec huge = {data, (size_t)-1};
    CHECK("writev a vector of SIZE_MAX bytes", writev(file, &huge, 1));
    close(file);
    unlink("vectors");
    int zero = open("/dev/zero", O_RDONLY);
    struct iovec zeros[2] = {{back, 70000}, {back + 70000, 1000}};
    CHECK("readv 70000 and 1000 bytes from /dev/zero", readv(zero, zeros, 2));
    close(zero);

    int ends[2];
    pipe2(ends, O_NONBLOCK);
    CHECK("fill a pipe but 100 bytes", write(ends[1], data, 65436));
    struct iovec two[2] = {{data, 100}, {data + 100, 100}};
    CHECK("writev 200 bytes into 100 free", writev(ends[1], two, 2));
    struct iovec halves[2] = {{data, 50}, {data + 50, 50}};
    CHECK("writev 100 bytes into 100 free", writev(ends[1], halves, 2));
    while (read(ends[0], back, sizeof back) > 0) {}
    CHECK("fill a pipe but one page", write(ends[1], data, 61440));
    struct iovec pages[3] = {{data, 4000}, {data + 4000, 4000}, {data + 8000, 4000}};
    CHECK("writev 12000 bytes into 4096 free", writev(ends[1], pages, 3));
    close(ends[0]);
    close(ends[1]);

    pipe(ends);
    write(ends[1], "abcdefghij", 10);
    char first[4], second[100];
    struct iovec split[2] = {{first, sizeof first}, {second, sizeof second}};
    CHECK("readv 10 bytes into 4 and 100", readv(ends[0], split, 2));
    FACT("readv splits the bytes in order", memcmp(first, "abcd", 4) == 0 && memcmp(second, "efghij", 6) == 0);
    write(ends[1], "wxyz", 4);
    CHECK("readv returns what the pipe holds", readv(ends[0], split, 2));
    CHECK("preadv on a pipe", preadv(ends[0], split, 2, 0));
    pthread_t threads[2];
    struct record_writer writers[2] = {{ends[1], 'A'}, {ends[1], 'B'}};
    for (int index = 0; index < 2; index++) pthread_create(&threads[index], 0, write_records, &writers[index]);
    long received = 0, got;
    while (received < (long)sizeof records && (got = read(ends[0], records + received, sizeof records - received)) > 0) received += got;
    void *failed[2];
    for (int index = 0; index < 2; index++) pthread_join(threads[index], &failed[index]);
    int whole = received == (long)sizeof records && !failed[0] && !failed[1], letters[2] = {0, 0};
    for (long record = 0; whole && record < (long)sizeof records / 1000; record++) {
        const char *start = records + record * 1000;
        whole = (*start == 'A' || *start == 'B') && memchr(start, *start == 'A' ? 'B' : 'A', 1000) == 0;
        letters[*start == 'B']++;
    }
    FACT("concurrent writev records stay whole", whole && letters[0] == 100 && letters[1] == 100);
    close(ends[0]);
    CHECK("writev without a reader", writev(ends[1], two, 2));
    close(ends[1]);
}

static int polled_pipe[2];

/* Waits in poll before each read until the pipe has given 200000 bytes. */
static void *poll_reader(void *argument)
{
    static char buffer[65536];
    long total = 0, got = 1;
    while (total < 200000 && got > 0) {
        struct pollfd watch = {polled_pipe[0], POLLIN, 0};
        if (poll(&watch, 1, -1) != 1) break;
        if ((got = read(polled_pipe[0], buffer, sizeof buffer)) > 0) total += got;
    }
    return (void *)total;
}

static volatile int raced_descriptor, race_over;

/* Reads the descriptor the main thread keeps closing and reopening. */
static void *race_reader(void *argument)
{
    char buffer[4096];
    while (!race_over) {
        pread(raced_descriptor, buffer, sizeof buffer, 0);
        read(raced_descriptor, buffer, sizeof buffer);
        lseek(raced_descriptor, 0, SEEK_SET);
    }
    return 0;
}

struct appender { int descriptor; char letter; };

/* Appends 2000 records of 100 bytes. */
static void *append_records(void *argument)
{
    struct appender *appender = argument;
    char record[100];
    memset(record, appender->letter, sizeof record);
    for (int index = 0; index < 2000; index++)
        if (write(appender->descriptor, record, sizeof record) != sizeof record) return (void *)1;
    return 0;
}

/* Several threads on one descriptor: a write that blocks wakes a reader waiting in poll (review 1.70); a close on
 * another thread does not break a read in progress, and O_APPEND writes stay whole (review 1.72). */
static void concurrent_descriptors(void)
{
    static char data[200000];
    memset(data, 'p', sizeof data);
    pipe(polled_pipe);
    pthread_t thread;
    pthread_create(&thread, 0, poll_reader, 0);
    usleep(50000);
    CHECK("write 200000 bytes to a polled pipe", write(polled_pipe[1], data, sizeof data));
    void *total;
    pthread_join(thread, &total);
    CHECK("bytes the polling reader got", (long)total);
    close(polled_pipe[0]);
    close(polled_pipe[1]);

    write_file("raced", "some data to read");
    raced_descriptor = open("raced", O_RDONLY);
    pthread_t readers[2];
    for (int index = 0; index < 2; index++) pthread_create(&readers[index], 0, race_reader, 0);
    int reopened = 1;
    for (int round = 0; round < 5000 && reopened; round++) {
        close(raced_descriptor);
        reopened = (raced_descriptor = open("raced", O_RDONLY)) >= 0;
    }
    race_over = 1;
    for (int index = 0; index < 2; index++) pthread_join(readers[index], 0);
    FACT("close while other threads read", reopened);
    close(raced_descriptor);
    unlink("raced");

    int shared = open("appended", O_WRONLY | O_CREAT | O_TRUNC | O_APPEND, 0644);
    int separate = open("appended", O_WRONLY | O_APPEND);
    struct appender appenders[4] = {{shared, 'a'}, {shared, 'b'}, {shared, 'c'}, {separate, 'd'}};
    pthread_t threads[4];
    for (int index = 0; index < 4; index++) pthread_create(&threads[index], 0, append_records, &appenders[index]);
    int failed = 0;
    for (int index = 0; index < 4; index++) {
        void *result;
        pthread_join(threads[index], &result);
        failed |= result != 0;
    }
    struct stat metadata;
    fstat(shared, &metadata);
    CHECK("size after 8000 concurrent O_APPEND records", failed ? -1 : (long)metadata.st_size);
    close(shared);
    close(separate);
    FILE *records = fopen("appended", "r");
    char record[100];
    int torn = 0;
    while (fread(record, 1, sizeof record, records) == sizeof record) {
        int whole = 1;
        for (int index = 1; index < (int)sizeof record; index++) whole &= record[index] == record[0];
        torn += !whole;
    }
    fclose(records);
    CHECK("torn O_APPEND records", torn);
    unlink("appended");
}

static int names(const void *left, const void *right) { return strcmp(*(char *const *)left, *(char *const *)right); }

static void filesystem(void)
{
    struct stat metadata;
    char buffer[PATH_MAX];
    CHECK("stat missing", stat("missing", &metadata));
    CHECK("stat below a file", stat("file/x", &metadata));
    CHECK("mkdir existing", mkdir("dir", 0755));
    CHECK("mkdir in missing parent", mkdir("missing/dir", 0755));
    CHECK("mkdir below a file", mkdir("file/dir", 0755));
    write_file("dir/inner", "x");
    CHECK("rmdir non-empty", rmdir("dir"));
    CHECK("rmdir a file", rmdir("file"));
    CHECK("rmdir missing", rmdir("missing"));
    CHECK("unlink a directory", unlink("dir"));
    CHECK("unlink missing", unlink("missing"));
    CHECK("rename missing", rename("missing", "other"));
    CHECK("rename file over non-empty directory", rename("file", "dir"));
    mkdir("empty", 0755);
    CHECK("rename directory over a file", rename("empty", "file"));
    CHECK("rename file over a file", rename("dir/inner", "moved"));
    CHECK("access moved file", access("moved", F_OK));
    CHECK("access missing", access("missing", F_OK));
    CHECK("chdir to a file", chdir("file"));
    CHECK("chdir missing", chdir("missing"));
    CHECK("getcwd with a 1-byte buffer", getcwd(buffer, 1) ? 0 : -1);
    CHECK("chdir dir", chdir("dir"));
    FACT("getcwd ends in /dir", getcwd(buffer, sizeof buffer) && strcmp(strrchr(buffer, '/'), "/dir") == 0);
    int parent = open("..", O_RDONLY | O_DIRECTORY);
    CHECK("fchdir to parent", fchdir(parent));
    close(parent);
    CHECK("chmod 0600", chmod("moved", 0600));
    stat("moved", &metadata);
    CHECK("mode after chmod", metadata.st_mode & 07777);
    FACT("regular file", S_ISREG(metadata.st_mode));
    CHECK("symlink", symlink("moved", "link"));
    CHECK("symlink over an existing name", symlink("moved", "link"));
    ssize_t length = readlink("link", buffer, sizeof buffer);
    CHECK("readlink", length);
    printf("%-44s %.*s\n", "link target", (int)(length > 0 ? length : 0), buffer);
    CHECK("readlink a regular file", readlink("moved", buffer, sizeof buffer));
    CHECK("lstat link", lstat("link", &metadata));
    FACT("lstat reports a link", S_ISLNK(metadata.st_mode));
    CHECK("stat through link", stat("link", &metadata));
    FACT("stat reports the target", S_ISREG(metadata.st_mode));
    CHECK("open link with O_NOFOLLOW", open("link", O_RDONLY | O_NOFOLLOW));
    CHECK("symlink to missing target", symlink("nowhere", "dangling"));
    CHECK("stat dangling link", stat("dangling", &metadata));
    CHECK("unlink link", unlink("link"));
    CHECK("access moved after unlinking the link", access("moved", F_OK));
    FACT("realpath resolves dir/..", realpath("dir/../moved", buffer) && strcmp(strrchr(buffer, '/'), "/moved") == 0);
    CHECK("realpath missing", realpath("missing", buffer) ? 0 : -1);
    struct statvfs volume;
    CHECK("statvfs", statvfs(".", &volume));
    mkdir("list", 0755);
    write_file("list/b", "");
    write_file("list/a", "");
    mkdir("list/c", 0755);
    DIR *stream = opendir("list");
    char *entries[8];
    int count = 0;
    for (struct dirent *entry; (entry = readdir(stream)) && count < 8;)
        entries[count++] = strdup(entry->d_name);
    closedir(stream);
    qsort(entries, count, sizeof *entries, names);
    printf("%-44s", "directory entries");
    for (int index = 0; index < count; index++) printf(" %s", entries[index]);
    printf("\n");
    mkdir("locked", 0755);
    write_file("locked/file", "x");
    chmod("locked", 0);
    /* EACCES for an unprivileged user; a root user may search anyway, natively and in the host alike. */
    CHECK("stat below an unsearchable directory", stat("locked/file", &metadata));
    CHECK("open below an unsearchable directory", open("locked/file", O_RDONLY));
    chmod("locked", 0755);
    CHECK("symlink to a directory", symlink("list", "dirlink"));
    CHECK("stat through a directory link", stat("dirlink", &metadata));
    FACT("the link's target is a directory", S_ISDIR(metadata.st_mode));
    CHECK("stat of missing/.. (resolved in order)", stat("list/missing/..", &metadata));
    CHECK("stat of a/file/.. (file is not a directory)", stat("list/a/..", &metadata));
    CHECK("stat of dirlink/.. (link followed first)", stat("dirlink/..", &metadata));
    chmod("list", 0300);
    /* EACCES for an unprivileged user, as in the case above. */
    CHECK("opendir of an unreadable directory", opendir("list") ? 0 : -1);
    chmod("list", 0755);
    CHECK("opendir a file", opendir("moved") ? 0 : -1);
    CHECK("opendir missing", opendir("missing") ? 0 : -1);
    /* A trailing slash names a directory and repeated slashes act as one. */
    CHECK("mkdir with a trailing slash", mkdir("slashed/", 0755));
    CHECK("mkdir it again", mkdir("slashed/", 0755));
    CHECK("stat directory with a trailing slash", stat("slashed/", &metadata));
    CHECK("stat file with a trailing slash", stat("moved/", &metadata));
    CHECK("open file with a trailing slash", open("moved/", O_RDONLY));
    CHECK("mkdir with repeated slashes", mkdir("slashed//inner//", 0755));
    CHECK("rmdir with trailing slashes", rmdir("slashed//inner/"));
    CHECK("rmdir with a trailing slash", rmdir("slashed/"));
}

/* Path resolution as Linux does it: a trailing slash follows a final link and needs a directory, a final "." or ".."
 * has a meaning of its own for each call, ".." after a link goes to the link target's parent, and link chains end in
 * ELOOP after 40 links. */
static void paths(void)
{
    struct stat metadata;
    char buffer[PATH_MAX];
    int descriptor;
    mkdir("paths", 0755);
    chdir("paths");
    write_file("file", "abc");
    mkdir("dir", 0755);
    mkdir("dir/sub", 0755);
    symlink("dir", "dirlink");
    symlink("file", "filelink");
    symlink("missing-target", "dangling");
    symlink("loop", "loop");
    symlink("loopb", "loopa");
    symlink("loopa", "loopb");
    CHECK("open a link to itself", open("loop", O_RDONLY));
    CHECK("open a two-link loop", open("loopa", O_RDONLY));
    CHECK("stat a link loop", stat("loop", &metadata));
    CHECK("truncate a link loop", truncate("loop", 0));
    CHECK("access a link loop", access("loop", F_OK));
    CHECK("chdir a link loop", chdir("loop"));
    CHECK("lstat a link loop", lstat("loop", &metadata));
    CHECK("fstat AT_FDCWD", syscall(SYS_fstat, AT_FDCWD, &metadata));
    /* ".." after a link is the parent of its target, through chains of links and links with ".." in them. */
    symlink("dir/sub", "sublink");
    symlink("sublink", "subchain");
    mkdir("a", 0755);
    symlink("../subchain", "a/up");
    write_file("dir/x", "x");
    CHECK("stat a/up/../x (two links, then ..)", stat("a/up/../x", &metadata));
    CHECK("stat subchain/../x", stat("subchain/../x", &metadata));
    CHECK("stat sublink/../../file", stat("sublink/../../file", &metadata));
    symlink("../file", "dir/upfile");
    symlink("dir/upfile", "chain");
    CHECK("stat a link chain with .. in a target", stat("chain", &metadata) == 0 ? (long)metadata.st_size : -1);
    FACT("realpath of the chain is file", realpath("chain", buffer) && strcmp(strrchr(buffer, '/'), "/file") == 0);
    FACT("realpath sublink/.. is dir", realpath("sublink/..", buffer) && strcmp(strrchr(buffer, '/'), "/dir") == 0);
    CHECK("stat loop/../file", stat("loop/../file", &metadata));
    CHECK("stat file/.", stat("file/.", &metadata));
    CHECK("stat file/..", stat("file/..", &metadata));
    CHECK("open file/.", open("file/.", O_RDONLY));
    CHECK("open file/. with O_CREAT", open("file/.", O_WRONLY | O_CREAT, 0644));
    CHECK("open dir/. with O_CREAT", open("dir/.", O_WRONLY | O_CREAT, 0644));
    descriptor = open("dir/..", O_RDONLY);
    CHECK("open dir/..", descriptor >= 0 ? close(descriptor) : -1);
    CHECK("open /dev/null/.", open("/dev/null/.", O_RDONLY));
    CHECK("open /dev/null/", open("/dev/null/", O_RDONLY));
    CHECK("stat /dev/null/", stat("/dev/null/", &metadata));
    /* A final "." or "..": each call has its own error. */
    CHECK("mkdir dir/.", mkdir("dir/.", 0755));
    CHECK("mkdir dir/..", mkdir("dir/..", 0755));
    CHECK("mkdir missing/.", mkdir("missing/.", 0755));
    CHECK("rmdir dir/sub/.", rmdir("dir/sub/."));
    CHECK("rmdir dir/sub/..", rmdir("dir/sub/.."));
    CHECK("rmdir .", rmdir("."));
    CHECK("unlink dir/.", unlink("dir/."));
    CHECK("rename dir/. to new", rename("dir/.", "new"));
    CHECK("rename file to dir/..", rename("file", "dir/.."));
    CHECK("symlink at dir/.", symlink("x", "dir/."));
    CHECK("readlink dir/.", readlink("dir/.", buffer, sizeof buffer));
    /* A trailing slash follows a final link and names a directory. */
    CHECK("open newfile/ with O_CREAT", open("newfile/", O_WRONLY | O_CREAT, 0644));
    CHECK("newfile was not created", access("newfile", F_OK));
    CHECK("open missing/", open("missing/", O_RDONLY));
    CHECK("open filelink/", open("filelink/", O_RDONLY));
    descriptor = open("dirlink/", O_RDONLY);
    CHECK("open dirlink/", descriptor >= 0 ? close(descriptor) : -1);
    CHECK("lstat dirlink/ follows the link", lstat("dirlink/", &metadata) == 0 ? (long)S_ISDIR(metadata.st_mode) : -1);
    CHECK("lstat dangling/", lstat("dangling/", &metadata));
    CHECK("readlink dirlink/", readlink("dirlink/", buffer, sizeof buffer));
    CHECK("access file/", access("file/", F_OK));
    CHECK("chmod file/", chmod("file/", 0644));
    CHECK("truncate file/", truncate("file/", 0));
    CHECK("truncate dirlink", truncate("dirlink", 0));
    CHECK("truncate dangling", truncate("dangling", 0));
    CHECK("mkdir file/", mkdir("file/", 0755));
    CHECK("mkdir dangling/", mkdir("dangling/", 0755));
    CHECK("symlink at newlink/", symlink("x", "newlink/"));
    CHECK("symlink at file/", symlink("x", "file/"));
    CHECK("unlink file/", unlink("file/"));
    CHECK("unlink filelink/", unlink("filelink/"));
    CHECK("unlink dirlink/", unlink("dirlink/"));
    CHECK("unlink dir/", unlink("dir/"));
    CHECK("unlink missing/", unlink("missing/"));
    CHECK("unlinkat with an unknown flag", unlinkat(AT_FDCWD, "file", 1));
    CHECK("rmdir dirlink/", rmdir("dirlink/"));
    CHECK("rename file to new/", rename("file", "new/"));
    CHECK("rename file/ to new", rename("file/", "new"));
    CHECK("rename dirlink/ to new", rename("dirlink/", "new"));
    CHECK("rename dir/sub/ to dir/sub2/", rename("dir/sub/", "dir/sub2/"));
    CHECK("rename dir/sub2 to dir/sub/", rename("dir/sub2", "dir/sub/"));
    /* Opening a dangling link with O_CREAT creates its target; with O_EXCL it is EEXIST. */
    CHECK("open dangling with O_CREAT|O_EXCL", open("dangling", O_WRONLY | O_CREAT | O_EXCL, 0644));
    descriptor = open("dangling", O_WRONLY | O_CREAT, 0644);
    CHECK("open dangling with O_CREAT", descriptor >= 0 ? close(descriptor) : -1);
    CHECK("its target now exists", access("missing-target", F_OK));
    /* Removing or replacing an empty directory needs no permission on it; a full one is ENOTEMPTY whatever its mode. */
    mkdir("locked", 0);
    CHECK("rmdir an empty mode-0000 directory", rmdir("locked"));
    mkdir("moving", 0755);
    write_file("moving/kept", "x");
    mkdir("locked", 0);
    CHECK("rename over an empty mode-0000 directory", rename("moving", "locked"));
    CHECK("the moved directory's file", access("locked/kept", F_OK));
    mkdir("full", 0755);
    write_file("full/kept", "x");
    chmod("full", 0);
    mkdir("moving", 0755);
    CHECK("rename over a full mode-0000 directory", rename("moving", "full"));
    CHECK("rmdir a full mode-0000 directory", rmdir("full"));
    chmod("full", 0755);
    CHECK("the source is still there", access("moving", F_OK));
    write_file("plain", "x");
    CHECK("rename a file over a directory link", rename("plain", "dirlink"));
    CHECK("which replaced the link", lstat("dirlink", &metadata) == 0 ? (long)S_ISREG(metadata.st_mode) : -1);
    chdir("..");
}

/* An O_PATH descriptor names a file without opening it: fstat, fstatfs, fchdir, dup and fcntl's descriptor flags take it,
 * every other call fails with EBADF. With O_NOFOLLOW it names a symbolic link itself. (fchmod and fchown are left out:
 * musl retries them through /proc/self/fd and succeeds, glibc fails with EBADF.) */
static void path_descriptors(void)
{
    struct stat metadata;
    struct statfs volume;
    char buffer[64];
    int count, descriptor;
    mkdir("opath", 0755);
    write_file("opath/file", "abc");
    symlink("file", "opath/link");
    symlink("dir", "opath/dirlink");
    symlink("nowhere", "opath/dangling");
    mkdir("opath/dir", 0755);
    descriptor = open("opath/dangling", O_PATH | O_NOFOLLOW);
    CHECK("O_PATH|O_NOFOLLOW on a dangling link", descriptor >= 0 ? close(descriptor) : -1);
    CHECK("O_PATH|O_NOFOLLOW|O_DIRECTORY on a link", open("opath/dirlink", O_PATH | O_NOFOLLOW | O_DIRECTORY));
    descriptor = open("opath/dirlink", O_PATH | O_NOFOLLOW);
    CHECK("fstat of an O_PATH link is the link", fstat(descriptor, &metadata) == 0 ? (long)S_ISLNK(metadata.st_mode) : -1);
    CHECK("fchdir to an O_PATH link", fchdir(descriptor));
    close(descriptor);
    descriptor = open("opath/dir", O_PATH);
    CHECK("getdents64 on an O_PATH directory", syscall(SYS_getdents64, descriptor, buffer, sizeof buffer));
    CHECK("fstatfs on an O_PATH directory", fstatfs(descriptor, &volume));
    CHECK("fchdir to an O_PATH directory", fchdir(descriptor));
    chdir("../..");
    close(descriptor);
    descriptor = open("opath/file", O_PATH);
    CHECK("fstat on O_PATH", fstat(descriptor, &metadata) == 0 ? (long)metadata.st_size : -1);
    CHECK("read on O_PATH", read(descriptor, buffer, 1));
    CHECK("write on O_PATH", write(descriptor, "x", 1));
    CHECK("lseek on O_PATH", lseek(descriptor, 0, SEEK_SET));
    CHECK("futimens on O_PATH", futimens(descriptor, 0));
    CHECK("fsync on O_PATH", fsync(descriptor));
    CHECK("syncfs on O_PATH", syncfs(descriptor));
    CHECK("ioctl FIONREAD on O_PATH", ioctl(descriptor, FIONREAD, &count));
    CHECK("ftruncate on O_PATH", ftruncate(descriptor, 0));
    CHECK("mmap on O_PATH", mmap(0, 4096, PROT_READ, MAP_PRIVATE, descriptor, 0) == MAP_FAILED ? -1 : 0);
    CHECK("fallocate on O_PATH", fallocate(descriptor, 0, 0, 10));
    CHECK("flock on O_PATH", flock(descriptor, LOCK_SH));
    CHECK("posix_fadvise on O_PATH", -posix_fadvise(descriptor, 0, 0, POSIX_FADV_NORMAL));
    CHECK("fcntl F_GETFL on O_PATH has O_PATH", (fcntl(descriptor, F_GETFL) & O_PATH) != 0);
    CHECK("fcntl F_SETFD on O_PATH", fcntl(descriptor, F_SETFD, FD_CLOEXEC));
    CHECK("fcntl F_SETFL on O_PATH", fcntl(descriptor, F_SETFL, O_NONBLOCK));
    CHECK("fcntl F_SETLK on O_PATH", fcntl(descriptor, F_SETLK, &(struct flock){ .l_type = F_RDLCK }));
    count = dup(descriptor);
    CHECK("dup on O_PATH", count >= 0 ? close(count) : -1);
    close(descriptor);
    CHECK("syncfs on a closed descriptor", syncfs(descriptor));
}

/* A created file or directory gets the requested mode less the program's umask, whatever the host's own umask is. */
static void creation_modes(void)
{
    struct stat metadata;
    mode_t inherited = umask(0);
    close(open("mode-0666", O_WRONLY | O_CREAT, 0666));
    mkdir("mode-0777", 0777);
    umask(077);
    close(open("mode-077", O_WRONLY | O_CREAT, 0666));
    umask(022);
    close(open("mode-022", O_WRONLY | O_CREAT, 0666));
    stat("mode-0666", &metadata);
    printf("%-44s %o\n", "umask 0: open 0666", (unsigned)(metadata.st_mode & 07777));
    stat("mode-0777", &metadata);
    printf("%-44s %o\n", "umask 0: mkdir 0777", (unsigned)(metadata.st_mode & 07777));
    stat("mode-077", &metadata);
    printf("%-44s %o\n", "umask 077: open 0666", (unsigned)(metadata.st_mode & 07777));
    stat("mode-022", &metadata);
    printf("%-44s %o\n", "umask 022: open 0666", (unsigned)(metadata.st_mode & 07777));
    CHECK("umask returns the previous mask", umask(inherited));
}

/* sendfile and copy_file_range, fallocate and fcntl at their limits, the files the host serves itself, and the flags of
 * utimensat, faccessat2 and the chown family. */
static void copies_and_devices(void)
{
    struct stat metadata;
    char buffer[256];
    mkdir("edges", 0755);
    chdir("edges");
    char *data = malloc(61440);
    memset(data, 'q', 61440);
    int source = open("source", O_RDWR | O_CREAT, 0644);
    write(source, data, 20000);
    lseek(source, 0, SEEK_SET);
    int ends[2];
    pipe2(ends, O_NONBLOCK);
    write(ends[1], data, 61440);
    long sent = sendfile(ends[1], source, 0, 20000);
    CHECK("sendfile into a pipe with one page free", sent);
    FACT("the input moved by what was sent", lseek(source, 0, SEEK_CUR) == sent);
    close(ends[0]);
    close(ends[1]);
    free(data);
    loff_t from = 0, to = 10;
    CHECK("copy_file_range overlapping in one file", copy_file_range(source, &from, source, &to, 100, 0));
    from = 0, to = 5000;
    CHECK("copy_file_range apart in one file", copy_file_range(source, &from, source, &to, 100, 0));
    int appended = open("appended", O_WRONLY | O_CREAT | O_APPEND, 0644);
    from = 0;
    CHECK("copy_file_range to O_APPEND", copy_file_range(source, &from, appended, 0, 10, 0));
    off_t offset = 0;
    CHECK("sendfile to O_APPEND", sendfile(appended, source, &offset, 10));
    close(appended);
    int plain = open("plain", O_WRONLY | O_CREAT, 0644);
    from = -1;
    CHECK("copy_file_range at -1, 0 bytes", copy_file_range(source, &from, plain, 0, 0, 0));
    offset = -1;
    CHECK("sendfile at -1, 0 bytes", sendfile(plain, source, &offset, 0));
    close(plain);
    int grown = open("grown", O_RDWR | O_CREAT, 0644);
    CHECK("fallocate past the largest offset", fallocate(grown, 0, LLONG_MAX - 1, 10));
    lseek(grown, 5000, SEEK_SET);
    CHECK("fallocate 0..100", fallocate(grown, 0, 0, 100));
    CHECK("the position stays past the end", lseek(grown, 0, SEEK_CUR));
    close(grown);
    struct rlimit limit;
    getrlimit(RLIMIT_NOFILE, &limit);
    CHECK("F_DUPFD at RLIMIT_NOFILE", fcntl(source, F_DUPFD, (long)limit.rlim_cur));
    int lowest = syscall(SYS_fcntl, source, F_DUPFD, 1L << 40);
    CHECK("F_DUPFD takes an int (2^40 is 0)", lowest >= 0 ? close(lowest) : -1);
    CHECK("F_GETPIPE_SZ on a file", fcntl(source, F_GETPIPE_SZ));
    /* O_TMPFILE is __O_TMPFILE (020000000) with O_DIRECTORY; the bit alone is EINVAL. A full O_TMPFILE open succeeds
     * natively and fails with EOPNOTSUPP in portable mode (docs/user/limitations.md), so it is not compared here. */
    CHECK("open with O_TMPFILE's bit but not O_DIRECTORY", open(".", 020000000 | O_RDWR, 0600));
    /* The identity files are read-only, devices are not executable, and neither is created or opened as a directory. */
    CHECK("open /etc/passwd for writing", open("/etc/passwd", O_WRONLY));
    CHECK("open /etc/passwd for reading and writing", open("/etc/passwd", O_RDWR));
    CHECK("access /etc/passwd W_OK", access("/etc/passwd", W_OK));
    CHECK("access /dev/null W_OK", access("/dev/null", W_OK));
    CHECK("access /dev/null X_OK", access("/dev/null", X_OK));
    CHECK("open /dev/null with O_CREAT|O_EXCL", open("/dev/null", O_WRONLY | O_CREAT | O_EXCL, 0644));
    CHECK("open /dev/null with O_DIRECTORY", open("/dev/null", O_RDONLY | O_DIRECTORY));
    int null = open("/dev/null", O_WRONLY), zero = open("/dev/zero", O_RDONLY);
    CHECK("pwrite to /dev/null", pwrite(null, "abc", 3, 100));
    CHECK("pread from /dev/zero", pread(zero, buffer, 8, 100));
    close(null);
    close(zero);
    /* /dev/stdout and /dev/fd/N name the program's descriptors, so they follow dup2. */
    int saved = dup(1), redirected = open("redirected", O_WRONLY | O_CREAT | O_TRUNC, 0644);
    dup2(redirected, 1);
    int reopened = open("/dev/stdout", O_WRONLY);
    write(reopened, "via /dev/stdout\n", 16);
    close(reopened);
    reopened = open("/dev/fd/1", O_WRONLY | O_APPEND);
    write(reopened, "via /dev/fd/1\n", 14);
    close(reopened);
    int regular = stat("/dev/stdout", &metadata) == 0 && S_ISREG(metadata.st_mode);
    dup2(saved, 1);
    close(saved);
    close(redirected);
    FILE *written = fopen("redirected", "r");
    size_t length = fread(buffer, 1, sizeof buffer - 1, written);
    buffer[length] = 0;
    fclose(written);
    FACT("/dev/stdout and /dev/fd/1 after dup2", strcmp(buffer, "via /dev/stdout\nvia /dev/fd/1\n") == 0);
    FACT("stat /dev/stdout after dup2 is the file", regular);
    CHECK("open /dev/fd/ of a closed descriptor", open("/dev/fd/99", O_RDONLY));
    /* utimensat: AT_SYMLINK_NOFOLLOW sets the link's own times, and a bad time changes neither. */
    write_file("timed", "x");
    symlink("timed", "timedlink");
    struct timespec times[2] = {{1000, 0}, {2000, 0}};
    CHECK("utimensat AT_SYMLINK_NOFOLLOW", utimensat(AT_FDCWD, "timedlink", times, AT_SYMLINK_NOFOLLOW));
    lstat("timedlink", &metadata);
    CHECK("the link's modification time", metadata.st_mtime);
    stat("timed", &metadata);
    FACT("the target's is unchanged", metadata.st_mtime != 2000);
    CHECK("utimensat with an unknown flag", utimensat(AT_FDCWD, "timed", times, 0x4));
    struct timespec bad[2] = {{3000, 0}, {4000, 2000000000}};
    CHECK("utimensat with a bad modification time", utimensat(AT_FDCWD, "timed", bad, 0));
    stat("timed", &metadata);
    FACT("the access time is unchanged", metadata.st_atime != 3000);
    /* faccessat2 and the chown family follow links or not as asked, take AT_EMPTY_PATH, and refuse other flags. */
    symlink("nowhere", "dangling");
    symlink("loop", "loop");
    CHECK("faccessat2 AT_SYMLINK_NOFOLLOW, dangling", syscall(SYS_faccessat2, AT_FDCWD, "dangling", F_OK, AT_SYMLINK_NOFOLLOW));
    CHECK("faccessat2 with an unknown flag", syscall(SYS_faccessat2, AT_FDCWD, "timed", F_OK, 0x4));
    CHECK("faccessat2 AT_EMPTY_PATH", syscall(SYS_faccessat2, source, "", R_OK, AT_EMPTY_PATH));
    CHECK("chown of a dangling link", chown("dangling", -1, -1));
    CHECK("lchown of a dangling link", lchown("dangling", -1, -1));
    CHECK("chown of a link loop", chown("loop", -1, -1));
    CHECK("lchown of a link loop", lchown("loop", -1, -1));
    CHECK("fchownat AT_SYMLINK_NOFOLLOW, dangling", fchownat(AT_FDCWD, "dangling", -1, -1, AT_SYMLINK_NOFOLLOW));
    CHECK("fchownat with an unknown flag", fchownat(AT_FDCWD, "timed", -1, -1, 0x4));
    CHECK("fchownat AT_EMPTY_PATH", fchownat(source, "", -1, -1, AT_EMPTY_PATH));
    int unlinked = open("gone", O_RDWR | O_CREAT, 0644);
    unlink("gone");
    CHECK("fchown of an unlinked file", fchown(unlinked, -1, -1));
    struct statfs volume;
    CHECK("fstatfs of an unlinked file", fstatfs(unlinked, &volume));
    close(unlinked);
    close(source);
    chdir("..");
}

/* Two libc ports: fdopen refuses an empty mode, and fegetenv stores the environment it reports. */
static void libc_ports(void)
{
    int descriptor = open("/dev/null", O_RDONLY);
    errno = 0;
    FILE *stream = fdopen(descriptor, "");
    printf("%-44s %s %s\n", "fdopen with an empty mode", stream ? "stream" : "null", name(errno));
    if (stream) fclose(stream); else close(descriptor);
    errno = 0;
    stream = fopen("empty-mode", "");
    printf("%-44s %s %s\n", "fopen with an empty mode", stream ? "stream" : "null", name(errno));
    if (stream) fclose(stream);
    FACT("fopen with an empty mode creates no file", access("empty-mode", F_OK) != 0);
    char buffer[16];
    errno = 0;
    stream = fmemopen(buffer, sizeof buffer, "");
    printf("%-44s %s %s\n", "fmemopen with an empty mode", stream ? "stream" : "null", name(errno));
    if (stream) fclose(stream);
    errno = 0;
    stream = fopencookie(0, "", (cookie_io_functions_t){ 0 });
    printf("%-44s %s %s\n", "fopencookie with an empty mode", stream ? "stream" : "null", name(errno));
    if (stream) fclose(stream);
    fenv_t first, second;
    memset(&first, 0xa5, sizeof first);
    memset(&second, 0x5a, sizeof second);
    CHECK("fegetenv", fegetenv(&first));
    fegetenv(&second);
    printf("%-44s %#x %#x\n", "fegetenv control word and MXCSR", first.__control_word, first.__mxcsr);
    FACT("fegetenv twice stores the same", first.__control_word == second.__control_word &&
        first.__mxcsr == second.__mxcsr && first.__status_word == second.__status_word);
    CHECK("fesetenv what fegetenv stored", fesetenv(&first));
}

static void memory(void)
{
    char *anonymous = mmap(0, 1 << 20, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    FACT("anonymous mapping", anonymous != MAP_FAILED);
    FACT("anonymous memory is zeroed", anonymous[12345] == 0);
    anonymous[0] = 1;
    anonymous[(1 << 20) - 1] = 2;
    CHECK("munmap middle pages", munmap(anonymous + 4096 * 8, 4096 * 4));
    CHECK("mprotect", mprotect(anonymous, 4096, PROT_READ));
    CHECK("madvise", madvise(anonymous, 4096, MADV_DONTNEED));
    CHECK("munmap the rest", munmap(anonymous, 1 << 20));
    CHECK("mmap zero length", mmap(0, 0, PROT_READ, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0) == MAP_FAILED ? -1 : 0);
    CHECK("mmap bad descriptor", mmap(0, 4096, PROT_READ, MAP_PRIVATE, 99, 0) == MAP_FAILED ? -1 : 0);
    write_file("mapped", "0123456789");
    int descriptor = open("mapped", O_RDWR);
    char *view = mmap(0, 10, PROT_READ | PROT_WRITE, MAP_PRIVATE, descriptor, 0);
    FACT("private file mapping reads the file", view != MAP_FAILED && memcmp(view, "0123456789", 10) == 0);
    view[0] = 'X';
    munmap(view, 10);
    char buffer[10];
    pread(descriptor, buffer, 10, 0);
    FACT("private changes stay private", buffer[0] == '0');
    view = mmap(0, 10, PROT_READ | PROT_WRITE, MAP_SHARED, descriptor, 0);
    view[1] = 'Y';
    CHECK("msync", msync(view, 10, MS_SYNC));
    pread(descriptor, buffer, 10, 0);
    FACT("shared changes reach the file", buffer[1] == 'Y');
    view[2] = 'Z';
    munmap(view, 10);
    pread(descriptor, buffer, 10, 0);
    FACT("shared changes written at munmap", buffer[2] == 'Z');
    close(descriptor);
}

static volatile sig_atomic_t received;
static void handler(int signal) { received = signal; }

static void process(void)
{
    FACT("getpid positive", getpid() > 0);
    FACT("getppid positive", getppid() > 0);
    CHECK("kill self with signal 0", kill(getpid(), 0));
    struct sigaction action = {0};
    action.sa_handler = handler;
    CHECK("sigaction SIGUSR1", sigaction(SIGUSR1, &action, 0));
    CHECK("raise SIGUSR1", raise(SIGUSR1));
    CHECK("handler ran", received);
    CHECK("sigaction SIGKILL", sigaction(SIGKILL, &action, 0));
    signal(SIGUSR2, SIG_IGN);
    CHECK("raise ignored SIGUSR2", raise(SIGUSR2));
    sigset_t blocked, previous;
    sigemptyset(&blocked);
    sigaddset(&blocked, SIGUSR1);
    CHECK("sigprocmask block SIGUSR1", sigprocmask(SIG_BLOCK, &blocked, &previous));
    sigprocmask(SIG_SETMASK, 0, &previous);
    FACT("SIGUSR1 reported blocked", sigismember(&previous, SIGUSR1));
    sigprocmask(SIG_UNBLOCK, &blocked, 0);
    int status = system("exit 3");
    FACT("system exit status 3", WIFEXITED(status) && WEXITSTATUS(status) == 3);
    FACT("system reports a shell", system(0) != 0);
    FILE *command = popen("echo hello from a child", "r");
    char line[64] = "";
    FACT("popen read", command && fgets(line, sizeof line, command) && strcmp(line, "hello from a child\n") == 0);
    CHECK("pclose status", pclose(command));
    command = popen("cat > popen.txt", "w");
    fputs("written through popen\n", command);
    CHECK("pclose writer", pclose(command));
    FILE *result = fopen("popen.txt", "r");
    FACT("popen writer output", result && fgets(line, sizeof line, result) && strcmp(line, "written through popen\n") == 0);
    if (result) fclose(result);
    pid_t child;
    char *arguments[] = {"sh", "-c", "exit 7", 0};
    CHECK("posix_spawn", posix_spawn(&child, "/bin/sh", 0, 0, arguments, environ));
    CHECK("waitpid child", waitpid(child, &status, 0) == child ? 0 : -1);
    FACT("child exit status 7", WIFEXITED(status) && WEXITSTATUS(status) == 7);
    CHECK("waitpid without children", waitpid(-1, &status, WNOHANG));
    char *missing[] = {"missing-program", 0};
    CHECK("posix_spawnp missing program", posix_spawnp(&child, "llvmnet-missing-program", 0, 0, missing, environ));
    struct rlimit limit;
    CHECK("getrlimit RLIMIT_NOFILE", getrlimit(RLIMIT_NOFILE, &limit));
    struct utsname host;
    CHECK("uname", uname(&host));
    FACT("uname sysname", host.sysname[0] != 0);
    char hostname[256];
    CHECK("gethostname", gethostname(hostname, sizeof hostname));
    FACT("getpwuid of the current user", getpwuid(getuid()) != 0);
    FACT("sysconf processors", sysconf(_SC_NPROCESSORS_ONLN) > 0);
    CHECK("sysconf page size", sysconf(_SC_PAGESIZE));
    unsigned char random[16];
    CHECK("getrandom", getrandom(random, sizeof random, 0));
}

/* ppoll and pselect wait with the signal mask they are given: a pending signal it unblocks ends the call with EINTR after
 * its handler ran, unless a descriptor is ready, and the thread's own mask is back afterwards. select checks every
 * descriptor before it changes the sets. */
static void masked_waits(void)
{
    int ends[2], other[2];
    pipe(ends);
    pipe(other);
    struct sigaction action = {0};
    action.sa_handler = handler;
    sigaction(SIGUSR1, &action, 0);
    sigset_t blocked, empty, current, pending;
    sigemptyset(&blocked);
    sigaddset(&blocked, SIGUSR1);
    sigemptyset(&empty);
    sigprocmask(SIG_BLOCK, &blocked, 0);
    received = 0;
    raise(SIGUSR1);
    struct timespec zero = {0, 0};
    struct pollfd entry = { .fd = ends[0], .events = POLLIN };
    CHECK("ppoll with a mask that blocks the pending signal", ppoll(&entry, 1, &zero, &blocked));
    CHECK("its handler has not run", received);
    write(other[1], "x", 1);
    struct pollfd ready = { .fd = other[0], .events = POLLIN };
    CHECK("ppoll unblocking it with a ready descriptor", ppoll(&ready, 1, &zero, &empty));
    sigpending(&pending);
    FACT("the signal is still pending", sigismember(&pending, SIGUSR1));
    CHECK("ppoll unblocking it", ppoll(&entry, 1, &zero, &empty));
    CHECK("its handler ran", received);
    sigprocmask(SIG_SETMASK, 0, &current);
    FACT("SIGUSR1 is blocked again after ppoll", sigismember(&current, SIGUSR1));
    CHECK("ppoll with a 4-byte mask", syscall(SYS_ppoll, &entry, 1, &zero, &empty, 4));
    received = 0;
    raise(SIGUSR1);
    fd_set readable;
    FD_ZERO(&readable);
    FD_SET(ends[0], &readable);
    CHECK("pselect unblocking a pending signal", pselect(ends[0] + 1, &readable, 0, 0, &zero, &empty));
    CHECK("its handler ran", received);
    sigprocmask(SIG_SETMASK, 0, &current);
    FACT("SIGUSR1 is blocked again after pselect", sigismember(&current, SIGUSR1));
    sigprocmask(SIG_UNBLOCK, &blocked, 0);
    signal(SIGUSR1, SIG_DFL);
    /* A closed descriptor after an open one: EBADF, and the open one stays in the set. */
    int closed = other[1] + 1;
    close(dup2(ends[0], closed));
    fd_set readers, writers, exceptions;
    FD_ZERO(&readers);
    FD_ZERO(&writers);
    FD_ZERO(&exceptions);
    FD_SET(ends[0], &readers);
    FD_SET(closed, &readers);
    FD_SET(ends[1], &writers);
    FD_SET(ends[0], &exceptions);
    struct timeval none = {0, 0};
    CHECK("select with a closed descriptor", select(closed + 1, &readers, &writers, &exceptions, &none));
    FACT("the sets are unchanged", FD_ISSET(ends[0], &readers) && FD_ISSET(closed, &readers) && FD_ISSET(ends[1], &writers) && FD_ISSET(ends[0], &exceptions));
    FD_CLR(closed, &readers);
    CHECK("select on a writable pipe", select(closed + 1, &readers, &writers, &exceptions, &none));
    FACT("only the writer is set", !FD_ISSET(ends[0], &readers) && FD_ISSET(ends[1], &writers) && !FD_ISSET(ends[0], &exceptions));
    close(ends[0]);
    close(ends[1]);
    close(other[0]);
    close(other[1]);
}

/* getdents64 and lseek on one directory descriptor from two threads at once. */
static volatile int listing_over;
static int listed_directory;

static void *rewind_listing(void *argument)
{
    (void)argument;
    while (!listing_over) lseek(listed_directory, 0, SEEK_SET);
    return 0;
}

static void shared_listing(void)
{
    char entry[32], buffer[256];
    mkdir("listed", 0755);
    for (int index = 0; index < 100; index++) {
        snprintf(entry, sizeof entry, "listed/f%03d", index);
        close(open(entry, O_CREAT | O_WRONLY, 0644));
    }
    listed_directory = open("listed", O_RDONLY | O_DIRECTORY);
    pthread_t thread;
    pthread_create(&thread, 0, rewind_listing, 0);
    long failures = 0;
    for (int round = 0; round < 50000; round++) failures += syscall(SYS_getdents64, listed_directory, buffer, sizeof buffer) < 0;
    listing_over = 1;
    pthread_join(thread, 0);
    close(listed_directory);
    CHECK("getdents64 while another thread rewinds", failures);
}

static long long nanoseconds(void)
{
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return now.tv_sec * 1000000000LL + now.tv_nsec;
}

/* A timed wait or sleep lasts at least its timeout: libc++'s condition_variable::wait_for reports an early return as
 * no timeout, so a caller waiting for the timeout never gets it. Fractions of a millisecond expose rounding. */
static void timed_waits(void)
{
    pthread_mutex_t mutex = PTHREAD_MUTEX_INITIALIZER;
    pthread_condattr_t attributes;
    pthread_cond_t condition;
    pthread_condattr_init(&attributes);
    pthread_condattr_setclock(&attributes, CLOCK_MONOTONIC);
    pthread_cond_init(&condition, &attributes);
    int early_waits = 0, early_sleeps = 0, timeouts = 0;
    pthread_mutex_lock(&mutex);
    for (int round = 0; round < 10; round++) {
        long long deadline = nanoseconds() + 7300000 + round * 100000;
        struct timespec until = {deadline / 1000000000, deadline % 1000000000};
        if (pthread_cond_timedwait(&condition, &mutex, &until) == ETIMEDOUT) timeouts++;
        if (nanoseconds() < deadline) early_waits++;
        long long start = nanoseconds();
        struct timespec pause = {0, 1300000 + round * 100000};
        nanosleep(&pause, 0);
        if (nanoseconds() - start < pause.tv_nsec) early_sleeps++;
    }
    pthread_mutex_unlock(&mutex);
    printf("%-44s %d of 10\n", "timed condition waits that time out", timeouts);
    FACT("no timed condition wait ends early", early_waits == 0);
    FACT("no nanosleep ends early", early_sleeps == 0);
}

static void clocks(void)
{
    struct timespec first, second;
    CHECK("clock_gettime MONOTONIC", clock_gettime(CLOCK_MONOTONIC, &first));
    struct timespec pause = {0, 2000000};
    CHECK("nanosleep 2 ms", nanosleep(&pause, 0));
    clock_gettime(CLOCK_MONOTONIC, &second);
    FACT("monotonic clock advanced 2 ms", (second.tv_sec - first.tv_sec) * 1000000000L + second.tv_nsec - first.tv_nsec >= 2000000);
    CHECK("clock_gettime bad clock", clock_gettime(99, &first));
    struct timespec negative = {-1, 0};
    CHECK("nanosleep negative", nanosleep(&negative, 0));
    /* Times before 1970 (review 1.90): stat reports them with tv_nsec in [0, 10^9), so they can be set again. */
    write_file("old", "");
    struct timespec before_epoch[2] = {{-100, 250000000}, {-100, 250000000}};
    CHECK("utimensat before 1970", utimensat(AT_FDCWD, "old", before_epoch, 0));
    struct stat metadata;
    stat("old", &metadata);
    printf("%-44s %ld %ld\n", "stat modification time before 1970", (long)metadata.st_mtim.tv_sec, (long)metadata.st_mtim.tv_nsec);
    struct timespec reported[2] = {metadata.st_atim, metadata.st_mtim};
    CHECK("utimensat with the times stat reported", utimensat(AT_FDCWD, "old", reported, 0));
    unlink("old");
    /* Timeouts beyond the host's TimeSpan (review 1.90) wait without limit instead of failing. */
    int ends[2];
    pipe(ends);
    write(ends[1], "x", 1);
    struct pollfd ready = {ends[0], POLLIN, 0};
    struct timespec ages = {922337203686L, 0};
    CHECK("ppoll with a timeout of 29000 years", ppoll(&ready, 1, &ages, 0));
    fd_set readable;
    FD_ZERO(&readable);
    FD_SET(ends[0], &readable);
    struct timeval eons = {9223372036854775L, 0};
    CHECK("select with a timeout of 290000 years", select(ends[0] + 1, &readable, 0, 0, &eons));
    close(ends[0]);
    close(ends[1]);
    CHECK("clock_gettime PROCESS_CPUTIME_ID", clock_gettime(CLOCK_PROCESS_CPUTIME_ID, &first));
    CHECK("clock_gettime THREAD_CPUTIME_ID", clock_gettime(CLOCK_THREAD_CPUTIME_ID, &first));
    struct timeval now;
    CHECK("gettimeofday", gettimeofday(&now, 0));
    FACT("time agrees with gettimeofday", labs(time(0) - now.tv_sec) <= 1);
    time_t moment = 1700000000;
    char text[64];
    setenv("TZ", "EST5EDT,M3.2.0,M11.1.0", 1);
    tzset();
    strftime(text, sizeof text, "%Y-%m-%d %H:%M:%S %Z", localtime(&moment));
    printf("%-44s %s\n", "localtime with a POSIX TZ rule", text);
    timed_waits();
    if (access("/usr/share/zoneinfo/Europe/Berlin", F_OK) == 0) {
        setenv("TZ", "Europe/Berlin", 1);
        tzset();
        moment = 1690000000;
        strftime(text, sizeof text, "%Y-%m-%d %H:%M:%S %Z", localtime(&moment));
        printf("%-44s %s\n", "localtime with zoneinfo", text);
    }
}

/* Dynamic loading of a library nobody provides: natively the loader finds no file, in portable mode no native extension
 * serves the name (tests/extensions.sh covers the libraries one does). The messages differ; both name what failed. */
static void loading(void)
{
    FACT("dlopen of a missing library fails", dlopen("libllvmnet-no-such-library.so.1", RTLD_NOW) == 0);
    const char *error = dlerror();
    FACT("dlerror names the library", error && strstr(error, "libllvmnet-no-such-library.so.1"));
    FACT("dlerror is cleared by reading it", dlerror() == 0);
    FACT("dlopen by path, RTLD_LAZY | RTLD_GLOBAL", dlopen("/nonexistent/libllvmnet-no-such-library.so.1", RTLD_LAZY | RTLD_GLOBAL) == 0);
    error = dlerror();
    FACT("dlerror names the path", error && strstr(error, "/nonexistent/libllvmnet-no-such-library.so.1"));
    FACT("dlsym RTLD_DEFAULT of a missing symbol", dlsym(RTLD_DEFAULT, "llvmnet_no_such_symbol") == 0);
    error = dlerror();
    FACT("dlerror names the symbol", error && strstr(error, "llvmnet_no_such_symbol"));
    FACT("dlerror without an error", dlerror() == 0);
}

int main(void)
{
    setvbuf(stdout, 0, _IONBF, 0);
    files();
    pipes();
    vectors();
    concurrent_descriptors();
    filesystem();
    paths();
    path_descriptors();
    creation_modes();
    copies_and_devices();
    libc_ports();
    memory();
    process();
    masked_waits();
    shared_listing();
    clocks();
    loading();
    return 0;
}
