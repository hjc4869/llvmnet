/* llvmnet port (NX-08): in an image that uses a native extension, or a library that embeds the C library, threads the
 * program did not create may call in at any time, so locking is turned on at start, on the main thread, before any of
 * them attaches (__llvmnet_attach_thread.c). The driver links this constructor into those images only, by its name. */
#include "pthread_impl.h"

hidden void __llvmnet_prepare_threads(void);

__attribute__((constructor)) void __llvmnet_host_threads(void)
{
	__llvmnet_prepare_threads();
}
