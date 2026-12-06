/* llvmnet port of musl: the C++ thread_local destructor registry that glibc provides and musl 1.2.5 lacks.
 * libc++abi is built with HAVE___CXA_THREAD_ATEXIT_IMPL, so __cxa_thread_atexit calls this function.
 * Destructors run in reverse order of registration: for the main thread at the start of exit(), before
 * atexit handlers and static destructors, and for other threads when they exit. Another thread's destructors
 * run from a pthread key's destructor; the key is made at start, before the program's constructors can take every
 * key, and registration fails when it could not be made. The list is musl's own allocation (__libc_malloc), which a
 * program that replaces malloc does not see. */
#include <stdlib.h>
#include <pthread.h>
#include "libc.h"

struct thread_dtor {
	void (*function)(void *);
	void *object;
	struct thread_dtor *next;
};

static __thread struct thread_dtor *thread_dtors;
static pthread_key_t thread_dtor_key;
static pthread_once_t key_once = PTHREAD_ONCE_INIT;
static int have_key;

static void run_thread_dtors(void *unused)
{
	struct thread_dtor *head;
	while ((head = thread_dtors)) {
		void (*function)(void *) = head->function;
		void *object = head->object;
		/* Taken off and freed first, so a destructor that ends the thread or throws loses nothing. */
		thread_dtors = head->next;
		__libc_free(head);
		function(object);
	}
}

static void create_key(void)
{
	have_key = !pthread_key_create(&thread_dtor_key, run_thread_dtors);
}

/* Before the program's own constructors, which may take every key or register a destructor. */
__attribute__((constructor(101))) static void create_key_at_start(void)
{
	pthread_once(&key_once, create_key);
}

int __cxa_thread_atexit_impl(void (*function)(void *), void *object, void *dso)
{
	pthread_once(&key_once, create_key);
	if (!have_key) return -1;
	struct thread_dtor *head = __libc_malloc(sizeof *head);
	if (!head) return -1;
	/* Any non-null value makes the key destructor run when a thread other than the one calling exit ends. */
	if (pthread_setspecific(thread_dtor_key, &thread_dtor_key)) {
		__libc_free(head);
		return -1;
	}
	head->function = function;
	head->object = object;
	head->next = thread_dtors;
	thread_dtors = head;
	return 0;
}

hidden void __llvmnet_thread_dtors_on_exit(void)
{
	run_thread_dtors(0);
}
