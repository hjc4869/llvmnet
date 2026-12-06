/* The portable host layer's threads, signals, processes and memory (LC-34). Each check is one run, named by the first
 * argument, because some end the process and some hung before their fix: tests/host-threads.sh runs each with a time
 * limit and compares its output and exit status with a native build. */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <pthread.h>
#include <sched.h>
#include <setjmp.h>
#include <signal.h>
#include <spawn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

extern char **environ;

static void pause_ms(long milliseconds)
{
    struct timespec wait = {milliseconds / 1000, milliseconds % 1000 * 1000000};
    nanosleep(&wait, 0);
}

/* review 1.68: pthread_exit on the main thread while another thread runs; the process ends when that thread exits. */
static void *late_worker(void *unused)
{
    pause_ms(200);
    printf("worker done\n");
    fflush(stdout);
    return 0;
}

static int main_exit(void)
{
    pthread_t thread;
    pthread_create(&thread, 0, late_worker, 0);
    printf("main exits\n");
    fflush(stdout);
    pthread_exit(0);
}

/* review 1.68: pthread_create with explicit scheduling whose policy cannot be set returns instead of hanging. */
static void *noop(void *unused) { return 0; }

static int explicit_sched(void)
{
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setinheritsched(&attr, PTHREAD_EXPLICIT_SCHED);
    pthread_attr_setschedpolicy(&attr, SCHED_FIFO);
    struct sched_param param = {.sched_priority = 1};
    pthread_attr_setschedparam(&attr, &param);
    pthread_t thread;
    if (pthread_create(&thread, &attr, noop, 0) == 0) pthread_join(thread, 0);
    printf("explicit scheduling returned\n");
    /* The thread list lock is free again: another thread starts and joins. */
    if (pthread_create(&thread, 0, noop, 0) == 0 && pthread_join(thread, 0) == 0) printf("next thread joined\n");
    return 0;
}

/* review 1.69: several threads contend for a priority-inheritance mutex; every waiter is woken in turn. */
static pthread_mutex_t pi_mutex;
static long pi_counter;

static void *pi_worker(void *unused)
{
    for (int round = 0; round < 2000; round++) {
        pthread_mutex_lock(&pi_mutex);
        pi_counter++;
        if (round % 64 == 0) sched_yield();
        pthread_mutex_unlock(&pi_mutex);
    }
    return 0;
}

static int pi_mutex_test(void)
{
    pthread_mutexattr_t attr;
    pthread_mutexattr_init(&attr);
    pthread_mutexattr_setprotocol(&attr, PTHREAD_PRIO_INHERIT);
    pthread_mutex_init(&pi_mutex, &attr);
    pthread_t threads[6];
    for (int index = 0; index < 6; index++) pthread_create(&threads[index], 0, pi_worker, 0);
    for (int index = 0; index < 6; index++) pthread_join(threads[index], 0);
    printf("priority-inheritance counter %ld\n", pi_counter);
    return 0;
}

/* review 1.71: the fast 16- and 32-bit types are 64-bit, and their format macros say so. */
static int fast_formats(void)
{
    int_fast32_t value = -1;
    uint_fast16_t unsigned_value = 0;
    printf("sizes %zu %zu\n", sizeof value, sizeof unsigned_value);
    if (sscanf("42 7", "%" SCNdFAST32 " %" SCNuFAST16, &value, &unsigned_value) == 2)
        printf("scanned %" PRIdFAST32 " %" PRIuFAST16 "\n", value, unsigned_value);
    value = INT_FAST32_MAX;
    printf("max %" PRIdFAST32 " %" PRIxFAST32 " %" PRIoFAST16 " %" PRIXFAST16 " %" PRIiFAST32 "\n",
           value, (int_fast32_t)0x123456789, (uint_fast16_t)8, (uint_fast16_t)0xabcdef, (int_fast32_t)-5);
    int_fast16_t small = 0;
    sscanf("-9000000000", "%" SCNiFAST16, &small);
    printf("wide %" PRIdFAST16 "\n", small);
    return 0;
}

/* review 1.73: a signal sent from outside while the main thread blocks it stays pending until it is unblocked. */
static volatile sig_atomic_t external_count;
static void count_signal(int signal) { external_count++; }

static int external_mask(void)
{
    struct sigaction action = {0};
    action.sa_handler = count_signal;
    sigaction(SIGTERM, &action, 0);
    sigset_t set;
    sigemptyset(&set);
    sigaddset(&set, SIGTERM);
    sigprocmask(SIG_BLOCK, &set, 0);
    printf("ready\n");
    fflush(stdout);
    sigset_t pending;
    for (int tick = 0; tick < 1000; tick++) {
        sigpending(&pending);
        if (sigismember(&pending, SIGTERM)) break;
        pause_ms(10);
    }
    printf("while blocked: handled %d, pending %d\n", (int)external_count, sigismember(&pending, SIGTERM));
    sigprocmask(SIG_UNBLOCK, &set, 0);
    printf("after unblocking: handled %d\n", (int)external_count);
    return 0;
}

