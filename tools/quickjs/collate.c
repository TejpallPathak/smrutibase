/*
 * String.prototype.localeCompare as PocketBase's JavaScript engine (goja) has it: the order of Unicode's root collation, so
 * that a hook that sorts names with a.localeCompare(b) gives the same list. QuickJS-ng itself compares code points: "Zoe"
 * came before "anna", and "Émile" after "Zoe".
 *
 * A port of what golang.org/x/text/collate does for the language "und" with its default options, which compare the
 * primary weights (letters), then the secondary (accents), then the tertiary ones (upper and lower case); the
 * functions keep Go's names. The tables are generated (collate-tables.h, tools/gen-go-collate.mjs). Included by engine.c
 * after the engine, whose Unicode functions it uses.
 *
 * Copyright 2012, 2013 The Go Authors. All rights reserved. BSD 3-Clause license (THIRD-PARTY-NOTICES.md).
 */
#include "collate-tables.h"

typedef uint32_t SbElem;

#define SB_CE_TYPE_MASK 0xC0000000u
#define SB_CE_TYPE1 0x40000000u
#define SB_CE_TYPE3OR4 0x80000000u
#define SB_CE_TYPE4 0xA0000000u
#define SB_PRIMARY_MASK 0x3FFFFE00u

static int sb_elem_ccc(SbElem ce)
{
    if (!(ce & SB_CE_TYPE3OR4))
        return 0;
    return (ce & SB_CE_TYPE4) == SB_CE_TYPE3OR4 ? (uint8_t)(ce >> 16) : (uint8_t)(ce >> 20);
}

static int sb_elem_primary(SbElem ce)
{
    if (ce >= 0x80000000u)
        return ce > 0xA0000000u ? 0 : (uint16_t)ce;
    return (int)((ce & SB_PRIMARY_MASK) >> 9);
}

static int sb_elem_secondary(SbElem ce)
{
    switch (ce & SB_CE_TYPE_MASK) {
    case SB_CE_TYPE1:
        return (uint8_t)ce;
    case 0:
        return 0x20 - 4 + (int)((ce >> 5) & 0xF);
    case SB_CE_TYPE3OR4:
        return ce < SB_CE_TYPE4 ? 0x20 : (int)((ce >> 8) & 0xFFF);
    default:
        return 0;
    }
}

static int sb_elem_tertiary(SbElem ce)
{
    if (!(ce & 0x40000000u)) {
        if (!(ce & SB_CE_TYPE3OR4))
            return ce & 0x1F;
        if ((ce & SB_CE_TYPE4) == SB_CE_TYPE4)
            return (uint8_t)ce;
        return (ce >> 24) & 0x1F;
    }
    return (ce & SB_CE_TYPE_MASK) == SB_CE_TYPE1 ? 2 : 0;
}

static SbElem sb_elem_update_tertiary(SbElem ce, uint32_t t)
{
    if ((ce & SB_CE_TYPE_MASK) == SB_CE_TYPE1)
        ce = (ce & SB_PRIMARY_MASK) | (uint32_t)(uint8_t)((uint8_t)ce - (0x20 - 4)) << 5;
    else if ((ce & 0xE0000000u) == SB_CE_TYPE3OR4)
        return (ce & ~(0x1Fu << 24)) | t << 24;
    else
        ce &= ~0x1Fu;
    return ce | t;
}

/* A text and its collation elements, made as they are needed. */
typedef struct {
    JSContext *ctx;
    uint8_t *text;
    SbElem *elems;
    int size, next;          /* of the text */
    int count, room;         /* of the elements */
    int n, pce;              /* the elements whose order is certain, and the next one to look at */
    bool failed;             /* no memory */
    SbElem few[64];
    uint8_t few_text[128];
} SbCollateIter;

static void sb_iter_push(SbCollateIter *i, SbElem ce)
{
    if (i->count == i->room) {
        int room = i->room * 2;
        SbElem *more = i->elems == i->few ? js_malloc(i->ctx, sizeof(SbElem) * room) : js_realloc(i->ctx, i->elems, sizeof(SbElem) * room);
        if (more == NULL) {
            i->failed = true;
            return;
        }
        if (i->elems == i->few)
            memcpy(more, i->few, sizeof(i->few));
        i->elems = more;
        i->room = room;
    }
    i->elems[i->count++] = ce;
}

