/*
 * QuickJS-ng's amalgamation with the SmrutiBase helpers that need the engine's internals, compiled in its place into
 * the static library (tools/quickjs/build-static.sh and build-static.cmd). The helpers read the interpreter's stack
 * frames, so they are built from the same source as the engine. Everything that needs only the public API stays in
 * glue.c.
 *
 * sb_js_caller_throws: whether a failed assignment in the running host function (a setter, or a Proxy trap) must
 * throw. goja lets a sloppy-mode script assign a value of the wrong type to a Go struct field or slice element without
 * a word and throws a TypeError at a strict-mode one, and its built-in functions (Array.prototype.push, splice,
 * Object.assign, Object.defineProperty) always ask it to throw; the binding's setters and traps do the same.
 * QuickJS-ng runs every host function in a frame of its own, so the caller's frame (the previous one) is the one to
 * read: strict-mode code, or a built-in function (a frame without bytecode).
 *
 * sb_js_go_struct_exotic: the exotic methods of the binding's "Go struct" host objects: a property the object doesn't
 * have can't be added. goja ignores the assignment in sloppy mode and throws "Cannot assign to property x of a host
 * object" in strict mode (or always, for callers that ask, such as Object.assign); QuickJS-ng calls set_property in
 * the caller's frame, so is_strict_mode sees that code.
 *
 * sb_js_go_object_exotic, sb_js_set_go_keys: the objects of the binding's classes, which show their fields and methods as
 * goja does (below).
 *
 * sb_js_set_host_equal: how two objects for Go values are compared (below).
 *
 * sb_zone_at: the time zone of a date on Windows (below).
 *
 * collate.c: String.prototype.localeCompare in the order of PocketBase's engine.
 *
 * MIT license, Copyright (c) 2026 Tejpal Pathak (LICENSE).
 */
#include "quickjs.h"

/* The engine's own localeCompare is a function-like use of the name (its definition) and stays under another one; the list of
 * String's methods only names it, and gets the one in collate.c. */
static JSValue js_string_localeCompare(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv);
#define js_string_localeCompare(...) sb_engine_localeCompare(__VA_ARGS__)

/*
 * goja makes a new object each time a Go value reaches a script, and compares what two such objects hold: info.mode() ===
 * info.mode() is true. So does this engine: every comparison goes through its js_strict_eq2, which these macros put
 * sb_strict_eq in front of, without a change to the source. They tell the two apart by the last argument: in the
 * function's own declaration and definition it is "JSStrictEqModeEnum eq_mode", which leaves the engine's function there
 * under the name eq_mode; in a call it is one of the three modes.
 */
static bool sb_strict_eq(JSContext *ctx, JSValueConst a, JSValueConst b, bool zero);
static bool sb_same_value(JSContext *ctx, JSValueConst a, JSValueConst b);
#define js_strict_eq2(ctx, a, b, mode) SB_EQ_##mode(ctx, a, b, mode)
#define SB_EQ_JSStrictEqModeEnum
#define SB_EQ_JS_EQ_STRICT(ctx, a, b, mode) sb_strict_eq(ctx, a, b, false)
#define SB_EQ_JS_EQ_SAME_VALUE(ctx, a, b, mode) sb_same_value(ctx, a, b)
#define SB_EQ_JS_EQ_SAME_VALUE_ZERO(ctx, a, b, mode) sb_strict_eq(ctx, a, b, true)

#if defined(_WIN32)
#include <winsock2.h>
#include <windows.h>

/*
 * On Windows the engine's getTimezoneOffset(time) asks GetTimeZoneInformation, which only knows whether it is daylight time
 * now: in winter every date in summer is an hour off, and the other way round. This macro puts sb_zone_at there, with the
 * function's own argument, and gives it the offset at that time (glue.c), as goja has it from Go.
 */
int sb_js_zone_offset(int64_t ms, int this_year, const int *zone);

