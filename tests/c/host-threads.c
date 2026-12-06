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
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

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
    if (!strcmp(name, "tls-release")) return tls_release();
    if (!strcmp(name, "longjmp-mask")) return longjmp_mask();
    fprintf(stderr, "unknown check %s\n", name);
    return 2;
}