/* The element of the first character of a valid UTF-8 text, and the character's length. */
static SbElem sb_collate_lookup(const uint8_t *s, int *size)
{
    uint32_t c = s[0], i;
    if (c < 0x80) {
        *size = 1;
        return sb_collate_values[c];
    }
    i = sb_collate_leads[c - 0xC0];
    *size = 2;
    if (c >= 0xE0) {
        i = sb_collate_index[(i << 6) + (s[1] & 0x3F)];
        *size = 3;
    }
    if (c >= 0xF0) {
        i = sb_collate_index[(i << 6) + (s[2] & 0x3F)];
        *size = 4;
    }
    return sb_collate_values[128 + (i << 6) + (s[*size - 1] & 0x3F)];
}

static uint32_t sb_utf8_rune(const uint8_t *s)
{
    if (s[0] < 0x80)
        return s[0];
    if (s[0] < 0xE0)
        return (uint32_t)(s[0] & 0x1F) << 6 | (s[1] & 0x3F);
    if (s[0] < 0xF0)
        return (uint32_t)(s[0] & 0x0F) << 12 | (uint32_t)(s[1] & 0x3F) << 6 | (s[2] & 0x3F);
    return (uint32_t)(s[0] & 0x07) << 18 | (uint32_t)(s[1] & 0x3F) << 12 | (uint32_t)(s[2] & 0x3F) << 6 | (s[3] & 0x3F);
}

static int sb_utf8_size(uint8_t c) { return c < 0x80 ? 1 : c < 0xE0 ? 2 : c < 0xF0 ? 3 : 4; }

/* The primary weight of a character that isn't in the table. */
static int sb_implicit_primary(uint32_t r)
{
    for (size_t i = 0; i < countof(sb_collate_ideographs); i += 2) {
        if (r >= sb_collate_ideographs[i] && r <= sb_collate_ideographs[i + 1])
            return (int)r + ((r >= 0x4E00 && r <= 0x9FFF) || (r >= 0xF900 && r <= 0xFAFF) ? 0x10000 : 0x20000);
    }
    return (int)r + 0x50000;
}

/* Walks the bytes that make a contraction: the states are {low, high, next, index}, `next` states follow on a byte. */
typedef struct {
    const uint8_t *states, *s;
    int len, n, index, pindex;
    bool done;
} SbCollateScan;

static int sb_collate_scan(SbCollateScan *z, int p)
{
    int start = p, n = z->n;
    const uint8_t *states = z->states;
    for (int i = 0; i < n && p < z->len;) {
        const uint8_t *e = states + i * 4;
        uint8_t c = z->s[p];
        if (c == e[0]) {
            p++;
            if (e[3] != 0xFF) {
                z->index = e[3];
                z->pindex = p;
            }
            if (e[2] == 0) {
                z->done = true;
                return p;
            }
            states += (e[1] + n) * 4;
            n = e[2];
            i = 0;
            if (p >= z->len || (z->s[p] & 0xC0) != 0x80) {
                z->states = states;
                z->n = n;
                start = p;
            }
            continue;
        }
        if (c > e[0] && e[2] == 0 && c <= e[1]) {
            p++;
            z->done = true;
            z->index = c - e[0] + e[3];
            z->pindex = p;
            return p;
        }
        i++;
    }
    return start;
}

static void sb_append_expansion(SbCollateIter *w, SbElem ce)
{
    const uint32_t *e = sb_collate_expand + (uint16_t)ce;
    for (uint32_t i = 1; i <= e[0]; i++)
        sb_iter_push(w, e[i]);
}

static int sb_append_next(SbCollateIter *w, const uint8_t *s, int len);