/* review 1.73: a blocked signal from outside with the default action stays pending, and ignoring it discards it. */
static int external_default(void)
{
    sigset_t set;
    sigemptyset(&set);
    sigaddset(&set, SIGTERM);
    sigprocmask(SIG_BLOCK, &set, 0);
    printf("ready\n");
    fflush(stdout);
    sigset_t pending;
    for (int tick = 0; tick < 1000; tick++) {
        sigpending(&pending);
        if (sigismember(&pending, SIGTERM)) break;
        pause_ms(10);
    }
    printf("while blocked: pending %d\n", sigismember(&pending, SIGTERM));
    signal(SIGTERM, SIG_IGN);
    sigpending(&pending);
    printf("after ignoring: pending %d\n", sigismember(&pending, SIGTERM));
    sigprocmask(SIG_UNBLOCK, &set, 0);
    printf("survived\n");
    return 0;
}

/* review 1.63: a thread's thread-local storage is released when it exits, so the peak memory stays bounded. */
static _Thread_local char tls_block[4 << 20];

static void *touch_tls(void *unused)
{
    memset(tls_block, 1, sizeof tls_block);
    return &tls_block[sizeof tls_block - 1];
}

static long peak_kilobytes(void)
{
    struct rusage usage;
    getrusage(RUSAGE_SELF, &usage);
    return usage.ru_maxrss;
}

static int tls_release(void)
{
    pthread_t thread;
    pthread_create(&thread, 0, touch_tls, 0);
    pthread_join(thread, 0);
    long before = peak_kilobytes();
    for (int round = 0; round < 64; round++) {
        pthread_create(&thread, 0, touch_tls, 0);
        pthread_join(thread, 0);
    }
    long grown = peak_kilobytes() - before;
    printf("thread-local storage released: %s\n", grown < 100 * 1024 ? "yes" : "no");
    if (grown >= 100 * 1024) fprintf(stderr, "peak grew by %ld KiB\n", grown);
    return 0;
}

/* review 1.77: leaving a handler with siglongjmp restores the mask sigsetjmp saved; with longjmp, which saves none,
 * the handler's mask stays. */
static sigjmp_buf signal_jump;
static jmp_buf plain_jump;
static void signal_jump_handler(int signal) { siglongjmp(signal_jump, 1); }
static void plain_jump_handler(int signal) { longjmp(plain_jump, 1); }

static void show_mask(const char *when)
{
    sigset_t current;
    sigprocmask(SIG_SETMASK, 0, &current);
    printf("%s: SIGUSR1 %d, SIGUSR2 %d\n", when, sigismember(&current, SIGUSR1), sigismember(&current, SIGUSR2));
}

static int longjmp_mask(void)
{
    sigset_t none, usr2;
    sigemptyset(&none);
    sigemptyset(&usr2);
    sigaddset(&usr2, SIGUSR2);
    sigprocmask(SIG_SETMASK, &usr2, 0);
    signal(SIGUSR1, signal_jump_handler);
    if (!sigsetjmp(signal_jump, 1)) {
        sigprocmask(SIG_SETMASK, &none, 0);
        raise(SIGUSR1);
        printf("not reached\n");
    }
    show_mask("after siglongjmp");
    sigprocmask(SIG_SETMASK, &none, 0);
    signal(SIGUSR1, plain_jump_handler);
    if (!_setjmp(plain_jump)) {
        raise(SIGUSR1);
        printf("not reached\n");
    }
    show_mask("after longjmp");
    return 0;
}

/* A file's contents on one line, or "missing". */
static void show_file(const char *label, const char *path)
{
    char text[128] = {0};
    int fd = open(path, O_RDONLY);
    if (fd < 0) {
        printf("%s: missing\n", label);
        return;
    }
    ssize_t length = read(fd, text, sizeof text - 1);
    close(fd);
    while (length > 0 && text[length - 1] == '\n') text[--length] = 0;
    for (char *c = text; *c; c++)
        if (*c == '\n') *c = '|';
    printf("%s: %s\n", label, text);
}

static int spawn_wait(pid_t pid)
{
    int status = -1;
    if (waitpid(pid, &status, 0) != pid) return -1;
    return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}

