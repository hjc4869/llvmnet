/* llvmnet port of musl: as upstream src/thread/pthread_setcancelstate.c, with a full barrier when cancellation is
 * turned back on. pthread_cancel (pthread_cancel.c here) stores the request and then looks at the target's state, and
 * does not interrupt a thread whose cancellation is disabled; this thread stores its state and then, at its next
 * cancellation point, looks for a request. The barrier orders the two, so the request is either seen there or
 * interrupts the call. */
#include "pthread_impl.h"

int __pthread_setcancelstate(int new, int *old)
{
	if (new > 2U) return EINVAL;
	struct pthread *self = __pthread_self();
	if (old) *old = self->canceldisable;
	self->canceldisable = new;
	if (new != PTHREAD_CANCEL_DISABLE) a_barrier();
	return 0;
}

weak_alias(__pthread_setcancelstate, pthread_setcancelstate);