static DWORD sb_zone_at(int64_t time, TIME_ZONE_INFORMATION *t)
{
    SYSTEMTIME now, *s = &t->StandardDate, *d = &t->DaylightDate;
    DWORD r = GetTimeZoneInformation(t);
    if (r == TIME_ZONE_ID_INVALID)
        return r;
    GetSystemTime(&now);
    {
        const int zone[] = {
            t->Bias, t->StandardBias, t->DaylightBias,
            s->wMonth, s->wDayOfWeek, s->wDay, s->wHour, s->wMinute, s->wSecond,
            d->wMonth, d->wDayOfWeek, d->wDay, d->wHour, d->wMinute, d->wSecond,
        };
        t->Bias = sb_js_zone_offset(time, now.wYear, zone);
    }
    return TIME_ZONE_ID_STANDARD;
}
#define GetTimeZoneInformation(t) sb_zone_at(time, t)
#endif

#include "quickjs-amalgam.c"

#undef js_strict_eq2
#undef GetTimeZoneInformation
#undef js_string_localeCompare

#include "collate.c"

#if defined(_WIN32)
#define SB_ENGINE_EXPORT
#else
#define SB_ENGINE_EXPORT __attribute__((visibility("default")))
#endif

/* The finalizer of the binding's host object classes, which tells them from the others, and its comparison of two of them. */
static JSClassFinalizer *sb_host_finalizer;
static int (*sb_host_equal)(void *a, void *b);

SB_ENGINE_EXPORT void sb_js_set_host_equal(JSClassFinalizer *finalizer, int (*equal)(void *a, void *b))
{
    sb_host_finalizer = finalizer;
    sb_host_equal = equal;
}

/*
 * What the binding keeps for the Go value an object stands for, or NULL: a host object, a Go list, which is an array (or a
 * Proxy over one), or a Go map, a Proxy over a plain object. Lists and maps are marked with a host object under the symbol
 * whose atom the binding set as the runtime's opaque value.
 */
static void *sb_go_value(JSContext *ctx, JSObject *p)
{
    bool marked = p->class_id == JS_CLASS_ARRAY;
    if (p->class_id == JS_CLASS_PROXY) {
        JSProxyData *s = p->u.opaque;
        if (s == NULL || s->is_revoked || JS_VALUE_GET_TAG(s->target) != JS_TAG_OBJECT)
            return NULL;
        p = JS_VALUE_GET_OBJ(s->target);
        marked = p->class_id == JS_CLASS_ARRAY || p->class_id == JS_CLASS_OBJECT;
        if (!marked)
            return NULL;
    }
    if (marked) {
        JSAtom mark = (JSAtom)(uintptr_t)JS_GetRuntimeOpaque(ctx->rt);
        JSProperty *pr;
        JSShapeProperty *prs = mark == JS_ATOM_NULL ? NULL : find_own_property(&pr, p, mark);
        if (prs == NULL || (prs->flags & JS_PROP_TMASK) != 0 || JS_VALUE_GET_TAG(pr->u.value) != JS_TAG_OBJECT)
            return NULL;
        p = JS_VALUE_GET_OBJ(pr->u.value);
    }
    return ctx->rt->class_array[p->class_id].finalizer == sb_host_finalizer ? p->u.opaque : NULL;
}

/* Whether two different values are objects for the same Go value: a plain object, the usual case, is none. */
static inline bool sb_maybe_go(JSValueConst a, JSValueConst b)
{
    return JS_VALUE_GET_TAG(a) == JS_TAG_OBJECT && JS_VALUE_GET_TAG(b) == JS_TAG_OBJECT &&
        JS_VALUE_GET_OBJ(a)->class_id != JS_CLASS_OBJECT && JS_VALUE_GET_OBJ(b)->class_id != JS_CLASS_OBJECT;
}

static no_inline bool sb_go_equal(JSContext *ctx, JSValueConst a, JSValueConst b)
{
    if (sb_host_equal == NULL)
        return false;
    void *x = sb_go_value(ctx, JS_VALUE_GET_OBJ(a));
    if (x == NULL)
        return false;
    void *y = sb_go_value(ctx, JS_VALUE_GET_OBJ(b));
    return y != NULL && sb_host_equal(x, y);
}