/* Starts sh -c script with the file actions; the exit status, or 1000 + the error posix_spawn returned. */
static int run_shell(const char *script, posix_spawn_file_actions_t *actions)
{
    char *args[] = {"sh", "-c", (char *)script, 0};
    pid_t pid;
    int error = posix_spawn(&pid, "/bin/sh", actions, 0, args, environ);
    return error ? 1000 + error : spawn_wait(pid);
}

/* review 1.78: a child whose standard input is a pipe the parent keeps open is reaped when it exits. */
static int spawn_stdin_pipe(void)
{
    int ends[2];
    pipe(ends);
    posix_spawn_file_actions_t actions;
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_adddup2(&actions, ends[0], 0);
    int status = run_shell("exit 3", &actions);
    printf("child with an open input pipe: status %d\n", status);
    close(ends[0]);
    close(ends[1]);
    return 0;
}

/* review 1.78: each child is reaped once, and waitpid(-1) returns the child that exits first, also one started later. */
static pid_t waited[2];
static int wait_errors[2];

static void *wait_for(void *argument)
{
    long index = (long)argument;
    int status;
    pid_t pid = waitpid(index == 2 ? -1 : waited[0], &status, 0);
    if (index == 2) {
        waited[1] = pid;
        wait_errors[1] = WIFEXITED(status) ? WEXITSTATUS(status) : -1;
    } else if (pid < 0) {
        wait_errors[index] = errno;
    }
    return 0;
}

static int spawn_wait_test(void)
{
    char *quick[] = {"sh", "-c", "sleep 0.3", 0}, *slow[] = {"sh", "-c", "sleep 2", 0}, *late[] = {"sh", "-c", "exit 7", 0};
    pthread_t threads[2];
    posix_spawn(&waited[0], "/bin/sh", 0, 0, quick, environ);
    pthread_create(&threads[0], 0, wait_for, (void *)0);
    pthread_create(&threads[1], 0, wait_for, (void *)1);
    pthread_join(threads[0], 0);
    pthread_join(threads[1], 0);
    printf("two waits for one child: %s\n", wait_errors[0] + wait_errors[1] == ECHILD ? "one reaped it, one ECHILD" : "wrong");
    pid_t first, second;
    posix_spawn(&first, "/bin/sh", 0, 0, slow, environ);
    pthread_create(&threads[0], 0, wait_for, (void *)2);
    pause_ms(300);
    posix_spawn(&second, "/bin/sh", 0, 0, late, environ);
    pthread_join(threads[0], 0);
    printf("waitpid(-1) reaped the later child first: %s, status %d\n", waited[1] == second ? "yes" : "no", wait_errors[1]);
    printf("the earlier child: status %d\n", spawn_wait(first));
    int status;
    printf("no children left: %s\n", waitpid(-1, &status, WNOHANG) < 0 && errno == ECHILD ? "ECHILD" : "wrong");
    return 0;
}

/* review 1.78 and 1.79: file actions in order, against the child's view of its descriptors. */
static int spawn_actions(void)
{
    posix_spawn_file_actions_t actions;
    /* Standard error duplicated from the first file, then standard output replaced: the first file stays open. */
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addopen(&actions, 1, "first.txt", O_WRONLY | O_CREAT | O_TRUNC, 0644);
    posix_spawn_file_actions_adddup2(&actions, 1, 2);
    posix_spawn_file_actions_addopen(&actions, 1, "second.txt", O_WRONLY | O_CREAT | O_TRUNC, 0644);
    printf("open, dup2, open: status %d\n", run_shell("echo out; echo err >&2", &actions));
    posix_spawn_file_actions_destroy(&actions);
    show_file("  first.txt", "first.txt");
    show_file("  second.txt", "second.txt");
    /* A relative path opens in the directory an earlier chdir action chose. */
    mkdir("sub", 0755);
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addchdir_np(&actions, "sub");
    posix_spawn_file_actions_addopen(&actions, 1, "inside.txt", O_WRONLY | O_CREAT | O_TRUNC, 0644);
    printf("chdir, open: status %d\n", run_shell("echo inside", &actions));
    posix_spawn_file_actions_destroy(&actions);
    show_file("  sub/inside.txt", "sub/inside.txt");
    /* dup2 from a descriptor an earlier action closed fails with EBADF. */
    int spare = open("/dev/null", O_RDONLY);
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addclose(&actions, spare);
    posix_spawn_file_actions_adddup2(&actions, spare, 1);
    printf("close, dup2 from it: status %d\n", run_shell("echo unreachable", &actions));
    posix_spawn_file_actions_destroy(&actions);
    close(spare);
    /* Standard output on a read-only file: the child's write fails, the parent carries on. */
    close(open("readonly.txt", O_WRONLY | O_CREAT | O_TRUNC, 0644));
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addopen(&actions, 1, "readonly.txt", O_RDONLY, 0);
    printf("output to a read-only file: status %d\n", run_shell("echo lost 2>/dev/null; exit 4", &actions));
    posix_spawn_file_actions_destroy(&actions);
    /* An empty argument vector. */
    char *none[] = {0};
    pid_t pid;
    int error = posix_spawn(&pid, "/bin/true", 0, 0, none, environ);
    printf("empty argv: %s\n", error ? strerror(error) : spawn_wait(pid) == 0 ? "status 0" : "failed");
    /* With standard input closed: the child inherits it closed, and a file opened for standard output does not take its place. */
    close(0);
    printf("closed input: status %d\n", run_shell("exit 5", 0));
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_addopen(&actions, 1, "third.txt", O_WRONLY | O_CREAT | O_TRUNC, 0644);
    printf("closed input, open output: status %d\n", run_shell("echo third", &actions));
    posix_spawn_file_actions_destroy(&actions);
    show_file("  third.txt", "third.txt");
    printf("parent's input still closed: %s\n", fcntl(0, F_GETFD) < 0 ? "yes" : "no");
    return 0;
}

