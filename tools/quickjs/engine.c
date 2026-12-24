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
 * MIT license, Copyright (c) 2026 Tejpal Pathak (LICENSE).
 */
#include "quickjs-amalgam.c"

#if defined(_WIN32)
#define SB_ENGINE_EXPORT
#else
#define SB_ENGINE_EXPORT __attribute__((visibility("default")))
#endif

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