static int sb_match_contraction(SbCollateIter *w, SbElem ce, const uint8_t *s, int len)
{
    int offset = (ce >> 16) & 0x1FFF, p, held = 0, kept = 0;
    uint8_t buf[160];
    SbCollateScan scan = { sb_collate_states + ((ce >> 4) & 0xFFF) * 4, s, len, (int)(ce & 15), 0, 0, false };
    p = sb_collate_scan(&scan, 0);
    /* by now either the longest match is found, or accents that don't belong to it stand in between */
    if (!scan.done && p < len && s[p] >= 0x80) {
        int from = p, ccc = unicode_get_cc(sb_utf8_rune(s + p)), last = ccc;
        p += sb_utf8_size(s[p]);
        if (ccc != 0) {
            int end = p, marks = 0;
            while (end < len && unicode_get_cc(sb_utf8_rune(s + end)) != 0 && ++marks <= 30)
                end += sb_utf8_size(s[end]);
            scan.len = end;
            while (p < scan.len && !scan.done && s[p] >= 0x80) {
                int q;
                ccc = unicode_get_cc(sb_utf8_rune(s + p));
                if (ccc == 0 || last >= ccc)
                    break;
                last = ccc;
                q = sb_collate_scan(&scan, p);
                if (q != p) {
                    if (held + (p - from) > (int)sizeof(buf))
                        break;
                    memcpy(buf + held, s + from, p - from);
                    held += p - from;
                    if (scan.pindex == q)
                        kept = held;
                    p = from = q;
                } else {
                    p += sb_utf8_size(s[p]);
                }
            }
        }
    }
    ce = sb_collate_contract[scan.index + offset];
    if (ce <= 0xAFFFFFFFu)
        sb_iter_push(w, ce);
    else
        sb_append_expansion(w, ce);
    /* the accents that were jumped over follow the contraction */
    for (int at = 0; at < kept;)
        at += sb_append_next(w, buf + at, kept - at);
    return scan.pindex;
}

/* Adds the elements of the text's first characters and gives how many bytes these are. */
static int sb_append_next(SbCollateIter *w, const uint8_t *s, int len)
{
    int size;
    SbElem ce = sb_collate_lookup(s, &size);
    if (ce <= 0xAFFFFFFFu) {
        if (ce == 0)
            ce = SB_CE_TYPE1 | (uint32_t)sb_implicit_primary(sb_utf8_rune(s)) << 9 | 0x20;
        sb_iter_push(w, ce);
    } else if (ce <= 0xDFFFFFFFu) {
        size += sb_match_contraction(w, ce, s + size, len - size);
    } else if (ce <= 0xEFFFFFFFu) {
        sb_append_expansion(w, ce);
    } else {
        /* the character's compatibility decomposition, with the tertiary weights that stand in the table */
        uint32_t rune = sb_utf8_rune(s), *parts;
        int first = w->count, n = unicode_normalize(&parts, &rune, 1, UNICODE_NFKD, w->ctx, (DynBufReallocFunc *)js_realloc);
        if (n < 0) {
            w->failed = true;
            return size;
        }
        if (n != 1 || parts[0] != rune) {
            uint8_t text[4 * 32];
            int bytes = 0;
            for (int i = 0; i < n && bytes + 4 <= (int)sizeof(text); i++)
                bytes += (int)utf8_encode(text + bytes, parts[i]);
            for (int at = 0; at < bytes;)
                at += sb_append_next(w, text + at, bytes - at);
        }
        js_free(w->ctx, parts);
        for (int i = first; i < w->count; i++)
            w->elems[i] = sb_elem_update_tertiary(w->elems[i], i == first ? (uint8_t)ce : i == first + 1 ? (uint8_t)(ce >> 8) : 0x1F);
    }
    return size;
}

static bool sb_iter_append(SbCollateIter *i)
{
    if (i->next >= i->size || i->failed)
        return false;
    i->next += sb_append_next(i, i->text + i->next, i->size - i->next);
    return true;
}

/* Makes the order of more elements certain: accents are put into the order of their classes first. */
static bool sb_iter_next(SbCollateIter *i)
{
    if (i->n == i->count && !sb_iter_append(i))
        return false;
    if (i->failed || i->count == 0)
        return false;
    int prev = sb_elem_ccc(i->elems[i->count - 1]);
    if (prev == 0) {
        i->n = i->count;
        return true;
    }
    if (sb_elem_ccc(i->elems[i->n]) == 0) {
        for (i->n++; i->n < i->count && sb_elem_ccc(i->elems[i->n]) == 0; i->n++)
            ;
        return true;
    }
    for (;;) {
        int p = i->count, ccc;
        if (!sb_iter_append(i) || i->failed)
            break;
        ccc = sb_elem_ccc(i->elems[p]);
        if (ccc == 0 || i->count - i->n > 30) {
            i->n = p;
            return true;
        }
        if (ccc < prev) {
            /* the elements of this accent go before those with a higher class */
            int added = i->count - p, k = p;
            SbElem moved[32];
            for (p--; p > i->n && ccc < sb_elem_ccc(i->elems[p - 1]); p--)
                ;
            if (added <= (int)countof(moved)) {
                memcpy(moved, i->elems + k, sizeof(SbElem) * added);
                memmove(i->elems + p + added, i->elems + p, sizeof(SbElem) * (k - p));
                memcpy(i->elems + p, moved, sizeof(SbElem) * added);
            }
        } else {
            prev = ccc;
        }
    }
    bool more = i->count != i->n;
    i->n = i->count;
    return more;
}