/* review 4.12: pthread_cancel on a thread with cancellation disabled does not interrupt its later blocking calls. */
static int cancel_pipe[2];
static volatile int cancel_stage;

static void *cancel_disabled_worker(void *unused)
{
    pthread_setcancelstate(PTHREAD_CANCEL_DISABLE, 0);
    cancel_stage = 1;
    while (cancel_stage != 2) sched_yield();
    char byte;
    ssize_t got = read(cancel_pipe[0], &byte, 1);
    printf("read with cancellation disabled: %zd (%s)\n", got, got < 0 ? strerror(errno) : "no error");
    fflush(stdout);
    pthread_setcancelstate(PTHREAD_CANCEL_ENABLE, 0);
    pthread_testcancel();
    printf("not reached\n");
    return 0;
}

static int cancel_disabled(void)
{
    pipe(cancel_pipe);
    pthread_t thread;
    pthread_create(&thread, 0, cancel_disabled_worker, 0);
    while (cancel_stage != 1) sched_yield();
    pthread_cancel(thread);
    cancel_stage = 2;
    pause_ms(200);
    write(cancel_pipe[1], "x", 1);
    void *result;
    pthread_join(thread, &result);
    printf("cancelled once enabled: %s\n", result == PTHREAD_CANCELED ? "yes" : "no");
    return 0;
}

/* review 1.94: C++ thread_local destructors run at thread exit even when every pthread key is taken. */
extern int __cxa_thread_atexit_impl(void (*)(void *), void *, void *);
extern void *__dso_handle __attribute__((weak));
static int destructor_ran;
static void thread_destructor(void *object) { destructor_ran = *(int *)object; }

static void *register_destructor(void *unused)
{
    static int value = 42;
    __cxa_thread_atexit_impl(thread_destructor, &value, &__dso_handle);
    return 0;
}

static int thread_atexit_keys(void)
{
    pthread_key_t key;
    int keys = 0;
    while (keys < 4096 && pthread_key_create(&key, 0) == 0) keys++;
    pthread_t thread;
    pthread_create(&thread, 0, register_destructor, 0);
    pthread_join(thread, 0);
    printf("thread_local destructor with every key taken: %d\n", destructor_ran);
    return 0;
}

/* review 4.10: a raw nanosleep that pthread_cancel interrupts (not a cancellation point, so the thread goes on) fails
 * with EINTR and reports the time left; clock_nanosleep refuses the clocks Linux cannot sleep on. */
static long raw_sleep_result;
static int raw_sleep_errno;
static struct timespec raw_sleep_left = { -1, -1 };
static volatile int raw_sleep_started;

static void *raw_sleeper(void *unused)
{
    struct timespec request = { 5, 0 };
    raw_sleep_started = 1;
    raw_sleep_result = syscall(SYS_nanosleep, &request, &raw_sleep_left);
    raw_sleep_errno = errno;
    return 0;
}

static int sleep_remaining(void)
{
    pthread_t thread;
    pthread_create(&thread, 0, raw_sleeper, 0);
    while (!raw_sleep_started) sched_yield();
    pause_ms(200);
    pthread_cancel(thread);
    void *result;
    pthread_join(thread, &result);
    printf("raw nanosleep: %ld (%s)\n", raw_sleep_result, raw_sleep_result < 0 ? strerror(raw_sleep_errno) : "no error");
    printf("time left between 3 and 5 s: %s\n",
        raw_sleep_left.tv_sec >= 3 && raw_sleep_left.tv_sec < 5 && raw_sleep_left.tv_nsec >= 0 && raw_sleep_left.tv_nsec < 1000000000 ? "yes" : "no");
    printf("thread went on: %s\n", result == PTHREAD_CANCELED ? "no" : "yes");
    return 0;
}

