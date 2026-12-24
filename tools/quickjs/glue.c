/*
 * SmrutiBase's glue for QuickJS-ng, compiled into the same static library as the engine
 * (tools/quickjs/build-static.sh and build-static.cmd). The binding layer in src/SmrutiBase.Jsvm/QuickJs calls it.
 *
 * sb_js_stack_low: the lowest address of the calling thread's stack. QuickJS-ng stops a deep recursion with a
 * RangeError once the stack pointer passes `stack top - max stack size`. JavaScript runs on .NET threads, so the
 * binding sets that limit from the real stack bounds of the thread it is running on, and a runaway recursion throws
 * instead of overflowing the thread's stack (which would end the whole process).
 *
 * sb_js_throw: QuickJS-ng's JS_Throw*Error functions take printf-style arguments, which .NET can't call portably;
 * this passes the message through "%s".
 *
 * MIT license, Copyright (c) 2026 Tejpal Pathak (LICENSE).
 */
#if defined(__linux__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE /* pthread_getattr_np */
#endif

#include "quickjs.h"

#if defined(_WIN32)
#include <windows.h>
#else
#include <pthread.h>
#endif
#if defined(__linux__) && !defined(__GLIBC__)
#include <sys/resource.h>
#include <sys/syscall.h>
#include <unistd.h>
#endif

#if defined(_WIN32)
#define SB_EXPORT
#else
#define SB_EXPORT __attribute__((visibility("default")))
#endif

/* 0 when the bounds can't be read: the binding then falls back to a fixed limit from the entry point. */
SB_EXPORT size_t sb_js_stack_low(void)
{
#if defined(_WIN32)
    ULONG_PTR low = 0, high = 0;
    GetCurrentThreadStackLimits(&low, &high);
    return (size_t)low;
#elif defined(__APPLE__)
    pthread_t self = pthread_self();
    size_t top = (size_t)pthread_get_stackaddr_np(self);
    size_t size = pthread_get_stacksize_np(self);
    return top > size ? top - size : 0;
#elif defined(__linux__)
    pthread_attr_t attr;
    void *addr = NULL;
    size_t size = 0;
    if (pthread_getattr_np(pthread_self(), &attr) != 0)
        return 0;
    if (pthread_attr_getstack(&attr, &addr, &size) != 0)
        addr = NULL, size = 0;
    pthread_attr_destroy(&attr);
#if !defined(__GLIBC__)
    /* musl reports only the part of the main thread's stack that is mapped so far; the kernel grows it on demand up
       to RLIMIT_STACK, which is the limit glibc reports. */
    if (addr != NULL && getpid() == (pid_t)syscall(SYS_gettid)) {
        struct rlimit rl;
        if (getrlimit(RLIMIT_STACK, &rl) == 0) {
            size_t limit = rl.rlim_cur == RLIM_INFINITY ? (size_t)8 << 20 : (size_t)rl.rlim_cur;
            size_t top = (size_t)addr + size;
            if (limit > size && top > limit)
                return top - limit;
        }
    }
#endif
    return (size_t)addr;
#else
    return 0;
#endif
}

/* kind: 0 Error, 1 TypeError, 2 RangeError, 3 SyntaxError, 4 ReferenceError, 5 InternalError. Returns JS_EXCEPTION. */
SB_EXPORT JSValue sb_js_throw(JSContext *ctx, int kind, const char *message)
{
    switch (kind) {
    case 1: return JS_ThrowTypeError(ctx, "%s", message);
    case 2: return JS_ThrowRangeError(ctx, "%s", message);
    case 3: return JS_ThrowSyntaxError(ctx, "%s", message);
    case 4: return JS_ThrowReferenceError(ctx, "%s", message);
    case 5: return JS_ThrowInternalError(ctx, "%s", message);
    default: return JS_ThrowPlainError(ctx, "%s", message);
    }
}