/*
 * `zero`: +0 and -0 are the same and so are two NaN, which Array.prototype.includes asks for, and a Map or a Set for its
 * keys. goja finds a key by the object's address, so there only the object itself counts.
 */
static bool sb_strict_eq(JSContext *ctx, JSValueConst a, JSValueConst b, bool zero)
{
    if (eq_mode(ctx, a, b, zero ? JS_EQ_SAME_VALUE_ZERO : JS_EQ_STRICT))
        return true;
    if (likely(!sb_maybe_go(a, b)))
        return false;
    if (zero) {
        JSStackFrame *sf = ctx->rt->current_stack_frame;
        JSObject *f = sf && JS_VALUE_GET_TAG(sf->cur_func) == JS_TAG_OBJECT ? JS_VALUE_GET_OBJ(sf->cur_func) : NULL;
        if (!f || f->class_id != JS_CLASS_C_FUNCTION || f->u.cfunc.c_function.generic != js_array_includes)
            return false;
    }
    return sb_go_equal(ctx, a, b);
}

static bool sb_same_value(JSContext *ctx, JSValueConst a, JSValueConst b)
{
    return eq_mode(ctx, a, b, JS_EQ_SAME_VALUE) || (sb_maybe_go(a, b) && sb_go_equal(ctx, a, b));
}

SB_ENGINE_EXPORT int sb_js_caller_throws(JSContext *ctx)
{
    JSStackFrame *sf = ctx->rt->current_stack_frame;
    if (sf == NULL || sf->prev_frame == NULL)
        return 0;
    JSStackFrame *caller = sf->prev_frame;
    if (JS_VALUE_GET_TAG(caller->cur_func) == JS_TAG_OBJECT &&
        !js_class_has_bytecode(JS_VALUE_GET_OBJ(caller->cur_func)->class_id))
        return 1;
    return caller->is_strict_mode;
}

static int sb_go_struct_set_property(JSContext *ctx, JSValueConst obj, JSAtom atom, JSValueConst value,
                                     JSValueConst receiver, int flags)
{
    (void)obj;
    (void)value;
    (void)receiver;
    if ((flags & JS_PROP_THROW) || ((flags & JS_PROP_THROW_STRICT) && is_strict_mode(ctx))) {
        const char *name = JS_AtomToCString(ctx, atom);
        JS_ThrowTypeError(ctx, "Cannot assign to property %s of a host object", name ? name : "");
        if (name)
            JS_FreeCString(ctx, name);
        return -1;
    }
    return false;
}

static const JSClassExoticMethods sb_go_struct_exotic = {
    .set_property = sb_go_struct_set_property,
};

SB_ENGINE_EXPORT const JSClassExoticMethods *sb_js_go_struct_exotic(void)
{
    return &sb_go_struct_exotic;
}

/*
 * Go objects: the binding's host objects for Go values with fields and methods. Their members live on a prototype that
 * every object of the class shares, as accessors (fields) and functions (methods). The exotic methods below show them
 * as goja shows a wrapped Go value, whose fields and methods are its own enumerable properties:
 *
 *  - Object.keys, for...in, a spread, hasOwnProperty and `in` see the members, in goja's order (the struct's fields, then
 *    the methods by name): the list that sb_js_set_go_keys gave the prototype;
 *  - a method that is read and not called at once (const { get } = record) stays bound to its object. A method call
 *    (record.get("x")) gets the shared function: the interpreter reads it with an opcode of its own;
 *  - a property the object doesn't have can't be added, a method can't be replaced and no member can be deleted, with
 *    goja's error in strict-mode code;
 *  - an object that inherits from one (Object.create(record)) uses its members, and keeps what is set on it to itself.
 *
 * A member is a non-configurable property of the prototype or of one it inherits from; what the binding adds for itself
 * (toJSON, toString, valueOf) is configurable, and Object.prototype's own properties are too.
 */
typedef struct {
    uint32_t count;
    JSAtom keys[];
} SbGoKeys;