static int sleep_clocks(void)
{
    static const struct { clockid_t clock; const char *name; } clocks[] = {
        { CLOCK_REALTIME, "CLOCK_REALTIME" }, { CLOCK_MONOTONIC, "CLOCK_MONOTONIC" },
        { CLOCK_BOOTTIME, "CLOCK_BOOTTIME" }, { CLOCK_MONOTONIC_RAW, "CLOCK_MONOTONIC_RAW" },
        { CLOCK_REALTIME_COARSE, "CLOCK_REALTIME_COARSE" }, { CLOCK_MONOTONIC_COARSE, "CLOCK_MONOTONIC_COARSE" },
        { CLOCK_THREAD_CPUTIME_ID, "CLOCK_THREAD_CPUTIME_ID" }, { 99, "clock 99" },
    };
    struct timespec request = { 0, 1000000 };
    for (size_t i = 0; i < sizeof clocks / sizeof *clocks; i++) {
        int result = clock_nanosleep(clocks[i].clock, 0, &request, 0);
        printf("clock_nanosleep(%s): %s\n", clocks[i].name, !result ? "slept" : result == EOPNOTSUPP ? "EOPNOTSUPP" :
            result == EINVAL ? "EINVAL" : strerror(result));
    }
    return 0;
}

/* The name of an error number, which glibc and musl word differently in strerror. */
static const char *errno_name(int error)
{
    switch (error) {
    case 0: return "0";
    case EINVAL: return "EINVAL";
    case ESRCH: return "ESRCH";
    case EAGAIN: return "EAGAIN";
    case EPERM: return "EPERM";
    case EACCES: return "EACCES";
    case ENOENT: return "ENOENT";
    default: return strerror(error);
    }
}

static void show_syscall(const char *what, long result)
{
    printf("%s: %s\n", what, result < 0 ? errno_name(errno) : result == 0 ? "0" : "positive");
}

/* review 1.94: tkill and tgkill fail with ESRCH for a thread that has exited or never existed and for another process,
 * with EINVAL for a bad id or signal, instead of raising the signal on the caller. */
static volatile sig_atomic_t usr1_count;
static void count_usr1(int signal) { usr1_count++; }
static volatile pid_t exited_tid;
static void *report_tid(void *unused)
{
    exited_tid = gettid();
    return 0;
}

static int tkill_targets(void)
{
    signal(SIGUSR1, count_usr1);
    pthread_t thread;
    pthread_create(&thread, 0, report_tid, 0);
    pthread_join(thread, 0);
    pause_ms(50);
    show_syscall("tkill(an exited thread, SIGUSR1)", syscall(SYS_tkill, exited_tid, SIGUSR1));
    show_syscall("tkill(no such thread, SIGUSR1)", syscall(SYS_tkill, 0x3fffffff, SIGUSR1));
    show_syscall("tkill(-1, SIGUSR1)", syscall(SYS_tkill, -1, SIGUSR1));
    show_syscall("tkill(self, 65)", syscall(SYS_tkill, gettid(), 65));
    show_syscall("tkill(self, 0)", syscall(SYS_tkill, gettid(), 0));
    show_syscall("tgkill(another process, self, SIGUSR1)", syscall(SYS_tgkill, 0x3fffffff, gettid(), SIGUSR1));
    show_syscall("tgkill(0, self, SIGUSR1)", syscall(SYS_tgkill, 0, gettid(), SIGUSR1));
    show_syscall("tgkill(this process, no such thread, SIGUSR1)", syscall(SYS_tgkill, getpid(), 0x3fffffff, SIGUSR1));
    show_syscall("tgkill(this process, self, SIGUSR1)", syscall(SYS_tgkill, getpid(), gettid(), SIGUSR1));
    printf("SIGUSR1 handler ran %d times\n", (int)usr1_count);
    return 0;
}

/* review 1.94: SIGKILL and SIGSTOP in a handler's sa_mask are dropped when it is installed, as the kernel does. */
static volatile int handler_blocked_kill = -1, handler_blocked_usr2 = -1;
static void mask_handler(int signal)
{
    sigset_t now;
    pthread_sigmask(SIG_BLOCK, 0, &now);
    handler_blocked_kill = sigismember(&now, SIGKILL) || sigismember(&now, SIGSTOP);
    handler_blocked_usr2 = sigismember(&now, SIGUSR2);
}