static int sb_iter_primary(SbCollateIter *i)
{
    do {
        while (i->pce < i->n) {
            int v = sb_elem_primary(i->elems[i->pce++]);
            if (v != 0)
                return v;
        }
    } while (sb_iter_next(i));
    return 0;
}

static int sb_iter_weight(SbCollateIter *i, int (*weight)(SbElem))
{
    while (i->pce < i->count) {
        int v = weight(i->elems[i->pce++]);
        if (v != 0)
            return v;
    }
    return 0;
}

/* The text in the decomposed form, as UTF-8. Half a surrogate pair is U+FFFD, as in goja's strings for Go. */
static bool sb_iter_init(SbCollateIter *i, JSContext *ctx, JSString *p)
{
    memset(i, 0, offsetof(SbCollateIter, few));
    i->ctx = ctx;
    i->text = i->few_text;
    i->elems = i->few;
    i->room = countof(i->few);
    int len = p->len, k;
    bool ascii = !p->is_wide_char;
    for (k = 0; ascii && k < len; k++)
        ascii = str8(p)[k] < 0x80;
    if (ascii) {
        if (len > (int)sizeof(i->few_text) && (i->text = js_malloc(ctx, len)) == NULL)
            return false;
        memcpy(i->text, str8(p), len);
        i->size = len;
        return true;
    }
    uint32_t *all, *parts;
    len = to_utf32_buf(ctx, p, &all);
    if (len < 0)
        return false;
    for (k = 0; k < len; k++)
        if (all[k] >= 0xD800 && all[k] <= 0xDFFF)
            all[k] = 0xFFFD;
    len = unicode_normalize(&parts, all, len, UNICODE_NFD, ctx, (DynBufReallocFunc *)js_realloc);
    js_free(ctx, all);
    if (len < 0)
        return false;
    if (len * 4 > (int)sizeof(i->few_text) && (i->text = js_malloc(ctx, (size_t)len * 4)) == NULL) {
        js_free(ctx, parts);
        return false;
    }
    for (k = 0; k < len; k++)
        i->size += (int)utf8_encode(i->text + i->size, parts[k]);
    js_free(ctx, parts);
    return true;
}

static void sb_iter_free(SbCollateIter *i)
{
    if (i->text != i->few_text)
        js_free(i->ctx, i->text);
    if (i->elems != i->few)
        js_free(i->ctx, i->elems);
}

static int sb_collate_compare(SbCollateIter *a, SbCollateIter *b)
{
    static int (*const levels[])(SbElem) = { sb_elem_secondary, sb_elem_tertiary };
    int x, y;
    do {
        x = sb_iter_primary(a);
        y = sb_iter_primary(b);
        if (x != y)
            return x < y ? -1 : 1;
    } while (x != 0);
    for (size_t level = 0; level < countof(levels); level++) {
        a->pce = b->pce = 0;
        do {
            x = sb_iter_weight(a, levels[level]);
            y = sb_iter_weight(b, levels[level]);
            if (x != y)
                return x < y ? -1 : 1;
        } while (x != 0);
    }
    return 0;
}

static JSValue js_string_localeCompare(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)argc;
    (void)sb_engine_localeCompare; /* the engine's own, which nothing calls now */
    JSValue ret = JS_EXCEPTION, s, t;
    SbCollateIter a, b;
    s = JS_ToStringCheckObject(ctx, this_val);
    if (JS_IsException(s))
        return s;
    t = JS_ToString(ctx, argv[0]);
    if (JS_IsException(t)) {
        JS_FreeValue(ctx, s);
        return t;
    }
    if (sb_iter_init(&a, ctx, JS_VALUE_GET_STRING(s))) {
        if (sb_iter_init(&b, ctx, JS_VALUE_GET_STRING(t))) {
            int order = sb_collate_compare(&a, &b);
            if (!a.failed && !b.failed)
                ret = js_int32(order);
        }
        sb_iter_free(&b);
    }
    sb_iter_free(&a);
    JS_FreeValue(ctx, s);
    JS_FreeValue(ctx, t);
    return ret;
}
