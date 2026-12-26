using System.Security.Cryptography;
using System.Text;
using SmrutiBase.GoRegexp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's <c>$security</c> (its BindSecurity, B9 phase 2 step 4), in every VM: hashes and HMACs as hex, a
/// constant-time compare, random strings (crypto and pseudo random, or from a Go regular expression), HS256 JWTs as
/// golang-jwt v5 makes and checks them, and AES-GCM encryption with the nonce before the ciphertext in standard base64.
/// Each function has the Go name and parameter count goja gives it, and reads its arguments as goja converts them into
/// the Go parameters (a missing one is Go's zero value; a string parameter takes <c>String(v)</c>; an int parameter
/// takes the number truncated, NaN and infinities as 0; a []byte parameter takes a string's UTF-8, a Uint8Array, or an
/// array or iterable of numbers; a map parameter takes an object's own enumerable properties). Go's runtime panics
/// keep goja's handling: a negative length is a RangeError, an empty alphabet or a ciphertext shorter than the nonce
/// ends the request as PocketBase's panic does (500, logged with "[PANIC RECOVER]").
/// </summary>
internal static class SecurityBinds
{
    const string Security = "ganigeorgiev.com/pocketbase/pocketbase/tools/security.";
    const string Closure = "ganigeorgiev.com/pocketbase/pocketbase/plugins/jsvm.BindSecurity.func";
    const string Alphanumeric = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    // goja's export of a JS function, as Go's JSON encoder names it when it refuses one
    const string GoFuncType = "func(goja.FunctionCall) goja.Value";

    // For a []byte argument that is neither a string, a Uint8Array nor an array: its iterator's values, or the
    // array-like values of an object with a length (not a function), or null (goja's genericExportToArrayOrSlice).
    internal const string IterableHelper = """
        (o) => {
          const m = o[Symbol.iterator]
          if ((m === undefined || m === null) && (typeof o === "function" || !("length" in o))) return null
          return Array.from(o)
        }
        """;