static int sigaction_mask(void)
{
    struct sigaction action = { .sa_handler = mask_handler }, old;
    sigemptyset(&action.sa_mask);
    sigaddset(&action.sa_mask, SIGKILL);
    sigaddset(&action.sa_mask, SIGSTOP);
    sigaddset(&action.sa_mask, SIGUSR2);
    sigaction(SIGUSR1, &action, 0);
    sigaction(SIGUSR1, 0, &old);
    printf("installed mask: SIGKILL %d, SIGSTOP %d, SIGUSR2 %d\n", sigismember(&old.sa_mask, SIGKILL),
        sigismember(&old.sa_mask, SIGSTOP), sigismember(&old.sa_mask, SIGUSR2));
    raise(SIGUSR1);
    printf("in the handler: SIGKILL or SIGSTOP blocked %d, SIGUSR2 blocked %d\n", handler_blocked_kill, handler_blocked_usr2);
    return 0;
}

/* review 1.94: pthread_create fails with EAGAIN when no thread can be started (tests/host-threads.sh runs this check
 * under a task limit), and works again once threads have ended. */
static pthread_mutex_t hold = PTHREAD_MUTEX_INITIALIZER;
static void *held(void *unused)
{
    pthread_mutex_lock(&hold);
    pthread_mutex_unlock(&hold);
    return 0;
}

static int thread_limit(void)
{
    static pthread_t threads[512];
    int count = 0, error = 0;
    pthread_mutex_lock(&hold);
    while (count < 512 && !(error = pthread_create(&threads[count], 0, held, 0))) count++;
    pthread_mutex_unlock(&hold);
    for (int i = 0; i < count; i++) pthread_join(threads[i], 0);
    printf("pthread_create at the limit: %s, after some threads started: %s\n", errno_name(error), count > 0 ? "yes" : "no");
    pthread_t again;
    error = pthread_create(&again, 0, held, 0);
    if (!error) pthread_join(again, 0);
    printf("pthread_create once they ended: %s\n", errno_name(error));
    return 0;
}

/* review 4.12: posix_spawnp searches PATH as execvp does: an empty entry is the current directory, and a file that is
 * not executable is passed over. Runs in a scratch directory of its own. */
static void write_script(const char *path, const char *text, mode_t mode)
{
    int fd = open(path, O_WRONLY | O_CREAT | O_TRUNC, mode);
    write(fd, text, strlen(text));
    close(fd);
    chmod(path, mode);
}

static void spawnp_from(const char *label, const char *path, const char *program)
{
    setenv("PATH", path, 1);
    char *args[] = {(char *)program, 0};
    pid_t pid;
    int error = posix_spawnp(&pid, program, 0, 0, args, environ);
    printf("%s: %s\n", label, error ? errno_name(error) : "started");
    if (!error) printf("  exit status %d\n", spawn_wait(pid));
}

static int spawnp_path(void)
{
    mkdir("spawnp", 0755);
    chdir("spawnp");
    mkdir("plain", 0755);
    mkdir("tools", 0755);
    write_script("plain/tool", "#!/bin/sh\nexit 3\n", 0644);
    write_script("tools/tool", "#!/bin/sh\nexit 4\n", 0755);
    write_script("here", "#!/bin/sh\nexit 5\n", 0755);
    spawnp_from("a file that is not executable comes first", "plain:tools", "tool");
    spawnp_from("an empty entry is the current directory", "plain::tools", "here");
    spawnp_from("only a file that is not executable", "plain", "tool");
    return 0;
}

/* LC-36 (review 1.73): the handler of a signal sent from outside has its own errno, thread-specific data and
 * _Thread_local variables, and a stdio lock it holds keeps the main thread out, whether it interrupts the main thread
 * (native) or runs on a thread of its own (portable). The handler holds stdout's lock and sleeps after writing errno, a
 * key and a _Thread_local variable; once it has started, the main thread writes the same three and a line on stdout.
 * Each side then reads back what it wrote, and the handler's two lines stay together. tests/host-threads.sh sends the
 * first SIGTERM; the program sends the other signals through kill(1). .NET runs handlers of SIGTERM on a new thread each
 * time and those of SIGHUP and SIGUSR1 on its thread pool. SIGINT is left out: a background job starts with it ignored,
 * which ignored-at-start covers (LC-37). */
static volatile sig_atomic_t state_started, state_finished;
static volatile int state_handler_kept[3];
static volatile pthread_t state_handler_self[4];
static volatile int state_round;
static pthread_key_t state_key;
static _Thread_local int state_local;
static int handler_marker, main_marker;

