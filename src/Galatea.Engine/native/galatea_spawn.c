#define _GNU_SOURCE
#define _DARWIN_C_SOURCE
#define _FILE_OFFSET_BITS 64
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <sys/wait.h>
#include <unistd.h>
#ifdef __linux__
#include <sys/prctl.h>
#include <sys/syscall.h>
#if !defined(__NR_close_range) && (defined(__x86_64__) || defined(__aarch64__))
#define __NR_close_range 436
#endif
struct linux_dirent64 {
    uint64_t d_ino;
    int64_t d_off;
    unsigned short d_reclen;
    unsigned char d_type;
    char d_name[];
};
typedef struct linux_dirent64 fd_entry;
#else
// Darwin's legacy getdirentries cannot link with 64-bit inodes.
extern ssize_t __getdirentries64(int, void *, size_t, off_t *);
typedef struct dirent fd_entry;
#endif

#define RETRY_EINTR(result, call) do { (result) = (call); } while ((result) < 0 && errno == EINTR)

static int close_extra(void) {
    int dir;
#ifdef __linux__
#ifdef __NR_close_range
    if (syscall(__NR_close_range, 4U, ~0U, 0U) == 0) return 0;
#endif
    RETRY_EINTR(dir, open("/proc/self/fd", O_RDONLY | O_DIRECTORY));
#else
    off_t base = 0;
    int closed = 0;
    RETRY_EINTR(dir, open("/dev/fd", O_RDONLY | O_DIRECTORY));
#endif
    if (dir < 0) return -1;
    _Alignas(fd_entry) char buf[8192];
    for (;;) {
#ifdef __linux__
        ssize_t n = syscall(__NR_getdents64, dir, buf, sizeof buf);
#else
        ssize_t n = __getdirentries64(dir, buf, sizeof buf, &base);
        // Removing descriptors can shift later batches behind the cursor.
        if (n == 0 && closed != 0) {
            if (lseek(dir, 0, SEEK_SET) < 0) return -1;
            base = 0;
            closed = 0;
            continue;
        }
#endif
        if (n < 0 && errno == EINTR) continue;
        if (n < 0) return -1;
        if (!n) return close(dir);
        for (ssize_t i = 0; i < n;) {
            size_t left = (size_t)(n - i);
            if (left <= offsetof(fd_entry, d_name)) { errno = EIO; return -1; }
            fd_entry *d = (fd_entry *)(buf + i);
            size_t len = d->d_reclen;
            if (len <= offsetof(fd_entry, d_name) || len > left) { errno = EIO; return -1; }
            int fd = 0;
            const char *s = d->d_name;
            const char *end = buf + i + len;
            while (s < end && *s >= '0' && *s <= '9') fd = fd * 10 + (*s++ - '0');
            if (s == end) { errno = EIO; return -1; }
            if (!*s && fd >= 4 && fd != dir) {
                if (close(fd) < 0) {
                    if (errno != EBADF) return -1;
                }
#ifndef __linux__
                else ++closed;
#endif
            }
            i += len;
        }
    }
}

static int make_pipe(int *p) {
#ifdef __linux__
    return pipe2(p, O_CLOEXEC);
#else
    if (pipe(p) < 0 || fcntl(p[0], F_SETFD, FD_CLOEXEC) < 0) return -1;
    return fcntl(p[1], F_SETFD, FD_CLOEXEC);
#endif
}

static int make_pty(int *p) {
    char name[256];
    struct winsize size = { .ws_row = 24, .ws_col = 80 };
    RETRY_EINTR(p[1], posix_openpt(O_RDWR | O_NOCTTY));
    int m = p[1];
    if (m < 0 || fcntl(m, F_SETFD, FD_CLOEXEC) < 0 || grantpt(m) < 0 || unlockpt(m) < 0) return -1;
    int rc = ptsname_r(m, name, sizeof name);
    if (rc) { if (rc > 0) errno = rc; return -1; }
    RETRY_EINTR(p[0], open(name, O_RDWR | O_NOCTTY | O_CLOEXEC));
    if (p[0] < 0 || (p[2] = fcntl(m, F_DUPFD_CLOEXEC, 3)) < 0) return -1;
    RETRY_EINTR(rc, ioctl(p[0], TIOCSWINSZ, &size));
    return rc;
}

// All four low slots will be replaced. Keep the original usable on failure.
static int lift_fd(int *fd) {
    if (*fd < 0 || *fd >= 4) return 0;
    int copy;
    RETRY_EINTR(copy, fcntl(*fd, F_DUPFD_CLOEXEC, 4));
    if (copy < 0) return -1;
    *fd = copy;
    return 0;
}