    delegate JSValue Body(JsVm vm, ReadOnlySpan<JSValue> args);

    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        var obj = vm.NewObject();
        try
        {
            // crypto
            Set(vm, obj, "md5", Security + "MD5", 1, (v, a) => v.NewString(Crypto.Md5Hex(Utf8(Str(v, a, 0)))));
            Set(vm, obj, "sha256", Security + "SHA256", 1, (v, a) => v.NewString(Crypto.Sha256Hex(Utf8(Str(v, a, 0)))));
            Set(vm, obj, "sha512", Security + "SHA512", 1, (v, a) => v.NewString(Convert.ToHexStringLower(Sha512.Hash512(Utf8(Str(v, a, 0))))));
            Set(vm, obj, "hs256", Security + "HS256", 2, (v, a) =>
            {
                Span<byte> mac = stackalloc byte[32];
                Crypto.HmacSha256(Utf8(Str(v, a, 1)), Utf8(Str(v, a, 0)), mac);
                return v.NewString(Convert.ToHexStringLower(mac));
            });
            Set(vm, obj, "hs512", Security + "HS512", 2, (v, a) =>
                v.NewString(Convert.ToHexStringLower(Crypto.HmacSha512(Utf8(Str(v, a, 1)), Utf8(Str(v, a, 0))))));
            Set(vm, obj, "equal", Security + "Equal", 2, (v, a) =>
                JSValue.Bool(CryptographicOperations.FixedTimeEquals(Utf8(Str(v, a, 0)), Utf8(Str(v, a, 1)))));

            // random
            Set(vm, obj, "randomString", Security + "RandomString", 1, (v, a) =>
                v.NewString(RandomWithAlphabet(Length(Int(v, a, 0)), Alphanumeric)));
            Set(vm, obj, "randomStringByRegex", Security + "RandomStringByRegex", 2, (v, a) =>
            {
                var pattern = Str(v, a, 0);
                // the variadic flags: none means Perl, the ones given are ORed (an undefined one counts as 0)
                var flags = ParseFlags.Perl;
                if (a.Length > 1)
                {
                    flags = ParseFlags.None;
                    for (var i = 1; i < a.Length; i++) flags |= (ParseFlags)unchecked((ushort)GoInt64(v, a[i]));
                }
                return v.NewString(GoRandom.StringByRegex(pattern, flags));
            });
            Set(vm, obj, "randomStringWithAlphabet", Security + "RandomStringWithAlphabet", 2, (v, a) =>
                v.NewString(RandomWithAlphabet(Length(Int(v, a, 0)), Str(v, a, 1))));
            Set(vm, obj, "pseudorandomString", Security + "PseudorandomString", 1, (v, a) =>
                v.NewString(PseudorandomWithAlphabet(Length(Int(v, a, 0)), Alphanumeric)));
            Set(vm, obj, "pseudorandomStringWithAlphabet", Security + "PseudorandomStringWithAlphabet", 2, (v, a) =>
                v.NewString(PseudorandomWithAlphabet(Length(Int(v, a, 0)), Str(v, a, 1))));

            // jwt
            Set(vm, obj, "parseUnverifiedJWT", Closure + "1", 1, (v, a) =>
            {
                var token = GoJwt.ParseUnverified(Str(v, a, 0));
                if (GoJwt.ValidationError(token.Claims, verifyIat: true) is { } invalid) throw new GoError(invalid);
                return v.ToJs(token.Claims);
            });
            Set(vm, obj, "parseJWT", Closure + "2", 2, (v, a) => v.ToJs(GoJwt.ParseHs256(Str(v, a, 0), Str(v, a, 1))));
            Set(vm, obj, "createJWT", Closure + "3", 3, (v, a) =>
            {
                var payload = Claims(v, a, 0);
                var key = Str(v, a, 1);
                var seconds = Int(v, a, 2);
                return v.NewString(GoJwt.NewHs256(payload, key, seconds, x => x is JsFunctionMarker ? GoFuncType : null));
            });

            // encryption
            Set(vm, obj, "encrypt", Security + "Encrypt", 2, (v, a) =>
            {
                var data = Bytes(v, a, 0);
                var gcm = Cipher(Str(v, a, 1));
                Span<byte> nonce = stackalloc byte[ManagedAesGcm.NonceSize];
                Crypto.Fill(nonce);
                var sealedData = gcm.Seal(nonce, data, default);
                var all = new byte[nonce.Length + sealedData.Length];
                nonce.CopyTo(all);
                sealedData.CopyTo(all, nonce.Length);
                return v.NewString(GoBase64.Std.Encode(all));
            });
            Set(vm, obj, "decrypt", Closure + "4", 2, (v, a) =>
            {
                var text = Str(v, a, 0);
                var gcm = Cipher(Str(v, a, 1));
                var data = GoBase64.Std.Decode(text);
                // cipherByte[:nonceSize], cipherByte[nonceSize:] on DecodeString's result, whose capacity is
                // DecodedLen(len(s)): too short a ciphertext panics in Go
                var capacity = Encoding.UTF8.GetByteCount(text) / 4 * 3;
                if (capacity < ManagedAesGcm.NonceSize)
                    throw new JsvmPlugin.JsPanic("runtime error: slice bounds out of range [:" + ManagedAesGcm.NonceSize + "] with capacity " + capacity);
                if (data.Length < ManagedAesGcm.NonceSize)
                    throw new JsvmPlugin.JsPanic("runtime error: slice bounds out of range [" + ManagedAesGcm.NonceSize + ":" + data.Length + "]");
                var plain = gcm.Open(data.AsSpan(0, ManagedAesGcm.NonceSize), data.AsSpan(ManagedAesGcm.NonceSize), default)
                    ?? throw new GoError("cipher: message authentication failed");
                return v.NewString(GoUtf8.Decode(plain));
            });
        }
        catch
        {
            vm.Free(obj);
            throw;
        }
        rt.SetGlobal("$security", obj);
    }

    // A Go function bound as goja binds it: a panic in it is thrown uncatchable (pbPanicRecover answers it), any other
    // error as a Go error.
    static void Set(JsVm vm, JSValue obj, string key, string goName, int length, Body body) =>
        vm.Set(obj, key, vm.NewFunction(goName, length, (v, _, args) =>
        {
            try
            {
                return body(v, args);
            }
            catch (JsvmPlugin.JsPanic panic)
            {
                return v.ThrowPanic(panic);
            }
        }));

    static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    // aes.NewCipher([]byte(key)) and cipher.NewGCM: the key's size is checked first
    static ManagedAesGcm Cipher(string key)
    {
        try
        {
            return new ManagedAesGcm(Utf8(key));
        }
        catch (ArgumentException ex)
        {
            throw new GoError(ex.Message);
        }
    }

    // ---- arguments, converted as goja's toReflectValue converts them --------------------------------------------

    internal static JsErrorException Param(int index, string message) =>
        new(JsErrorKind.TypeError, "could not convert function call parameter " + index + ": " + message);

    // a string parameter: nullish (or missing) is "", anything else String(v)
    static string Str(JsVm vm, ReadOnlySpan<JSValue> args, int index)
    {
        var v = JsVm.Arg(args, index);
        return v.IsNullish ? "" : GoString(vm, v);
    }

    // goja's Value.String(): JavaScript's String(v), but a symbol as "Symbol(description)" instead of a TypeError
    internal static string GoString(JsVm vm, JSValue v)
    {
        if (v.Kind != JSValue.TagSymbol) return vm.ToNetString(v);
        var description = vm.Get(v, "description");
        try
        {
            return "Symbol(" + (description.IsUndefined ? "" : vm.ToNetString(description)) + ")";
        }
        finally
        {
            vm.Free(description);
        }
    }

    // an int parameter
    static long Int(JsVm vm, ReadOnlySpan<JSValue> args, int index) => GoInt64(vm, JsVm.Arg(args, index));

    // goja's toInt64: nullish is 0, otherwise the number truncated; NaN and the infinities are 0
    internal static long GoInt64(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return 0;
        if (v.Kind == JSValue.TagInt) return v.AsInt32;
        var d = vm.ToNumber(v);
        return double.IsFinite(d) ? GoCast.Truncate(d) : 0;
    }

    // a []byte parameter
    internal static byte[] Bytes(JsVm vm, ReadOnlySpan<JSValue> args, int index)
    {
        var v = JsVm.Arg(args, index);
        if (v.IsNullish) return [];
        if (v.IsString) return Utf8(vm.ToNetString(v));
        if (!v.IsObject) throw Param(index, "could not convert " + GoString(vm, v) + " to []uint8");
        if (vm.BytesOf(v) is { } bytes) return bytes; // a Uint8Array is exported as its []byte
        if (vm.IsArray(v)) return Elements(vm, v);
        var helper = vm.Eval(IterableHelper);
        JSValue items;
        try
        {
            items = vm.Call(helper, JSValue.Undefined, v);
        }
        finally
        {
            vm.Free(helper);
        }
        try
        {
            if (items.IsNull) throw Param(index, "cannot convert " + GoString(vm, v) + " to []uint8: not an array or iterable");
            return Elements(vm, items);
        }
        finally
        {
            vm.Free(items);
        }
    }

    /// <summary>
    /// A Go method that reads into its []byte parameter (the first one). What it read is in the script's buffer
    /// afterwards, also when it fails half-way (a readAt that meets the end).
    /// </summary>
    internal static T ReadInto<T>(JsVm vm, ReadOnlySpan<JSValue> args, Func<byte[], T> read)
    {
        var target = JsVm.Arg(args, 0);
        var buffer = Bytes(vm, args, 0);
        try
        {
            return read(buffer);
        }
        finally
        {
            vm.WriteBytes(target, buffer);
        }
    }

    /// <summary>Go's Read(p []byte) (int, error) as a method.</summary>
    internal static JSValue Read(JsVm vm, ReadOnlySpan<JSValue> args, Func<byte[], int> read) => JSValue.Number(ReadInto(vm, args, read));

    /// <summary>Go's ReadAt(p []byte, off int64) (int, error) as a method.</summary>
    internal static JSValue ReadAt(JsVm vm, ReadOnlySpan<JSValue> args, Func<byte[], long, int> read)
    {
        var offset = GoInt64(vm, JsVm.Arg(args, 1));
        return JSValue.Number(ReadInto(vm, args, b => read(b, offset)));
    }

    // each element as goja's toUint8: the number truncated to int64, then its low 8 bits
    static byte[] Elements(JsVm vm, JSValue array)
    {
        var n = vm.Length(array);
        var bytes = new byte[n];
        for (uint i = 0; i < n; i++)
        {
            var item = vm.GetIndex(array, i);
            try
            {
                bytes[i] = unchecked((byte)GoInt64(vm, item));
            }
            finally
            {
                vm.Free(item);
            }
        }
        return bytes;
    }

    // a jwt.MapClaims parameter: nullish is a nil map, an object its own enumerable properties (arrays by index),
    // anything else an error
    static Dictionary<string, object?>? Claims(JsVm vm, ReadOnlySpan<JSValue> args, int index)
    {
        var v = JsVm.Arg(args, index);
        if (v.IsNullish) return null;
        if (!v.IsObject) throw Param(index, "could not convert " + GoString(vm, v) + " to jwt.MapClaims");
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var key in vm.Keys(v))
        {
            var item = vm.Get(v, key);
            try
            {
                map[key] = JsConvert.ExportMarkingFunctions(vm, item);
            }
            finally
            {
                vm.Free(item);
            }
        }
        return map;
    }

    // ---- random strings -------------------------------------------------------------------------------------------

    // make([]byte, length): a negative length is Go's "makeslice: len out of range", which goja turns into a RangeError
    static int Length(long length)
    {
        if (length < 0 || length > Array.MaxLength) throw new JsErrorException(JsErrorKind.RangeError, "Invalid array or string length");
        return (int)length;
    }

    // security.RandomStringWithAlphabet: each byte picked from the alphabet's bytes with crypto/rand.Int (uniform)
    static string RandomWithAlphabet(int length, string alphabet)
    {
        if (length == 0) return "";
        var letters = Utf8(alphabet);
        if (letters.Length == 0) throw new JsvmPlugin.JsPanic("crypto/rand: argument to Int is <= 0");
        var n = (uint)letters.Length;
        var threshold = (uint)((1UL << 32) % n); // values below it would bias the result
        var b = new byte[length];
        Span<byte> pool = stackalloc byte[256];
        var used = pool.Length;
        for (var i = 0; i < b.Length;)
        {
            if (used == pool.Length)
            {
                Crypto.Fill(pool);
                used = 0;
            }
            var r = BitConverter.ToUInt32(pool.Slice(used, 4));
            used += 4;
            if (r >= threshold) b[i++] = letters[r % n];
        }
        return GoUtf8.Decode(b);
    }

    // security.PseudorandomStringWithAlphabet: math/rand/v2's IntN over the alphabet's bytes
    static string PseudorandomWithAlphabet(int length, string alphabet)
    {
        if (length == 0) return "";
        var letters = Utf8(alphabet);
        if (letters.Length == 0) throw new JsvmPlugin.JsPanic("invalid argument to IntN");
        var b = new byte[length];
        for (var i = 0; i < b.Length; i++) b[i] = letters[Random.Shared.Next(letters.Length)];
        return GoUtf8.Decode(b);
    }
}