static const char *state_signal_name(int signal)
{
    return signal == SIGTERM ? "SIGTERM" : signal == SIGHUP ? "SIGHUP" : "SIGUSR1";
}

static void state_handler(int signal)
{
    int saved_errno = errno, saved_local = state_local;
    void *saved_key = pthread_getspecific(state_key);
    flockfile(stdout);
    printf("handler for %s begins\n", state_signal_name(signal));
    errno = EDOM;
    pthread_setspecific(state_key, &handler_marker);
    state_local = 2;
    state_handler_self[state_round] = pthread_self();
    state_started = 1;
    pause_ms(300);
    state_handler_kept[0] = errno == EDOM;
    state_handler_kept[1] = pthread_getspecific(state_key) == &handler_marker;
    state_handler_kept[2] = state_local == 2;
    printf("handler for %s ends\n", state_signal_name(signal));
    funlockfile(stdout);
    state_local = saved_local;
    pthread_setspecific(state_key, saved_key);
    errno = saved_errno;
    state_finished = 1;
}

static const char *kept(int yes) { return yes ? "kept" : "lost"; }

static int external_thread_state(void)
{
    static const int signals[] = {SIGTERM, SIGHUP, SIGUSR1, SIGTERM};
    pthread_key_create(&state_key, 0);
    struct sigaction action = {0};
    action.sa_handler = state_handler;
    for (int index = 0; index < 3; index++) sigaction(signals[index], &action, 0);
    for (int round = 0; round < 4; round++) {
        state_round = round;
        state_started = state_finished = 0;
        pid_t sender = -1;
        if (round == 0) {
            printf("ready\n");
            fflush(stdout);
        } else {
            char pid[16];
            snprintf(pid, sizeof pid, "%d", (int)getpid());
            char *args[] = {"kill", "-s", (char *)state_signal_name(signals[round]) + 3, pid, 0};
            if (posix_spawnp(&sender, "kill", 0, 0, args, environ)) printf("kill did not start\n");
        }
        for (int tick = 0; tick < 2000 && !state_started; tick++) pause_ms(5);
        // While the handler sleeps holding stdout's lock, unless it interrupted this thread and has returned.
        errno = ERANGE;
        pthread_setspecific(state_key, &main_marker);
        state_local = 1;
        printf("main thread writes in round %d\n", round + 1);
        for (int tick = 0; tick < 2000 && !state_finished; tick++) pause_ms(5);
        int main_errno = errno == ERANGE, main_key = pthread_getspecific(state_key) == &main_marker;
        printf("round %d: handler %s errno, key and _Thread_local %s, %s, %s; main thread %s, %s, %s\n", round + 1,
            state_finished ? "finished" : "did not finish", kept(state_handler_kept[0]), kept(state_handler_kept[1]),
            kept(state_handler_kept[2]), kept(main_errno), kept(main_key), kept(state_local == 1));
        if (sender > 0) spawn_wait(sender);
    }
    int same = 1;
    for (int round = 1; round < 4; round++) same &= pthread_equal(state_handler_self[round], state_handler_self[0]) != 0;
    printf("every handler ran on the same thread: %s\n", same ? "yes" : "no");
    return 0;
}

/* LC-37: signals the process starts with ignored, as SIGINT and SIGQUIT are in a background job and SIGHUP is under
 * nohup. tests/host-threads.sh starts the ignored-at-start checks with all three ignored. The program sees them
 * ignored, the usual idiom keeps one ignored, a child inherits those the program keeps ignored, and a handler or SIG_DFL
 * the program installs replaces SIG_IGN for signals from outside. .NET installs no handler for a signal that was ignored
 * when it looked at it, so before the fix portable programs reported SIG_DFL and their handlers never ran. */
static volatile sig_atomic_t ignored_count[32];
static void count_ignored(int signal) { ignored_count[signal]++; }

static const char *short_name(int signal) { return signal == SIGHUP ? "HUP" : signal == SIGINT ? "INT" : "QUIT"; }

/* Sends a signal through kill(1), gives the handler up to 3 s to bring its count to the one given, and then waits
 * 200 ms more, in which a signal that should have been discarded would end the process or run the handler again. */
static void send_from_outside(int signal, int count)
{
    char pid[16];
    snprintf(pid, sizeof pid, "%d", (int)getpid());
    char *args[] = {"kill", "-s", (char *)short_name(signal), pid, 0};
    pid_t sender;
    fflush(stdout);
    if (posix_spawnp(&sender, "kill", 0, 0, args, environ)) printf("kill did not start\n");
    else spawn_wait(sender);
    for (int tick = 0; tick < 600 && ignored_count[signal] < count; tick++) pause_ms(5);
    pause_ms(200);
}