static JSShapeProperty *sb_go_member(JSObject *p, JSProperty **ppr, JSAtom atom)
{
    for (JSObject *q = p->shape->proto; q != NULL; q = q->shape->proto) {
        JSShapeProperty *prs = find_own_property(ppr, q, atom);
        if (prs)
            return (prs->flags & JS_PROP_CONFIGURABLE) ? NULL : prs;
    }
    return NULL;
}

/*
 * Whether the running bytecode reads `atom` to call it as a method: OP_get_field2 with that name, or OP_get_array_el2, and
 * then the first argument or the call. A destructuring reads with the same two, but its next opcode takes the value off the
 * stack, which no argument starts with.
 */
static bool sb_is_method_call(JSContext *ctx, JSAtom atom)
{
    JSStackFrame *sf = ctx->rt->current_stack_frame;
    if (sf == NULL || JS_VALUE_GET_TAG(sf->cur_func) != JS_TAG_OBJECT)
        return false;
    JSObject *f = JS_VALUE_GET_OBJ(sf->cur_func);
    if (!js_class_has_bytecode(f->class_id))
        return false;
    const uint8_t *start = f->u.func.function_bytecode->byte_code_buf, *pc = sf->cur_pc;
    if (pc == NULL)
        return false;
    if (pc[0] != OP_call_method && pc[0] != OP_tail_call_method && short_opcode_info(pc[0]).n_pop != 0)
        return false;
    if (pc - start >= 5 && pc[-5] == OP_get_field2 && get_u32(pc - 4) == atom)
        return true;
    /* a spread reads properties too, with an operand byte after its opcode */
    return pc - start >= 2 && pc[-1] == OP_get_array_el2 && pc[-2] != OP_copy_data_properties;
}

/* A member's value: a field's, or the method bound to the object. */
static JSValue sb_go_member_value(JSContext *ctx, JSValueConst obj, JSShapeProperty *prs, JSProperty *pr)
{
    if ((prs->flags & JS_PROP_TMASK) != JS_PROP_GETSET)
        return js_function_bind(ctx, pr->u.value, 1, &obj);
    if (pr->u.getset.getter == NULL)
        return JS_UNDEFINED;
    return JS_CallFree(ctx, js_dup(JS_MKPTR(JS_TAG_OBJECT, pr->u.getset.getter)), obj, 0, NULL);
}

/* `receiver` is another object when that one inherits from this one; the members still work on this one. */
static JSValue sb_go_object_get_property(JSContext *ctx, JSValueConst obj, JSAtom atom, JSValueConst receiver)
{
    JSObject *p = JS_VALUE_GET_OBJ(obj), *proto = p->shape->proto;
    JSProperty *pr;
    JSShapeProperty *prs = sb_go_member(p, &pr, atom);
    if (prs) {
        if ((prs->flags & JS_PROP_TMASK) == 0 && JS_VALUE_GET_TAG(receiver) == JS_TAG_OBJECT &&
            JS_VALUE_GET_OBJ(receiver) == p && sb_is_method_call(ctx, atom))
            return js_dup(pr->u.value);
        return sb_go_member_value(ctx, obj, prs, pr);
    }
    return proto ? JS_GetPropertyInternal(ctx, JS_MKPTR(JS_TAG_OBJECT, proto), atom, receiver, false) : JS_UNDEFINED;
}

static int sb_go_refuse(JSContext *ctx, JSAtom atom, int flags, const char *format)
{
    if ((flags & JS_PROP_THROW) || ((flags & JS_PROP_THROW_STRICT) && is_strict_mode(ctx))) {
        const char *name = JS_AtomToCString(ctx, atom);
        JS_ThrowTypeError(ctx, format, name ? name : "");
        if (name)
            JS_FreeCString(ctx, name);
        return -1;
    }
    return false;
}

