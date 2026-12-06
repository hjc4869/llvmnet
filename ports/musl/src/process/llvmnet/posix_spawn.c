/* llvmnet port of musl: posix_spawn without fork or exec. The host starts the program as a separate process
 * (__llvmnet_spawn in src/LlvmNet.Runtime/Host/HostProcess.cs). The file actions are applied here, in order, to a
 * model of the child's descriptor table: each descriptor an action names, and standard input, output and error,
 * start as the parent's (closed if the parent's is closed, and 0 to 2 closed at the exec if they are close-on-exec)
 * and become the parent's descriptor they were duplicated from, a file opened for them, or closed. Files are opened
 * above 2 and close-on-exec, relative to the directory earlier FDOP_CHDIR actions chose, and closed again after the
 * spawn. Only standard input, output and error reach the child, which is all a host process can inherit; descriptors
 * above 2 are never inherited. posix_spawnp, system and popen use this function unchanged. Spawn attributes (signal
 * mask and defaults, process group, scheduling) have no host equivalent and are ignored. */
#define _GNU_SOURCE
#include <spawn.h>
#include <fcntl.h>
#include <limits.h>
#include <string.h>
#include <unistd.h>
#include <errno.h>
#include "../fdop.h"

extern char **__environ;
int __llvmnet_spawn(pid_t *, const char *, int, char *const *, char *const *, const int *, const char *);

/* One descriptor of the child that an action changed: the parent descriptor it now refers to, or -1 when closed. */
struct child_fd {
	int fd, source;
};

/* The parent descriptor the child's fd refers to, or -1 when it is closed. */
static int lookup(const struct child_fd *table, int count, int fd)
{
	for (int i = 0; i < count; i++)
		if (table[i].fd == fd) return table[i].source;
	return fcntl(fd, F_GETFD) < 0 ? -1 : fd;
}

static void update(struct child_fd *table, int *count, int fd, int source)
{
	for (int i = 0; i < *count; i++)
		if (table[i].fd == fd) {
			table[i].source = source;
			return;
		}
	table[*count].fd = fd;
	table[*count].source = source;
	++*count;
}

/* base/path into buffer, or path itself when it is absolute or there is no base. */
static const char *relative_to(const char *base, const char *path, char *buffer)
{
	if (!base || path[0] == '/') return path;
	size_t length = strlen(base), size = strlen(path);
	if (length + 1 + size >= PATH_MAX) {
		errno = ENAMETOOLONG;
		return 0;
	}
	memcpy(buffer, base, length);
	buffer[length] = '/';
	memcpy(buffer + length + 1, path, size + 1);
	return buffer;
}

int posix_spawn(pid_t *restrict res, const char *restrict path,
	const posix_spawn_file_actions_t *fa,
	const posix_spawnattr_t *restrict attr,
	char *const argv[restrict], char *const envp[restrict])
{
	int count = 0, changed = 0, ret = 0, streams[3], cloexec[3], i;
	char directory[PATH_MAX], scratch[PATH_MAX];
	const char *chosen = 0;
	struct fdop *op = 0;
	pid_t pid;
	if (fa && fa->__actions) {
		/* Actions are kept newest first; they are applied in the order they were added. */
		for (op = fa->__actions; op->next; op = op->next) count++;
		count++;
	}
	/* The descriptors the actions change, and the files they open, at most one each per action. */
	struct child_fd table[count ? count : 1];
	int opened[count ? count : 1], files = 0;
	for (i = 0; i < 3; i++) {
		int flags = fcntl(i, F_GETFD);
		cloexec[i] = flags >= 0 && (flags & FD_CLOEXEC);
	}
	for (; op && !ret; op = op->prev) {
		switch (op->cmd) {
		case FDOP_CLOSE:
			update(table, &changed, op->fd, -1);
			if (op->fd < 3) cloexec[op->fd] = 0;
			break;
		case FDOP_DUP2: {
			int source = lookup(table, changed, op->srcfd);
			if (source < 0) { ret = EBADF; break; }
			update(table, &changed, op->fd, source);
			/* dup2 clears close-on-exec, and musl clears it when the descriptor is its own source. */
			if (op->fd < 3) cloexec[op->fd] = 0;
			break;
		}
		case FDOP_OPEN: {
			const char *name = relative_to(chosen, op->path, scratch);
			int fd = name ? open(name, op->oflag, op->mode) : -1;
			if (fd < 0) { ret = errno; break; }
			/* Above 2, so the parent's standard descriptors stay what the model says. */
			if (fd < 3) {
				int moved = fcntl(fd, F_DUPFD_CLOEXEC, 3);
				close(fd);
				if (moved < 0) { ret = errno; break; }
				fd = moved;
			}
			opened[files++] = fd;
			/* The child's open is followed by a dup2 onto op->fd, which clears close-on-exec. */
			update(table, &changed, op->fd, fd);
			if (op->fd < 3) cloexec[op->fd] = 0;
			break;
		}
		case FDOP_CHDIR: {
			const char *name = relative_to(chosen, op->path, scratch);
			if (!name) { ret = errno; break; }
			if (strlen(name) >= PATH_MAX) { ret = ENAMETOOLONG; break; }
			memmove(directory, name, strlen(name) + 1);
			chosen = directory;
			break;
		}
		case FDOP_FCHDIR:
			ret = ENOSYS;
			break;
		}
	}
	for (i = 0; i < 3; i++)
		streams[i] = cloexec[i] ? -1 : lookup(table, changed, i);
	if (!ret) ret = __llvmnet_spawn(&pid, path, attr && attr->__fn, argv,
		envp ? envp : __environ, streams, chosen);
	for (i = 0; i < files; i++) close(opened[i]);
	if (!ret && res) *res = pid;
	return ret;
}