static int ignored_at_start(void)
{
    static const int signals[] = {SIGHUP, SIGINT, SIGQUIT};
    for (int index = 0; index < 3; index++) {
        struct sigaction old;
        sigaction(signals[index], 0, &old);
        printf("SIG%s starts %s\n", short_name(signals[index]), old.sa_handler == SIG_IGN ? "ignored" : "not ignored");
    }
    if (signal(SIGQUIT, SIG_IGN) != SIG_IGN) signal(SIGQUIT, count_ignored);
    struct sigaction action = {0};
    action.sa_handler = count_ignored;
    action.sa_flags = SA_RESTART;
    sigaction(SIGHUP, &action, 0);
    sigaction(SIGINT, &action, 0);
    for (int index = 0; index < 3; index++) {
        send_from_outside(signals[index], signals[index] == SIGQUIT ? 0 : 1);
        printf("SIG%s from outside: handler ran %d times\n", short_name(signals[index]), (int)ignored_count[signals[index]]);
    }
    raise(SIGQUIT);
    printf("raise(SIGQUIT): handler ran %d times\n", (int)ignored_count[SIGQUIT]);
    signal(SIGINT, SIG_IGN);
    printf("SIGINT ignored again; a child starts with these ignored:");
    fflush(stdout);
    run_shell("while read -r key value; do [ \"$key\" = SigIgn: ] && mask=$((0x$value)); done </proc/self/status\n"
              "for s in HUP:1 INT:2 QUIT:3; do [ $((mask >> (${s#*:} - 1) & 1)) = 1 ] && printf ' SIG%s' \"${s%:*}\"; done\n"
              "echo\n", 0);
    send_from_outside(SIGINT, 1);
    printf("SIGINT from outside: handler ran %d times\n", (int)ignored_count[SIGINT]);
    sigaction(SIGINT, &action, 0);
    send_from_outside(SIGINT, 2);
    printf("SIGINT handled again; from outside: handler ran %d times\n", (int)ignored_count[SIGINT]);
    action.sa_flags = SA_RESTART | SA_RESETHAND;
    sigaction(SIGHUP, &action, 0);
    send_from_outside(SIGHUP, 2);
    printf("SIGHUP with SA_RESETHAND from outside: handler ran %d times; the next one ends the process\n", (int)ignored_count[SIGHUP]);
    send_from_outside(SIGHUP, 3);
    printf("still running\n");
    return 0;
}

/* LC-37: SIG_DFL replaces an ignored disposition too, so a signal from outside ends the process. */
static int ignored_at_start_default(void)
{
    signal(SIGINT, SIG_DFL);
    printf("SIGINT has the default action; one from outside ends the process\n");
    send_from_outside(SIGINT, 1);
    printf("still running\n");
    return 0;
}

int main(int argc, char **argv)
{
    if (argc < 2) return 2;
    const char *name = argv[1];
    if (!strcmp(name, "main-exit")) return main_exit();
    if (!strcmp(name, "explicit-sched")) return explicit_sched();
    if (!strcmp(name, "pi-mutex")) return pi_mutex_test();
    if (!strcmp(name, "fast-formats")) return fast_formats();
    if (!strcmp(name, "external-mask")) return external_mask();
    if (!strcmp(name, "external-default")) return external_default();
    if (!strcmp(name, "external-thread-state")) return external_thread_state();
    if (!strcmp(name, "ignored-at-start")) return ignored_at_start();
    if (!strcmp(name, "ignored-at-start-default")) return ignored_at_start_default();
    if (!strcmp(name, "tls-release")) return tls_release();
    if (!strcmp(name, "longjmp-mask")) return longjmp_mask();
    if (!strcmp(name, "spawn-stdin-pipe")) return spawn_stdin_pipe();
    if (!strcmp(name, "spawn-wait")) return spawn_wait_test();
    if (!strcmp(name, "spawn-actions")) return spawn_actions();
    if (!strcmp(name, "cancel-disabled")) return cancel_disabled();
    if (!strcmp(name, "thread-atexit-keys")) return thread_atexit_keys();
    if (!strcmp(name, "sleep-remaining")) return sleep_remaining();
    if (!strcmp(name, "sleep-clocks")) return sleep_clocks();
    if (!strcmp(name, "tkill-targets")) return tkill_targets();
    if (!strcmp(name, "sigaction-mask")) return sigaction_mask();
    if (!strcmp(name, "thread-limit")) return thread_limit();
    if (!strcmp(name, "spawnp-path")) return spawnp_path();
    fprintf(stderr, "unknown check %s\n", name);
    return 2;
}
