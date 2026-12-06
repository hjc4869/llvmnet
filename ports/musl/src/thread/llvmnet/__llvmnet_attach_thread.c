/* llvmnet port: musl thread state for a thread the runtime runs program code on without pthread_create. One kind is a
 * thread that a host library created and that calls into the program through a native extension's reverse thunk
 * (NX-08); the other is the program's signal thread, whose descriptor the .NET threads that run the handlers of
 * signals sent from outside borrow in turn (LC-36). Such a thread has no thread descriptor, so errno, locks,
 * pthread_self and thread-specific data would fault there or use another thread's. LlvmNet.Runtime calls
 * __llvmnet_attach_thread on a thread before program code runs on it with that descriptor: it builds a descriptor with
 * the program's TLS and a TSD area as pthread_create does for a new thread and makes it the thread pointer.
 * Locking must be on by then, and __llvmnet_prepare_threads turns it on as the first pthread_create does, counting one
 * thread more for good. It runs on a program thread: at start in images that use a native extension, because a host
 * thread may call in at any time, and turning it on from that thread would race with the program's own use of stdio
 * and the thread count (__llvmnet_host_threads.c); and in sigaction when a program installs a handler for a signal that
 * may come from outside (src/signal/llvmnet/sigaction.c). The thread is detached and not on musl's thread list:
 * pthread_join and pthread_exit do not apply to it. The runtime calls __llvmnet_detach_thread once the thread has
 * ended, which only unmaps the memory and so needs no thread pointer. Thread-local and pthread key destructors do not
 * run for such a thread. The driver keeps these functions in the images that link them, and the image registers them
 * with the runtime. */
#define _GNU_SOURCE
#include "pthread_impl.h"
#include "stdio_impl.h"
#include "libc.h"
#include "syscall.h"
#include <string.h>
#include <sys/mman.h>

static void dummy_0()
{
}
weak_alias(dummy_0, __membarrier_init);
/* Without pthread_create in the image there is no thread list to guard. */
weak_alias(dummy_0, __tl_lock);
weak_alias(dummy_0, __tl_unlock);

/* pthread_key_create.c and the stdio streams override these, as for pthread_create. */
static volatile size_t dummy = 0;
weak_alias(dummy, __pthread_tsd_size);
static void *dummy_tsd[1] = { 0 };
weak_alias(dummy_tsd, __pthread_tsd_main);
static FILE *volatile dummy_file = 0;
weak_alias(dummy_file, __stdin_used);
weak_alias(dummy_file, __stdout_used);
weak_alias(dummy_file, __stderr_used);

/* A program thread's descriptor, whose canary and sysinfo every thread shares; set once locking is on. */
static struct pthread *volatile program_thread;

static void init_file_lock(FILE *f)
{
	if (f && f->lock < 0) f->lock = 0;
}

/* Turns on locking as the first pthread_create does, unless a thread was created before, and counts the threads the
 * runtime attaches as one more thread that never exits, so locking stays on. Runs on a program thread: while
 * libc.threaded is 0 that thread is the only one, so the streams it changes are not in use elsewhere. */
hidden void __llvmnet_prepare_threads(void)
{
	if (program_thread) return;
	struct pthread *self = __pthread_self();
	if (!libc.threaded) {
		for (FILE *f = *__ofl_lock(); f; f = f->next) init_file_lock(f);
		__ofl_unlock();
		init_file_lock(__stdin_used);
		init_file_lock(__stdout_used);
		init_file_lock(__stderr_used);
		__syscall(SYS_rt_sigprocmask, SIG_UNBLOCK, SIGPT_SET, 0, _NSIG/8);
		self->tsd = (void **)__pthread_tsd_main;
		__membarrier_init();
		libc.threaded = 1;
	}
	__tl_lock();
	if (!program_thread) {
		libc.threads_minus_1++;
		libc.need_locks = 1;
		program_thread = self;
	}
	__tl_unlock();
}

/* The descriptor, now the calling thread's, or null when it cannot be made. */
void *__llvmnet_attach_thread(void)
{
	size_t size = (libc.tls_size + __pthread_tsd_size + PAGE_SIZE - 1) & -PAGE_SIZE;
	/* Raw system calls until the thread pointer is set: errno is not reachable before. */
	long map = __syscall(SYS_mmap, 0, size, PROT_READ|PROT_WRITE, MAP_PRIVATE|MAP_ANON, -1, 0);
	if (map < 0 && map > -4096) return 0;
	unsigned char *tsd = (unsigned char *)map + size - __pthread_tsd_size;
	struct pthread *td = __copy_tls(tsd - libc.tls_size);
	td->map_base = (void *)map;
	td->map_size = size;
	td->self = td;
	td->tsd = (void *)tsd;
	td->locale = &libc.global_locale;
	td->detach_state = DT_DETACHED;
	td->robust_list.head = &td->robust_list.head;
	if (program_thread) {
		td->canary = program_thread->canary;
		td->sysinfo = program_thread->sysinfo;
	}
	td->next = td->prev = td;
	if (__set_thread_area(TP_ADJ(td)) < 0) {
		__syscall(SYS_munmap, map, size);
		return 0;
	}
	td->tid = __syscall(SYS_gettid);
	/* From here on the thread is an ordinary musl thread; locking is already on. */
	return td;
}

/* Unmaps the descriptor of an attached thread that has ended. Locking stays on. */
void __llvmnet_detach_thread(void *descriptor)
{
	struct pthread *td = descriptor;
	if (td && td->map_base) __syscall(SYS_munmap, td->map_base, td->map_size);
}
