using System.Text;
using SmrutiBase.Jsvm.QuickJs;

namespace SmrutiBase.Jsvm.Runtime;

/// <summary>
/// goja_nodejs's <c>buffer</c> module (the version PocketBase 0.43 pins): the <c>Buffer</c> class over Uint8Array with
/// <c>from</c>, <c>alloc</c>, <c>concat</c>, <c>toString</c>, <c>equals</c>, <c>write</c> and the number readers and writers,
/// with its codecs (utf8, hex, base64, and base64Url as it spells it) and Node's error codes. The class is JavaScript;
/// the text codecs are .NET's. It is made the first time a script uses it. Two calls that fail or never end there work
/// here: <c>new Buffer(size)</c>, which the inherited <c>slice</c> and <c>map</c> need, and filling with an empty text.
/// </summary>
internal static class BufferModule
{
    public static void Register(RequireRegistry registry) => registry.RegisterCoreModule("buffer", (rt, module) =>
    {
        var vm = rt.Vm;
        var make = vm.Eval(Source, "<smrutibase>");
        var decode = vm.NewFunction("decode", 3, (v, _, args) =>
            v.NewBytes(Decode(v.ToNetString(JsVm.Arg(args, 0)), v.ToNetString(JsVm.Arg(args, 1)), v.ToBoolean(JsVm.Arg(args, 2)))));
        var encode = vm.NewFunction("encode", 2, (v, _, args) =>
            v.NewString(Encode(v.BytesOf(JsVm.Arg(args, 0)) ?? [], v.ToNetString(JsVm.Arg(args, 1)))));
        var exports = vm.Get(module, "exports");
        try
        {
            vm.Set(exports, "Buffer", vm.Call(make, JSValue.Undefined, decode, encode));
        }
        finally
        {
            vm.Free(make);
            vm.Free(decode);
            vm.Free(encode);
            vm.Free(exports);
        }
    });

    /// <summary>The global <c>Buffer</c>, made on first use: a getter that puts the class in its own place.</summary>
    public static void Enable(JsRuntime rt)
    {
        var vm = rt.Vm;
        vm.DefineAccessor(vm.Global, "Buffer", (v, _, _) =>
        {
            var module = NodeModules.RequireCore(JsRuntime.Of(v), "buffer");
            try
            {
                var cls = v.Get(module, "Buffer");
                v.Define(v.Global, "Buffer", v.Dup(cls), enumerable: true);
                return cls;
            }
            finally
            {
                v.Free(module);
            }
        }, (v, _, args) =>
        {
            v.Define(v.Global, "Buffer", v.Dup(JsVm.Arg(args, 0)), enumerable: true);
            return JSValue.Undefined;
        });
    }

    static byte[] Decode(string text, string codec, bool strict) => codec switch
    {
        "hex" => Hex(text),
        "base64" or "base64Url" => strict ? StrictBase64(text) : LenientBase64(text),
        _ => Encoding.UTF8.GetBytes(text),
    };

    static string Encode(byte[] bytes, string codec) => codec switch
    {
        "hex" => Convert.ToHexStringLower(bytes),
        "base64" => Convert.ToBase64String(bytes),
        "base64Url" => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
        _ => Encoding.UTF8.GetString(bytes),
    };

    // hex.Decode: the pairs before the first bad one
    static byte[] Hex(string s)
    {
        var bytes = new List<byte>(s.Length / 2);
        for (var i = 0; i + 1 < s.Length; i += 2)
        {
            if (!char.IsAsciiHexDigit(s[i]) || !char.IsAsciiHexDigit(s[i + 1])) break;
            bytes.Add((byte)(Convert.ToInt32(s[i].ToString(), 16) << 4 | Convert.ToInt32(s[i + 1].ToString(), 16)));
        }
        return [.. bytes];
    }

