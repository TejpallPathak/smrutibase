using System.Runtime.InteropServices;

namespace SmrutiBase.Jsvm.QuickJs;

/// <summary>
/// QuickJS-ng's <c>JSValue</c> on 64-bit targets (no NaN boxing): a 64-bit union and a 64-bit tag, passed by value.
/// The tag tells what the union holds: an int32, a bool, a double, or a pointer to a reference-counted cell
/// (negative tags). A value with a negative tag is owned by whoever holds it and must be freed once
/// (<see cref="JsVm.Free"/>); values passed into a host function are borrowed.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct JSValue
{
    public readonly ulong U;
    public readonly long Tag;

    JSValue(ulong u, long tag)
    {
        U = u;
        Tag = tag;
    }

    public const int TagBigInt = -9, TagSymbol = -8, TagString = -7, TagStringRope = -6, TagObject = -1;
    public const int TagInt = 0, TagBool = 1, TagNull = 2, TagUndefined = 3, TagUninitialized = 4, TagException = 6, TagShortBigInt = 7, TagFloat64 = 8;

    public static JSValue Undefined => new(0, TagUndefined);
    public static JSValue Null => new(0, TagNull);
    public static JSValue Exception => new(0, TagException);
    public static JSValue Bool(bool value) => new(value ? 1UL : 0UL, TagBool);
    public static JSValue Int32(int value) => new((uint)value, TagInt);
    public static JSValue Float64(double value) => new(BitConverter.DoubleToUInt64Bits(value), TagFloat64);

    /// <summary>QuickJS-ng's <c>js_number</c>: an int32 when the double is a whole number in range (not -0), else a double.</summary>
    public static JSValue Number(double value)
    {
        if (value is >= int.MinValue and <= int.MaxValue)
        {
            var i = (int)value;
            if (i == value && !(i == 0 && double.IsNegative(value))) return Int32(i);
        }
        return Float64(value);
    }

    /// <summary>QuickJS-ng's <c>JS_NewInt64</c>: an int32 in range, else a double.</summary>
    public static JSValue Number(long value) => value is >= int.MinValue and <= int.MaxValue ? Int32((int)value) : Float64(value);

    public int Kind => (int)Tag;
    public bool IsException => Kind == TagException;
    public bool IsUndefined => Kind == TagUndefined;
    public bool IsNull => Kind == TagNull;
    public bool IsNullish => Kind is TagNull or TagUndefined;
    public bool IsObject => Kind == TagObject;
    public bool IsString => Kind is TagString or TagStringRope;
    public bool IsNumber => Kind is TagInt or TagFloat64;
    public bool IsBool => Kind == TagBool;
    public bool IsBigInt => Kind is TagBigInt or TagShortBigInt;
    public bool IsSymbol => Kind == TagSymbol;

    /// <summary><c>JS_VALUE_HAS_REF_COUNT</c>: the negative tags point to reference-counted cells.</summary>
    public bool HasRefCount => (uint)Kind >= unchecked((uint)TagBigInt);

    public int AsInt32 => (int)U;
    public bool AsBool => (int)U != 0;
    public double AsFloat64 => BitConverter.UInt64BitsToDouble(U);
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct JSClassDef
{
    public byte* ClassName;
    public delegate* unmanaged[Cdecl]<nint, JSValue, void> Finalizer;
    public void* GcMark, Call, Exotic;
}

[StructLayout(LayoutKind.Sequential)]
internal struct JSPropertyEnum
{
    public byte IsEnumerable;
    public uint Atom;
}

/// <summary>QuickJS-ng's <c>JSMemoryUsage</c>, filled by <c>JS_ComputeMemoryUsage</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct JSMemoryUsage
{
    public long MallocSize, MallocLimit, MemoryUsedSize;
    public long MallocCount;
    public long MemoryUsedCount;
    public long AtomCount, AtomSize;
    public long StrCount, StrSize;
    public long ObjCount, ObjSize;
    public long PropCount, PropSize;
    public long ShapeCount, ShapeSize;
    public long JsFuncCount, JsFuncSize, JsFuncCodeSize;
    public long JsFuncPc2LineCount, JsFuncPc2LineSize;
    public long CFuncCount, ArrayCount;
    public long FastArrayCount, FastArrayElements;
    public long BinaryObjectCount, BinaryObjectSize;
}

/// <summary>
/// The QuickJS-ng C API, linked statically into the program (<c>DirectPInvoke</c> and <c>NativeLibrary</c> in
/// build/SmrutiBase.Jsvm.targets; the library is built by tools/build-quickjs.mjs). Only exported functions: the
/// header's static inline helpers (JS_NewInt32, JS_IsString and the like) are written in C# on <see cref="JSValue"/>.
/// The <c>sb_js_*</c> functions are SmrutiBase's own glue (tools/quickjs/glue.c), built into the same library.
/// Functions that return C's <c>bool</c> are declared as returning a byte, so no marshalling is needed.
/// </summary>
internal static unsafe partial class Native
{
    const string Lib = "quickjs";

    public const int EvalTypeGlobal = 0, EvalFlagStrict = 1 << 3, EvalFlagCompileOnly = 1 << 5;
    public const int PropConfigurable = 1 << 0, PropWritable = 1 << 1, PropEnumerable = 1 << 2;
    public const int GpnStringMask = 1 << 0, GpnEnumOnly = 1 << 4;

    [LibraryImport(Lib)] public static partial byte* JS_GetVersion();

    [LibraryImport(Lib)] public static partial nint JS_NewRuntime();
    [LibraryImport(Lib)] public static partial void JS_FreeRuntime(nint rt);
    [LibraryImport(Lib)] public static partial void JS_SetMemoryLimit(nint rt, nuint limit);
    [LibraryImport(Lib)] public static partial void JS_SetMaxStackSize(nint rt, nuint stackSize);
    [LibraryImport(Lib)] public static partial void JS_UpdateStackTop(nint rt);
    [LibraryImport(Lib)] public static partial void JS_SetInterruptHandler(nint rt, delegate* unmanaged[Cdecl]<nint, nint, int> handler, nint opaque);
    [LibraryImport(Lib)] public static partial void JS_RunGC(nint rt);
    [LibraryImport(Lib)] public static partial void JS_ComputeMemoryUsage(nint rt, JSMemoryUsage* usage);
    [LibraryImport(Lib)] public static partial int JS_ExecutePendingJob(nint rt, nint* pctx);

    [LibraryImport(Lib)] public static partial nint JS_NewContext(nint rt);
    [LibraryImport(Lib)] public static partial void JS_FreeContext(nint ctx);
    [LibraryImport(Lib)] public static partial void JS_SetContextOpaque(nint ctx, nint opaque);
    [LibraryImport(Lib)] public static partial void JS_SetRuntimeOpaque(nint rt, nint opaque);
    [LibraryImport(Lib)] public static partial nint JS_GetContextOpaque(nint ctx);

    [LibraryImport(Lib)] public static partial JSValue JS_Eval(nint ctx, byte* input, nuint inputLen, byte* filename, int flags);
    [LibraryImport(Lib)] public static partial JSValue JS_EvalFunction(nint ctx, JSValue funcObj);
    [LibraryImport(Lib)] public static partial uint JS_GetScriptOrModuleName(nint ctx, int stackLevels);
    [LibraryImport(Lib)] public static partial JSValue JS_Call(nint ctx, JSValue func, JSValue thisVal, int argc, JSValue* argv);
    [LibraryImport(Lib)] public static partial JSValue JS_CallConstructor(nint ctx, JSValue func, int argc, JSValue* argv);

    [LibraryImport(Lib)] public static partial void JS_FreeValue(nint ctx, JSValue value);
    [LibraryImport(Lib)] public static partial JSValue JS_DupValue(nint ctx, JSValue value);

    [LibraryImport(Lib)] public static partial JSValue JS_GetException(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_Throw(nint ctx, JSValue obj);
    [LibraryImport(Lib)] public static partial JSValue JS_NewError(nint ctx);
    [LibraryImport(Lib)] public static partial byte JS_IsError(JSValue value);
    [LibraryImport(Lib)] public static partial byte JS_IsUncatchableError(JSValue value);
    [LibraryImport(Lib)] public static partial void JS_SetUncatchableError(nint ctx, JSValue value);
    [LibraryImport(Lib)] public static partial int JS_PromiseState(nint ctx, JSValue promise);
    [LibraryImport(Lib)] public static partial JSValue JS_PromiseResult(nint ctx, JSValue promise);

    [LibraryImport(Lib)] public static partial byte JS_IsFunction(nint ctx, JSValue value);
    [LibraryImport(Lib)] public static partial byte JS_IsArray(JSValue value);
    [LibraryImport(Lib)] public static partial byte JS_IsDate(JSValue value);
    [LibraryImport(Lib)] public static partial byte JS_IsArrayBuffer(JSValue value);

    [LibraryImport(Lib)] public static partial JSValue JS_NewStringLen(nint ctx, byte* str, nuint len);
    [LibraryImport(Lib)] public static partial JSValue JS_NewStringUTF16(nint ctx, char* buf, nuint len);
    [LibraryImport(Lib)] public static partial byte* JS_ToCStringLen2(nint ctx, nuint* plen, JSValue value, byte cesu8);
    [LibraryImport(Lib)] public static partial void JS_FreeCString(nint ctx, byte* ptr);
    [LibraryImport(Lib)] public static partial int JS_ToBool(nint ctx, JSValue value);
    [LibraryImport(Lib)] public static partial int JS_ToFloat64(nint ctx, double* result, JSValue value);
    [LibraryImport(Lib)] public static partial int JS_ToBigInt64(nint ctx, long* result, JSValue value);
    [LibraryImport(Lib)] public static partial JSValue JS_NewBigInt64(nint ctx, long value);
    [LibraryImport(Lib)] public static partial JSValue JS_NewDate(nint ctx, double epochMs);

    [LibraryImport(Lib)] public static partial JSValue JS_NewObject(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_NewObjectProtoClass(nint ctx, JSValue proto, uint classId);
    [LibraryImport(Lib)] public static partial JSValue JS_NewObjectProto(nint ctx, JSValue proto);
    [LibraryImport(Lib)] public static partial JSValue JS_GetPrototype(nint ctx, JSValue obj);
    [LibraryImport(Lib)] public static partial int JS_SetPrototype(nint ctx, JSValue obj, JSValue proto);
    [LibraryImport(Lib)] public static partial byte JS_SetConstructorBit(nint ctx, JSValue funcObj, byte value);
    [LibraryImport(Lib)] public static partial int JS_SetConstructor(nint ctx, JSValue funcObj, JSValue proto);
    [LibraryImport(Lib)] public static partial byte JS_IsPromise(JSValue value);
    [LibraryImport(Lib)] public static partial int JS_IsInstanceOf(nint ctx, JSValue value, JSValue obj);
    [LibraryImport(Lib)] public static partial JSValue JS_NewArray(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_GetGlobalObject(nint ctx);
    [LibraryImport(Lib)] public static partial JSValue JS_GetPropertyStr(nint ctx, JSValue obj, byte* prop);
    [LibraryImport(Lib)] public static partial int JS_SetPropertyStr(nint ctx, JSValue obj, byte* prop, JSValue value);
    [LibraryImport(Lib)] public static partial JSValue JS_GetProperty(nint ctx, JSValue obj, uint atom);
    [LibraryImport(Lib)] public static partial JSValue JS_GetPropertyUint32(nint ctx, JSValue obj, uint index);
    [LibraryImport(Lib)] public static partial int JS_SetPropertyUint32(nint ctx, JSValue obj, uint index, JSValue value);
    [LibraryImport(Lib)] public static partial int JS_DefinePropertyValueStr(nint ctx, JSValue obj, byte* prop, JSValue value, int flags);
    [LibraryImport(Lib)] public static partial int JS_DefinePropertyValue(nint ctx, JSValue obj, uint atom, JSValue value, int flags);
    [LibraryImport(Lib)] public static partial uint JS_ValueToAtom(nint ctx, JSValue value);
    [LibraryImport(Lib)] public static partial int JS_DefinePropertyGetSet(nint ctx, JSValue obj, uint atom, JSValue getter, JSValue setter, int flags);
    [LibraryImport(Lib)] public static partial int JS_PreventExtensions(nint ctx, JSValue obj);
    [LibraryImport(Lib)] public static partial int JS_GetLength(nint ctx, JSValue obj, long* length);
    [LibraryImport(Lib)] public static partial int JS_GetOwnPropertyNames(nint ctx, JSPropertyEnum** tab, uint* len, JSValue obj, int flags);
    [LibraryImport(Lib)] public static partial void JS_FreePropertyEnum(nint ctx, JSPropertyEnum* tab, uint len);
    [LibraryImport(Lib)] public static partial uint JS_NewAtomLen(nint ctx, byte* str, nuint len);
    [LibraryImport(Lib)] public static partial void JS_FreeAtom(nint ctx, uint atom);
    [LibraryImport(Lib)] public static partial byte* JS_AtomToCStringLen(nint ctx, nuint* plen, uint atom);

    [LibraryImport(Lib)] public static partial uint JS_NewClassID(nint rt, uint* classId);
    [LibraryImport(Lib)] public static partial int JS_NewClass(nint rt, uint classId, JSClassDef* def);
    [LibraryImport(Lib)] public static partial void JS_SetClassProto(nint ctx, uint classId, JSValue proto);
    [LibraryImport(Lib)] public static partial uint JS_GetClassID(JSValue value);
    [LibraryImport(Lib)] public static partial int JS_SetOpaque(JSValue obj, nint opaque);
    [LibraryImport(Lib)] public static partial nint JS_GetOpaque(JSValue obj, uint classId);
    [LibraryImport(Lib)]
    public static partial JSValue JS_NewCClosure(nint ctx, delegate* unmanaged[Cdecl]<nint, JSValue, int, JSValue*, int, nint, JSValue> func,
        byte* name, delegate* unmanaged[Cdecl]<nint, void> finalizer, int length, int magic, nint opaque);

    [LibraryImport(Lib)] public static partial JSValue JS_ParseJSON(nint ctx, byte* buf, nuint len, byte* filename);
    [LibraryImport(Lib)] public static partial JSValue JS_JSONStringify(nint ctx, JSValue obj, JSValue replacer, JSValue space);

    /// <summary>The typed array's kind (<see cref="TypedArrayUint8"/> and others), or -1 for anything else.</summary>
    [LibraryImport(Lib)] public static partial int JS_GetTypedArrayType(JSValue obj);
    public const int TypedArrayUint8 = 2;
    [LibraryImport(Lib)] public static partial byte* JS_GetUint8Array(nint ctx, nuint* size, JSValue obj);
    /// <summary>The ArrayBuffer (owned) of a typed array of any kind, and which part of it the array shows, in bytes.</summary>
    [LibraryImport(Lib)] public static partial JSValue JS_GetTypedArrayBuffer(nint ctx, JSValue obj, nuint* byteOffset, nuint* byteLength, nuint* bytesPerElement);
    [LibraryImport(Lib)] public static partial byte JS_IsDataView(JSValue value);
    [LibraryImport(Lib)] public static partial byte JS_IsMap(JSValue value);
    [LibraryImport(Lib)] public static partial byte* JS_GetArrayBuffer(nint ctx, nuint* size, JSValue obj);
    [LibraryImport(Lib)] public static partial JSValue JS_NewUint8ArrayCopy(nint ctx, byte* buf, nuint len);

    [LibraryImport(Lib)] public static partial nuint sb_js_stack_low();
    [LibraryImport(Lib)] public static partial int sb_js_zone_offset(long ms, int thisYear, ReadOnlySpan<int> zone); // for tests/jsvm
    [LibraryImport(Lib)] public static partial JSValue sb_js_throw(nint ctx, int kind, byte* message);
    // tools/quickjs/engine.c: the helpers that need the engine's internals.
    [LibraryImport(Lib)] public static partial int sb_js_caller_throws(nint ctx);
    /// <summary>What goja's Export makes of an object that isn't a plain one (owned), and of which kind it is (engine.c).</summary>
    [LibraryImport(Lib)] public static partial JSValue sb_js_export(nint ctx, JSValue value, int* kind);
    /// <summary>The handle of the .NET function behind a function that every VM may call, or 0; the object it is bound to is owned (engine.c).</summary>
    [LibraryImport(Lib)] public static partial nint sb_js_host_function(nint ctx, JSValue f, JSValue* self, int* magic, int* length);
    [LibraryImport(Lib)] public static partial void sb_js_set_host_equal(delegate* unmanaged[Cdecl]<nint, JSValue, void> finalizer, delegate* unmanaged[Cdecl]<nint, nint, int> equal);
    [LibraryImport(Lib)] public static partial void* sb_js_go_struct_exotic();
    [LibraryImport(Lib)] public static partial void* sb_js_go_object_exotic();
    [LibraryImport(Lib)] public static partial void* sb_js_go_prototype_finalizer();
    [LibraryImport(Lib)] public static partial int sb_js_set_go_keys(nint ctx, JSValue proto, byte* names, uint count);

    [LibraryImport(Lib)] public static partial JSValue JS_NewProxy(nint ctx, JSValue target, JSValue handler);
    [LibraryImport(Lib)] public static partial byte JS_IsProxy(JSValue value);
    [LibraryImport(Lib)] public static partial JSValue JS_GetProxyTarget(nint ctx, JSValue proxy);
    [LibraryImport(Lib)] public static partial int JS_HasProperty(nint ctx, JSValue obj, uint atom);
    [LibraryImport(Lib)] public static partial int JS_DeleteProperty(nint ctx, JSValue obj, uint atom, int flags);
}