static int sb_go_object_set_property(JSContext *ctx, JSValueConst obj, JSAtom atom, JSValueConst value,
                                     JSValueConst receiver, int flags)
{
    bool self = JS_VALUE_GET_TAG(receiver) == JS_TAG_OBJECT && JS_VALUE_GET_OBJ(receiver) == JS_VALUE_GET_OBJ(obj);
    JSProperty *pr;
    JSShapeProperty *prs = sb_go_member(JS_VALUE_GET_OBJ(obj), &pr, atom);
    if (self && prs && (prs->flags & JS_PROP_TMASK) == JS_PROP_GETSET && pr->u.getset.setter)
        return call_setter(ctx, pr->u.getset.setter, receiver, js_dup(value), flags);
    if (!self && JS_VALUE_GET_TAG(receiver) != JS_TAG_OBJECT)
        return sb_go_refuse(ctx, atom, flags, "Cannot assign to property %s of a host object");
    /* a symbol is an ordinary property, and an object that inherits from this one gets a property of its own */
    if (!self || JS_AtomGetKind(ctx, atom) == JS_ATOM_KIND_SYMBOL)
        return JS_DefineProperty(ctx, receiver, atom, value, JS_UNDEFINED, JS_UNDEFINED,
                                 JS_PROP_C_W_E | JS_PROP_HAS_VALUE | JS_PROP_HAS_CONFIGURABLE | JS_PROP_HAS_WRITABLE | JS_PROP_HAS_ENUMERABLE);
    return sb_go_refuse(ctx, atom, flags, "Cannot assign to property %s of a host object");
}

/*
 * The description of a member. A script that asks for it gets a value, as in goja; the engine's own questions
 * (Object.keys asks for one of each member) get the accessor, which runs no getter.
 */
static int sb_go_object_get_own_property(JSContext *ctx, JSPropertyDescriptor *desc, JSValueConst obj, JSAtom atom)
{
    JSProperty *pr;
    JSShapeProperty *prs = sb_go_member(JS_VALUE_GET_OBJ(obj), &pr, atom);
    if (!prs)
        return false;
    if (desc) {
        bool field = (prs->flags & JS_PROP_TMASK) == JS_PROP_GETSET;
        JSStackFrame *sf = ctx->rt->current_stack_frame;
        JSObject *f = sf && JS_VALUE_GET_TAG(sf->cur_func) == JS_TAG_OBJECT ? JS_VALUE_GET_OBJ(sf->cur_func) : NULL;
        JSCFunctionMagic *native = f && f->class_id == JS_CLASS_C_FUNCTION ? f->u.cfunc.c_function.generic_magic : NULL;
        bool asked = native == js_object_getOwnPropertyDescriptor;
        desc->value = desc->getter = desc->setter = JS_UNDEFINED;
        desc->flags = JS_PROP_ENUMERABLE;
        if (native == js_object_seal) { /* Object.freeze asks whether it can be written */
            desc->flags |= field ? JS_PROP_WRITABLE : 0;
            return true;
        }
        if (field && !asked) {
            desc->flags |= JS_PROP_GETSET;
            if (pr->u.getset.getter)
                desc->getter = js_dup(JS_MKPTR(JS_TAG_OBJECT, pr->u.getset.getter));
            if (pr->u.getset.setter)
                desc->setter = js_dup(JS_MKPTR(JS_TAG_OBJECT, pr->u.getset.setter));
        } else {
            if (field)
                desc->flags |= JS_PROP_WRITABLE;
            desc->value = sb_go_member_value(ctx, obj, prs, pr);
            if (JS_IsException(desc->value))
                return -1;
        }
    }
    return true;
}

/* Object.defineProperty: a new value for a field, nothing else. */
static int sb_go_object_define_own_property(JSContext *ctx, JSValueConst obj, JSAtom atom, JSValueConst value,
                                            JSValueConst getter, JSValueConst setter, int flags)
{
    if (JS_AtomGetKind(ctx, atom) == JS_ATOM_KIND_SYMBOL)
        return JS_DefineProperty(ctx, obj, atom, value, getter, setter, flags | JS_PROP_NO_EXOTIC);
    if (flags & (JS_PROP_HAS_GET | JS_PROP_HAS_SET))
        return sb_go_refuse(ctx, atom, flags, "Host objects do not support accessor properties");
    if ((flags & JS_PROP_HAS_WRITABLE) && !(flags & JS_PROP_WRITABLE))
        return sb_go_refuse(ctx, atom, flags, "Host object field %s cannot be made read-only");
    if ((flags & JS_PROP_HAS_CONFIGURABLE) && (flags & JS_PROP_CONFIGURABLE))
        return sb_go_refuse(ctx, atom, flags, "Host object field %s cannot be made configurable");
    JSProperty *pr;
    JSShapeProperty *prs = sb_go_member(JS_VALUE_GET_OBJ(obj), &pr, atom);
    if (prs && (prs->flags & JS_PROP_TMASK) == JS_PROP_GETSET && pr->u.getset.setter) {
        if (!(flags & JS_PROP_HAS_VALUE))
            return true; /* only the attributes, which are as they are: the field keeps its value */
        return call_setter(ctx, pr->u.getset.setter, obj, js_dup(value), flags);
    }
    return sb_go_refuse(ctx, atom, flags, "Cannot define property '%s' on a host object");
}