    static int Sextet(char c, bool url) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52,
        '+' => 62,
        '/' => 63,
        '-' when url => 62,
        '_' when url => 63,
        _ => -1,
    };

    // base64dec: both alphabets, with or without padding, up to the first character of neither
    static byte[] LenientBase64(string s)
    {
        var bytes = new List<byte>(s.Length * 3 / 4);
        int bits = 0, count = 0;
        foreach (var c in s)
        {
            var v = Sextet(c, url: true);
            if (v < 0) break;
            bits = bits << 6 | v;
            if (++count % 4 == 0)
            {
                bytes.Add((byte)(bits >> 16));
                bytes.Add((byte)(bits >> 8));
                bytes.Add((byte)bits);
                bits = 0;
            }
        }
        if (count % 4 == 2) bytes.Add((byte)(bits >> 4));
        else if (count % 4 == 3)
        {
            bytes.Add((byte)(bits >> 10));
            bytes.Add((byte)(bits >> 2));
        }
        return [.. bytes];
    }

    // base64.StdEncoding.DecodeString, which write uses: padded groups, new lines skipped, up to the first bad group
    static byte[] StrictBase64(string s)
    {
        var text = s.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        var bytes = new List<byte>(text.Length * 3 / 4);
        for (var i = 0; i + 4 <= text.Length; i += 4)
        {
            var group = text.Substring(i, 4);
            var padding = group.EndsWith("==", StringComparison.Ordinal) ? 2 : group.EndsWith('=') ? 1 : 0;
            if (group[..(4 - padding)].Any(c => Sextet(c, url: false) < 0) || (padding > 0 && i + 4 != text.Length)) break;
            bytes.AddRange(LenientBase64(group));
        }
        return [.. bytes];
    }

    const string Source = """
        (function (decode, encode) {
          "use strict";
          const U8 = Uint8Array, codecs = { hex: 1, utf8: 1, "utf-8": 1, base64: 1, base64Url: 1 };
          const has = (enc) => Object.prototype.hasOwnProperty.call(codecs, enc);

          // goja_nodejs's errors: Node's code, shown in the error's text
          const fail = (Type, code, message) => {
            const e = new Type(message);
            e.code = code;
            Object.defineProperty(e, "toString", { value() { return `${this.name} [${this.code}]: ${this.message}`; }, writable: true, configurable: true });
            throw e;
          };
          const badType = (message) => fail(TypeError, "ERR_INVALID_ARG_TYPE", message);
          const wrongType = (name, type) => badType(`The "${name}" argument must be of type ${type}.`);
          const outOfRange = (name, v) => fail(RangeError, "ERR_OUT_OF_RANGE", `The value of "${name}" ${v} is out of range.`);
          const int = (v) => v !== v ? 0 : Math.trunc(v) + 0;
          const required = (v, name, type) => {
            if (typeof v === type) return v;
            return v === undefined ? badType(`The "${name}" argument is required.`) : wrongType(name, type === "bigint" ? "BigInt" : type);
          };
          const integer = (v, name) => int(required(v, name, "number"));
          const optional = (v, name, def) => v === undefined ? def : typeof v === "number" ? int(v) : wrongType(name, "number");
          const offsetOf = (b, v, size) => {
            const offset = optional(v, "offset", 0);
            return offset < 0 || offset + size > b.length ? outOfRange("offset", offset) : offset;
          };
          const view = (b) => new DataView(b.buffer, b.byteOffset, b.byteLength);
          const codec = (enc) => enc === undefined ? "utf8" : has(String(enc)) ? String(enc) : fail(TypeError, "ERR_UNKNOWN_ENCODING", `Unknown encoding: ${enc}`);
          const make = (...args) => Reflect.construct(U8, args, Buffer);
          const ofBytes = (bytes) => make(bytes.buffer, bytes.byteOffset, bytes.length);

          function from(args) {
            const arg = args[0];
            if (arg instanceof ArrayBuffer) {
              // goja's words for a range outside the buffer
              const start = args[1] === undefined ? 0 : Math.trunc(Number(args[1])) || 0;
              const count = args[2] === undefined ? undefined : Math.trunc(Number(args[2])) || 0;
              if (start >= 0 && count === undefined && start > arg.byteLength) throw new RangeError(`Start offset ${start} is outside the bounds of the buffer`);
              if (start >= 0 && count >= 0 && start + count > arg.byteLength) throw new RangeError(`Invalid typed array length: ${count}`);
              return make(...args);
            }
            if (typeof arg === "string") {
              const enc = args.length > 1 ? String(args[1]) : "";
              return ofBytes(decode(arg, has(enc) ? enc : "utf8", false));
            }
            if (typeof arg === "object" && arg !== null) {
              if (arg instanceof U8) return make(arg);
              if (typeof arg.valueOf === "function") {
                const v = arg.valueOf();
                if (v !== arg) return from([v, ...args.slice(1)]);
              }
              const prim = arg[Symbol.toPrimitive];
              if (typeof prim === "function") return from([prim.call(arg, "string"), ...args.slice(1)]);
              if (arg.length !== undefined) {
                const n = int(Number(arg.length)), b = make(n);
                for (let i = 0; i < n; i++) b[i] = arg[i] === undefined ? 0 : int(Number(arg[i]));
                return b;
              }
            }
            return badType(`The first argument must be of type string or an instance of Buffer, ArrayBuffer, or Array or an Array-like Object. Received ${typeof arg === "symbol" ? String(arg) : arg}`);
          }

          function Buffer(...args) {
            return typeof args[0] === "number" ? make(args[0]) : from(args);
          }
          Object.setPrototypeOf(Buffer, U8);
          Buffer.prototype = Object.create(U8.prototype, { constructor: { value: Buffer, writable: true, configurable: true } });
          Buffer.poolSize = 8192;
          const define = (target, methods) => {
            for (const name of Object.keys(methods)) Object.defineProperty(target, name, { value: methods[name], writable: true, configurable: true, enumerable: false });
          };

          define(Buffer, {
            from(...args) { return from(args); },
            isBuffer(value) { return value instanceof Buffer; },
            alloc(size, fill, enc) {
              if (typeof size !== "number" || int(size) < 0) wrongType("size", "number");
              const b = make(int(size));
              if (typeof fill === "string") {
                const bytes = decode(fill, codec(typeof enc === "string" ? enc : undefined), false);
                if (bytes.length > 0) for (let i = 0; i < b.length; i++) b[i] = bytes[i % bytes.length];
              } else if (fill !== undefined && Number.isFinite(Number(fill))) b.fill(int(Number(fill)));
              return b;
            },
            concat(list, total) {
              if (!Array.isArray(list)) wrongType("list", "Array");
              if (list.length === 0) return make(0);
              let length = -1;
              if (arguments.length > 1) {
                length = required(total, "totalLen", "number");
                if (length !== Math.trunc(length)) fail(RangeError, "ERR_OUT_OF_RANGE", 'The value of "totalLen" is out of range. It must be an integer.');
                if (length < 0) fail(RangeError, "ERR_OUT_OF_RANGE", `The value of "length" is out of range. It must be >= 0 && <= 9007199254740991. Received ${length}`);
              }
              let sum = 0;
              list.forEach((item, i) => {
                if (!(item instanceof U8)) badType(`The "list[${i}]" argument must be an instance of Buffer or Uint8Array.`);
                sum += item.length;
              });
              const b = make(length >= 0 ? length : sum);
              let at = 0;
              for (const item of list) {
                const part = item.subarray(0, Math.max(b.length - at, 0));
                b.set(part, at);
                at += part.length;
                if (part.length !== item.length) break;
              }
              return b;
            },
          });

          const proto = {
            equals(other) {
              if (!(other instanceof U8)) badType('The "otherBuffer" argument must be an instance of Buffer or Uint8Array.');
              return this.length === other.length && this.every((x, i) => x === other[i]);
            },
            toString(enc, start, end) {
              const c = codec(enc);
              start = start === undefined || typeof start !== "number" ? 0 : Math.max(int(start), 0);
              if (start >= this.length) return "";
              end = end === undefined ? this.length : typeof end === "number" ? int(end) : 0;
              return end < 0 || start >= end ? "" : encode(new U8(this.buffer, this.byteOffset + start, Math.min(end, this.length) - start), c);
            },
            write(string, offset, length, enc) {
              required(string, "string", "string");
              offset = offsetOf(this, offset, 0);
              length = optional(length, "length", this.length - offset);
              const bytes = decode(string, codec(enc), true);
              const n = Math.max(Math.min(length, bytes.length, this.length - offset), 0);
              this.set(new U8(bytes.buffer, bytes.byteOffset, n), offset);
              return n;
            },
          };

          // [name in Buffer, DataView's name, size, the smallest and largest value]
          const numbers = [
            ["Int8", "Int8", 1, -128, 127], ["UInt8", "Uint8", 1, 0, 255],
            ["Int16", "Int16", 2, -32768, 32767], ["UInt16", "Uint16", 2, 0, 65535],
            ["Int32", "Int32", 4, -2147483648, 2147483647], ["UInt32", "Uint32", 4, 0, 4294967295],
            ["Float", "Float32", 4, -3.4028234663852886e38, 3.4028234663852886e38], ["Double", "Float64", 8, -Infinity, Infinity],
            ["BigInt64", "BigInt64", 8], ["BigUInt64", "BigUint64", 8],
          ];
          for (const [name, dv, size, min, max] of numbers)
            for (const order of size === 1 ? [""] : ["BE", "LE"]) {
              const little = order === "LE", big = min === undefined, whole = !big && dv[0] !== "F";
              const read = function (offset) { return view(this)["get" + dv](offsetOf(this, offset, size), little); };
              const write = function (value, offset) {
                value = big ? required(value, "value", "bigint") : whole ? integer(value, "value") : required(value, "value", "number");
                // the 8-bit writers and the big ones check the offset first, as all do
                offset = offsetOf(this, offset, size);
                if (!big && (value < min || value > max)) outOfRange("value", value);
                view(this)["set" + dv](offset, value, little);
                return offset + size;
              };
              for (const alias of name.includes("UInt") ? [name, name.replace("UInt", "Uint")] : [name]) {
                proto["read" + alias + order] = read;
                proto["write" + alias + order] = write;
              }
            }

          // the readers and writers of 1 to 6 bytes
          const span = (b, offset, byteLength) => {
            offset = integer(offset, "offset");
            byteLength = integer(byteLength, "byteLength");
            if (byteLength < 1 || byteLength > 6) outOfRange("byteLength", byteLength);
            if (offset < 0 || offset + byteLength > b.length) outOfRange("offset", offset);
            return [offset, byteLength];
          };
          for (const signed of [true, false])
            for (const order of ["BE", "LE"]) {
              const read = function (offset, byteLength) {
                [offset, byteLength] = span(this, offset, byteLength);
                let value = 0;
                for (let i = 0; i < byteLength; i++) value = value * 256 + this[offset + (order === "BE" ? i : byteLength - 1 - i)];
                return signed && value >= 2 ** (8 * byteLength - 1) ? value - 2 ** (8 * byteLength) : value;
              };
              const write = function (value, offset, byteLength) {
                value = integer(value, "value");
                [offset, byteLength] = span(this, offset, byteLength);
                const top = 2 ** (8 * byteLength);
                if (signed ? value < -top / 2 || value > top / 2 - 1 : value < 0 || value > top - 1) outOfRange("value", value);
                let rest = value < 0 ? value + top : value;
                for (let i = 0; i < byteLength; i++) {
                  this[offset + (order === "BE" ? byteLength - 1 - i : i)] = rest % 256;
                  rest = Math.floor(rest / 256);
                }
                return offset + byteLength;
              };
              for (const name of signed ? ["Int"] : ["UInt", "Uint"]) {
                proto["read" + name + order] = read;
                proto["write" + name + order] = write;
              }
            }
          define(Buffer.prototype, proto);
          return Buffer;
        })
        """;
}