// mode 0: merged pipes, 1: PTY, 2: separate stderr. Return pid or negative errno.
// Parent owns nonblocking stdin, stdout and optional stderr in result[0..2].
int galatea_spawn(const char *exe, char *const argv[], char *const envp[],
                  const char *cwd, int mode, int pdeathsig, int *result) {
    int f[8] = {-1,-1,-1,-1,-1,-1,-1,-1}, *errpipe = f + 6;
    int error = 0, pty = mode == 1;
    if (pty ? make_pty(f) < 0 : (make_pipe(f) < 0 || make_pipe(f + 2) < 0)) goto cleanup;
    if ((mode == 2 && make_pipe(f + 4) < 0) || make_pipe(errpipe) < 0) goto cleanup;
    for (int i = 1; i <= 4; i *= 2)
        if (f[i] >= 0 && fcntl(f[i], F_SETFL, O_NONBLOCK) < 0) goto cleanup;

    // Keep inherited runtime handlers from running before the child resets them.
    sigset_t all, saved;
    sigfillset(&all);
    error = pthread_sigmask(SIG_SETMASK, &all, &saved);
    if (error) goto cleanup;
    pid_t parent_pid = getpid();
    pid_t pid = fork();
    if (pid < 0) error = errno;
    if (pid) pthread_sigmask(SIG_SETMASK, &saved, NULL);
    if (pid < 0) goto cleanup;
    if (!pid) {
        int report = errpipe[1], rc;
        struct sigaction action = { .sa_handler = SIG_DFL };
        sigemptyset(&action.sa_mask);
        for (int sig = 1; sig < NSIG; ++sig) {
            if (sig == SIGKILL || sig == SIGSTOP) continue;
            if (sigaction(sig, &action, NULL) < 0 && errno != EINVAL) goto fail;
        }
        if (setsid() < 0) goto fail;
        if (lift_fd(&report) < 0 || lift_fd(&f[0]) < 0 ||
            lift_fd(&f[3]) < 0 || lift_fd(&f[5]) < 0) goto fail;
        int src[] = {f[0], pty ? f[0] : f[3], pty ? f[0] : mode == 2 ? f[5] : f[3]};
        for (int i = 0; i < 3; ++i) {
            RETRY_EINTR(rc, dup2(src[i], i));
            if (rc < 0) goto fail;
        }
        if (pty) {
            RETRY_EINTR(rc, ioctl(0, TIOCSCTTY, 0));
            if (rc < 0) goto fail;
        }
#ifdef __linux__
        if (pdeathsig > 0) {
            if (prctl(PR_SET_PDEATHSIG, pdeathsig) < 0) goto fail;
            if (getppid() != parent_pid) _exit(127);
        }
#else
        (void)parent_pid; (void)pdeathsig;
#endif
        RETRY_EINTR(rc, dup2(report, 3));
        if (rc < 0) goto fail;
        report = 3;
        if (fcntl(3, F_SETFD, FD_CLOEXEC) < 0 || close_extra() < 0) goto fail;
        if (cwd) {
            RETRY_EINTR(rc, chdir(cwd));
            if (rc < 0) goto fail;
        }
        if (sigprocmask(SIG_SETMASK, &action.sa_mask, NULL) < 0) goto fail;
        execve(exe, argv, envp);
fail:
        error = errno;
        while (write(report, &error, sizeof error) < 0 && errno == EINTR) {}
        _exit(127);
    }
    close(errpipe[1]);
    errpipe[1] = -1;
    ssize_t n;
    do n = read(errpipe[0], &error, sizeof error); while (n < 0 && errno == EINTR);
    if (n) {
        if (n != sizeof error) { error = EIO; kill(pid, SIGKILL); }
        while (waitpid(pid, NULL, 0) < 0 && errno == EINTR) {}
    } else {
        result[0] = f[1]; result[1] = f[2]; result[2] = f[4];
        f[1] = f[2] = f[4] = -1;
        error = -pid;
    }
cleanup:
    if (!error) error = errno;
    for (int i = 0; i < 8; ++i) if (f[i] >= 0) close(f[i]);
    return -error;
}

// Called under the owner's PID lock. WNOWAIT keeps the pgid reserved through cleanup.
int galatea_waitpid(int pid, int block, int *exit_code) {
    siginfo_t info = {0};
    int status;
    while (waitid(P_PID, pid, &info, (block ? 0 : WNOHANG) | WEXITED | WNOWAIT) < 0)
        if (errno != EINTR) return -errno;
    if (!info.si_pid) return 0;
    kill(-pid, SIGKILL);
    while (waitpid(pid, &status, 0) < 0) if (errno != EINTR) return -errno;
    *exit_code = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
    return 1;
}