static int sb_go_object_delete_property(JSContext *ctx, JSValueConst obj, JSAtom atom)
{
    JSProperty *pr;
    if (!sb_go_member(JS_VALUE_GET_OBJ(obj), &pr, atom))
        return true;
    return sb_go_refuse(ctx, atom, JS_PROP_THROW_STRICT, "Cannot delete property %s from a Go type");
}

static int sb_go_object_get_own_property_names(JSContext *ctx, JSPropertyEnum **ptab, uint32_t *plen, JSValueConst obj)
{
    JSObject *p = JS_VALUE_GET_OBJ(obj);
    SbGoKeys *keys = NULL;
    *ptab = NULL;
    *plen = 0;
    /* the prototypes' class is the one registered after the objects' */
    for (JSObject *q = p->shape->proto; q != NULL && keys == NULL; q = q->shape->proto)
        if (q->class_id == p->class_id + 1)
            keys = q->u.opaque;
    if (keys == NULL || keys->count == 0)
        return 0;
    JSPropertyEnum *tab = js_malloc(ctx, sizeof(tab[0]) * keys->count);
    if (tab == NULL)
        return -1;
    for (uint32_t i = 0; i < keys->count; i++) {
        tab[i].atom = JS_DupAtom(ctx, keys->keys[i]);
        tab[i].is_enumerable = true;
    }
    *ptab = tab;
    *plen = keys->count;
    return 0;
}

static const JSClassExoticMethods sb_go_object_exotic = {
    .get_own_property = sb_go_object_get_own_property,
    .get_own_property_names = sb_go_object_get_own_property_names,
    .delete_property = sb_go_object_delete_property,
    .define_own_property = sb_go_object_define_own_property,
    .get_property = sb_go_object_get_property,
    .set_property = sb_go_object_set_property,
};

SB_ENGINE_EXPORT const JSClassExoticMethods *sb_js_go_object_exotic(void)
{
    return &sb_go_object_exotic;
}

static void sb_go_prototype_finalizer(JSRuntime *rt, JSValueConst value)
{
    SbGoKeys *keys = JS_VALUE_GET_OBJ(value)->u.opaque;
    if (keys == NULL)
        return;
    for (uint32_t i = 0; i < keys->count; i++)
        JS_FreeAtomRT(rt, keys->keys[i]);
    js_free_rt(rt, keys);
}

/* The finalizer of the prototypes' class. */
SB_ENGINE_EXPORT JSClassFinalizer *sb_js_go_prototype_finalizer(void)
{
    return sb_go_prototype_finalizer;
}

/* The members of the objects with this prototype, in order: `names` as UTF-8, each ended by a zero byte. */
SB_ENGINE_EXPORT int sb_js_set_go_keys(JSContext *ctx, JSValueConst proto, const char *names, uint32_t count)
{
    SbGoKeys *keys = js_malloc(ctx, sizeof(*keys) + sizeof(JSAtom) * count);
    if (keys == NULL)
        return -1;
    keys->count = 0;
    JS_VALUE_GET_OBJ(proto)->u.opaque = keys;
    for (; keys->count < count; keys->count++, names += strlen(names) + 1) {
        JSAtom atom = JS_NewAtom(ctx, names);
        if (atom == JS_ATOM_NULL)
            return -1;
        keys->keys[keys->count] = atom;
    }
    return 0;
}

