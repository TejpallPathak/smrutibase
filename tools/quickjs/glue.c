/*
 * SmrutiBase's glue for QuickJS-ng, compiled into the same static library as the engine
 * (tools/quickjs/build-static.sh and build-static.cmd). The binding layer in src/SmrutiBase.Jsvm/QuickJs calls it.
 *
 * sb_js_stack_low: the lowest address of the calling thread's stack. QuickJS-ng stops a deep recursion with a
 * RangeError once the stack pointer passes `stack top - max stack size`. JavaScript runs on .NET threads, so the
 * binding sets that limit from the real stack bounds of the thread it is running on, and a runaway recursion throws
 * instead of overflowing the thread's stack (which would end the whole process).
 *
 * sb_js_zone_offset: the time zone of a date on Windows (engine.c asks it), by the rule Go takes there.
 *
 * sb_js_throw: QuickJS-ng's JS_Throw*Error functions take printf-style arguments, which .NET can't call portably;
 * this passes the message through "%s". They also cut a message at 255 bytes, so a longer one is set afterwards.
 *
 * MIT license, Copyright (c) 2026 Tejpal Pathak (LICENSE).
 */
#if defined(__linux__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE /* pthread_getattr_np */
#endif

#include "quickjs.h"

#include <string.h>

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
    case 1: JS_ThrowTypeError(ctx, "%s", message); break;
    case 2: JS_ThrowRangeError(ctx, "%s", message); break;
    case 3: JS_ThrowSyntaxError(ctx, "%s", message); break;
    case 4: JS_ThrowReferenceError(ctx, "%s", message); break;
    case 5: JS_ThrowInternalError(ctx, "%s", message); break;
    default: JS_ThrowPlainError(ctx, "%s", message); break;
    }
    if (strlen(message) > 254) {
        JSValue error = JS_GetException(ctx);
        if (JS_IsObject(error))
            JS_DefinePropertyValueStr(ctx, error, "message", JS_NewString(ctx, message), JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_Throw(ctx, error);
    }
    return JS_EXCEPTION;
}

/* The days from 1970-01-01 to a date. */
static int64_t sb_days(int64_t year, int month, int day)
{
    int64_t y = month > 2 ? year : year - 1;
    int64_t era = (y >= 0 ? y : y - 399) / 400;
    int64_t of_era = y - era * 400;
    int64_t of_year = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
    return era * 146097 + of_era * 365 + of_era / 4 - of_era / 100 + of_year - 719468;
}

/* When the clocks change in a year, in seconds of local time. at: the month, the day of the week (Sunday is 0), its week in
   the month (5 is the last one), the hour, the minute and the second. Go's pseudoUnix (time/zoneinfo_windows.go). */
static int64_t sb_clock_change(int64_t year, const int *at)
{
    int64_t first = sb_days(year, at[0], 1);
    int weekday = (int)(((first + 4) % 7 + 7) % 7);
    int day = 1 + (at[1] - weekday + 7) % 7;
    if (at[2] < 5) {
        day += (at[2] - 1) * 7;
    } else {
        int64_t days = (at[0] == 12 ? sb_days(year + 1, 1, 1) : sb_days(year, at[0] + 1, 1)) - first;
        day += 28;
        if (day > days)
            day -= 7;
    }
    return (first + day - 1) * 86400 + at[3] * 3600 + at[4] * 60 + at[5];
}

/*
 * The minutes from local time to UTC at a time (milliseconds since 1970), as Go works them out from Windows' rule for this
 * year (initLocalFromTZI): it counts for the 100 years on each side. zone is what TIME_ZONE_INFORMATION holds: Bias,
 * StandardBias, DaylightBias, then the changes to standard and to daylight time as above, with month 0 for none.
 */
SB_EXPORT int sb_js_zone_offset(int64_t ms, int this_year, const int *zone)
{
    int standard = zone[0] + zone[1], daylight = zone[0] + zone[2];
    const int *first = zone + 3, *second = zone + 9;
    int after_first = standard, after_second = daylight, i;
    int64_t t = ms / 1000 - (ms % 1000 < 0), year;
    if (zone[3] == 0)
        return zone[0];
    if (first[0] > second[0]) {
        first = zone + 9, second = zone + 3;
        after_first = daylight, after_second = standard;
    }
    year = 1971 + t / 31556952; /* this year, or one beside it */
    if (year > this_year + 99)
        year = this_year + 99;
    for (i = 0; i < 4 && year >= this_year - 100; i++, year--) {
        if (t >= sb_clock_change(year, second) + (int64_t)after_first * 60)
            return after_second;
        if (t >= sb_clock_change(year, first) + (int64_t)after_second * 60)
            return after_first;
    }
    return standard;
}