/* A host function that every VM may call: what JS_NewCClosure got for it (opaque), and its magic number, which is 0 for a
 * function of this VM only. A method that was read from a Go object is bound to it: that object, or undefined. */
SB_ENGINE_EXPORT void *sb_js_host_function(JSContext *ctx, JSValueConst f, JSValue *self, int *magic, int *length)
{
    *self = JS_UNDEFINED;
    *magic = *length = 0;
    if (JS_VALUE_GET_TAG(f) != JS_TAG_OBJECT)
        return NULL;
    JSObject *p = JS_VALUE_GET_OBJ(f);
    JSBoundFunction *b = p->class_id == JS_CLASS_BOUND_FUNCTION ? p->u.bound_function : NULL;
    if (b) {
        if (b->argc != 0 || JS_VALUE_GET_TAG(b->func_obj) != JS_TAG_OBJECT)
            return NULL;
        p = JS_VALUE_GET_OBJ(b->func_obj);
    }
    if (p->class_id != JS_CLASS_C_CLOSURE || p->u.c_closure_record->magic == 0)
        return NULL;
    if (b)
        *self = js_dup(b->this_val);
    *magic = p->u.c_closure_record->magic;
    *length = p->u.c_closure_record->length;
    return p->u.c_closure_record->opaque;
}

/* What goja's Export makes of an object that isn't a plain one. Set *kind to
 *   1 and give the value inside a boxed number, boolean, symbol or BigInt;
 *   2 and give a new array: a Set's values, or a Map's [key, value] pairs (read from the engine's own list, so a
 *     script's changed iterator isn't asked, and no code of the script runs);
 *   3 for a boxed string, 4 for an arguments object, 0 for anything else, with undefined. */
SB_ENGINE_EXPORT JSValue sb_js_export(JSContext *ctx, JSValueConst value, int *kind)
{
    *kind = 0;
    if (JS_VALUE_GET_TAG(value) != JS_TAG_OBJECT)
        return JS_UNDEFINED;
    JSObject *p = JS_VALUE_GET_OBJ(value);
    switch (p->class_id) {
    case JS_CLASS_NUMBER:
    case JS_CLASS_BOOLEAN:
    case JS_CLASS_SYMBOL:
    case JS_CLASS_BIG_INT:
        *kind = 1;
        return js_dup(p->u.object_data);
    case JS_CLASS_STRING:
        *kind = 3;
        return JS_UNDEFINED;
    case JS_CLASS_ARGUMENTS:
    case JS_CLASS_MAPPED_ARGUMENTS:
        *kind = 4;
        return JS_UNDEFINED;
    case JS_CLASS_MAP:
    case JS_CLASS_SET:
        break;
    default:
        return JS_UNDEFINED;
    }
    *kind = 2;
    JSValue list = JS_NewArray(ctx);
    if (JS_IsException(list))
        return list;
    uint32_t index = 0;
    struct list_head *el;
    list_for_each(el, &p->u.map_state->records) {
        JSMapRecord *mr = list_entry(el, JSMapRecord, link);
        if (mr->empty)
            continue;
        JSValue item = js_dup(mr->key);
        if (p->class_id == JS_CLASS_MAP) {
            JSValue pair = JS_NewArray(ctx);
            if (JS_IsException(pair) || JS_DefinePropertyValueUint32(ctx, pair, 0, item, JS_PROP_C_W_E) < 0
                || JS_DefinePropertyValueUint32(ctx, pair, 1, js_dup(mr->value), JS_PROP_C_W_E) < 0) {
                if (JS_IsException(pair))
                    JS_FreeValue(ctx, item);
                JS_FreeValue(ctx, pair);
                JS_FreeValue(ctx, list);
                return JS_EXCEPTION;
            }
            item = pair;
        }
        if (JS_DefinePropertyValueUint32(ctx, list, index++, item, JS_PROP_C_W_E) < 0) {
            JS_FreeValue(ctx, list);
            return JS_EXCEPTION;
        }
    }
    return list;
}
