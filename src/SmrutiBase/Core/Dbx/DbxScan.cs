using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>The kinds of Go type a script's values and scan targets have (reflect.Kind, with the types PocketBase names).</summary>
internal enum GoKind { String, Int64, Float64, Bool, Time, DateTime, JsonMap, JsonArray, Ptr, Struct, Record, Collection, Slice, Map, Interface, NullStringMap, GeoPoint }

/// <summary>A Go type as dbx and database/sql see a scan target: its kind, element type, struct shape and Go's name for it.</summary>
internal sealed class DbxType
{
    private DbxType(GoKind kind, string name, DbxType? elem = null, DbxShape? shape = null) => (Kind, Name, Elem, Shape) = (kind, name, elem, shape);

    public GoKind Kind { get; }
    public string Name { get; }
    public DbxType? Elem { get; }
    public DbxShape? Shape { get; }

    public static readonly DbxType String = new(GoKind.String, "string");
    public static readonly DbxType Int64 = new(GoKind.Int64, "int64");
    public static readonly DbxType Float64 = new(GoKind.Float64, "float64");
    public static readonly DbxType Bool = new(GoKind.Bool, "bool");
    public static readonly DbxType Time = new(GoKind.Time, "time.Time");
    public static readonly DbxType DateTime = new(GoKind.DateTime, "types.DateTime");
    public static readonly DbxType GeoPoint = new(GoKind.GeoPoint, "types.GeoPoint");
    public static readonly DbxType JsonMap = new(GoKind.JsonMap, "types.JSONMap[interface {}]");
    public static readonly DbxType JsonArray = new(GoKind.JsonArray, "types.JSONArray[interface {}]");
    public static readonly DbxType Record = new(GoKind.Record, "core.Record");
    public static readonly DbxType Collection = new(GoKind.Collection, "core.Collection");
    public static readonly DbxType Map = new(GoKind.Map, "map[string]interface {}");
    public static readonly DbxType Interface = new(GoKind.Interface, "interface {}");
    public static readonly DbxType AnySlice = new(GoKind.Slice, "[]interface {}", Interface);
    public static readonly DbxType NullStringMap = new(GoKind.NullStringMap, "dbx.NullStringMap");

    /// <summary>sql.NullString, which dbx scans the columns a struct has no field for into: it takes any value.</summary>
    public static readonly DbxType NullString = new(GoKind.Interface, "sql.NullString");

    public static DbxType PtrTo(DbxType elem) => new(GoKind.Ptr, "*" + elem.Name, elem);

    public static DbxType SliceOf(DbxType elem) => new(GoKind.Slice, "[]" + elem.Name, elem);

    public static DbxType StructOf(DbxShape shape, string name) => new(GoKind.Struct, name, shape: shape);

    /// <summary>reflect.Kind's name.</summary>
    public string KindName => Kind switch
    {
        GoKind.String => "string",
        GoKind.Int64 => "int64",
        GoKind.Float64 => "float64",
        GoKind.Bool => "bool",
        GoKind.Ptr => "ptr",
        GoKind.Slice or GoKind.JsonArray => "slice",
        GoKind.Map or GoKind.JsonMap or GoKind.NullStringMap => "map",
        GoKind.Interface => "interface",
        _ => "struct",
    };

    /// <summary>Go's zero value of the type (a struct's fields at their zero values, a nil pointer, map or slice).</summary>
    public object? Zero() => Kind switch
    {
        GoKind.String => "",
        GoKind.Int64 => 0L,
        GoKind.Float64 => 0d,
        GoKind.Bool => false,
        GoKind.Time => GoTime.Utc(GoInstant.Zero),
        GoKind.DateTime => GoInstant.Zero,
        GoKind.GeoPoint => default(GeoPoint),
        GoKind.JsonMap => new GoJsonMap(null),
        GoKind.JsonArray => new GoJsonArray(null),
        GoKind.Struct => DbxStruct.Zero(Shape!),
        GoKind.Record => DbxScan.BlankRecord(),
        GoKind.Collection => new Collection(),
        GoKind.Slice => new GoSlice(Elem!),
        _ => null,
    };
}

/// <summary>Go's names and kinds of the values a script passes (goja's exports).</summary>
internal static class GoTypes
{
    /// <summary>Go's %T of <paramref name="v"/>, or of what it points to with <paramref name="deref"/>.</summary>
    public static string NameOf(object? v, bool deref) => v switch
    {
        null => "<nil>",
        long => "int64",
        double => "float64",
        string => "string",
        bool => "bool",
        byte[] => "[]uint8",
        GoTime or DateTime => "time.Time",
        GoInstant => "types.DateTime",
        GeoPoint => "types.GeoPoint",
        GoNamedSlice s => s.GoType,
        List<object?> => "[]interface {}",
        System.Numerics.BigInteger => deref ? "big.Int" : "*big.Int",
        ApiException => deref ? "router.ApiError" : "*router.ApiError",
        Dictionary<string, object?> => "map[string]interface {}",
        GoJsonMap => DbxType.JsonMap.Name,
        GoJsonArray => DbxType.JsonArray.Name,
        DbxHashExp => "dbx.HashExp",
        DbxExpr e => (deref ? "dbx." : "*dbx.") + e.GetType().Name[3..],
        DbxStruct s => (deref ? "" : "*") + s.Shape.Type.Name,
        Rec => deref ? "core.Record" : "*core.Record",
        Collection => deref ? "core.Collection" : "*core.Collection",
        GoSlice s => (deref ? "" : "*") + DbxType.SliceOf(s.Elem).Name,
        GoPtr p => deref ? p.Elem.Name : "*" + p.Elem.Name,
        _ => (deref ? "" : "*") + v.GetType().Name,
    };

    /// <summary>reflect.Kind's name for <paramref name="v"/>, or for what it points to with <paramref name="deref"/>.</summary>
    public static string KindOf(object? v, bool deref) => v switch
    {
        DbxHashExp or Dictionary<string, object?> => "map",
        List<object?> => "slice",
        GoSlice when deref => "slice",
        GoPtr p when deref => p.Elem.KindName,
        DbxExpr or DbxStruct or Rec or Collection or GoSlice or GoPtr when !deref => "ptr",
        _ => "struct",
    };

    /// <summary>The Go type of a value as goja exports it (an arrayOf model or a DynamicModel shape value).</summary>
    public static DbxType? TypeOf(object? v) => v switch
    {
        null => null,
        string => DbxType.String,
        long => DbxType.Int64,
        double => DbxType.Float64,
        bool => DbxType.Bool,
        DateTime or GoTime => DbxType.Time,
        GoInstant => DbxType.DateTime,
        GeoPoint => DbxType.GeoPoint,
        GoJsonMap => DbxType.JsonMap,
        GoJsonArray => DbxType.JsonArray,
        Dictionary<string, object?> => DbxType.Map,
        List<object?> => DbxType.AnySlice,
        DbxStruct s => DbxType.PtrTo(s.Shape.Type),
        Rec => DbxType.PtrTo(DbxType.Record),
        Collection => DbxType.PtrTo(DbxType.Collection),
        GoPtr p => DbxType.PtrTo(p.Elem),
        GoSlice s => DbxType.PtrTo(DbxType.SliceOf(s.Elem)),
        _ => DbxType.Interface,
    };
}

/// <summary>A non-nil Go pointer to a value of <see cref="Elem"/> (the null helpers' values, a pointer field once set).</summary>
internal sealed class GoPtr(DbxType elem, object? value) : IGoJsonMarshaler
{
    public DbxType Elem { get; } = elem;
    public object? Value { get; set; } = value;

    public string? MarshalGoJson() => GoJsonWriter.TryMarshal(Value);
}

/// <summary>PocketBase's types.JSONMap[any]: a map whose JSON is "{}" when nil.</summary>
internal sealed class GoJsonMap(Dictionary<string, object?>? map) : IGoJsonMarshaler
{
    public Dictionary<string, object?>? Map { get; set; } = map;

    public string Json() => Map is null ? "{}" : GoJsonWriter.TryMarshal(Map) ?? "{}";

    public string? MarshalGoJson() => Json();
}

/// <summary>PocketBase's types.JSONArray[any]: a list whose JSON is "[]" when nil.</summary>
internal sealed class GoJsonArray(List<object?>? items) : IGoJsonMarshaler
{
    public List<object?>? Items { get; set; } = items;

    public string Json() => Items is null ? "[]" : GoJsonWriter.TryMarshal(Items) ?? "[]";

    public string? MarshalGoJson() => Json();
}

/// <summary>
/// A pointer to a slice of <see cref="Elem"/> (PocketBase's <c>arrayOf(model)</c>), which dbx's all and column append to.
/// Its JSON is the slice's, as json v2 writes it: a list, "[]" while nil.
/// </summary>
internal sealed class GoSlice(DbxType elem) : IGoJsonMarshaler
{
    public DbxType Elem { get; } = elem;
    public List<object?> Items { get; set; } = [];

    public string? MarshalGoJson() => GoJsonWriter.TryMarshal(Items);
}

/// <summary>One field of a DynamicModel struct: the shape's key (its db tag), Go's field name and the JavaScript name.</summary>
internal sealed record DbxField(string Key, string GoName, string JsName, DbxType Type, object? Default);

/// <summary>The struct type PocketBase's DynamicModel makes from a shape (reflect.StructOf): its fields in key order.</summary>
internal sealed class DbxShape
{
    public DbxShape(DbxField[] fields)
    {
        Fields = fields;
        var name = new StringBuilder("struct { ");
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0) name.Append("; ");
            var f = fields[i];
            name.Append(f.GoName).Append(' ').Append(f.Type.Name).Append(' ')
                .Append(Mail.GoMime.Quote("db:\"" + f.Key + "\" json:\"" + f.Key + "\" form:\"" + f.Key + "\""));
        }
        Type = DbxType.StructOf(this, name.Append(" }").ToString());
        for (var i = 0; i < fields.Length; i++) ByKey[fields[i].Key] = i;
    }

    public DbxField[] Fields { get; }
    public DbxType Type { get; }
    public Dictionary<string, int> ByKey { get; } = new(StringComparer.Ordinal);

    /// <summary>The struct type as dbx's struct info reads it (<see cref="DbxModel"/>), made on first use.</summary>
    internal GoStructType? StructType { get; set; }
}

/// <summary>A place in a Go value (a struct's field) that a script holds as an object of the value in it.</summary>
internal interface IGoPlace
{
    object Value { get; set; }
}

/// <summary>An instance of a DynamicModel struct (a pointer to it, as PocketBase returns it).</summary>
internal sealed class DbxStruct(DbxShape shape, object?[] values) : IGoJsonMarshaler
{
    public DbxShape Shape { get; } = shape;
    public object?[] Values { get; } = values;

    // the fields that a script holds as objects
    private Place?[]? _places;

    /// <summary>
    /// The field as a script holds it (Go hands out a pointer to it): what a script changes in the object, it changes in
    /// the struct, and what the struct gets, the object shows.
    /// </summary>
    public IGoPlace PlaceOf(int index) => (_places ??= new Place?[Values.Length])[index] ??= new(this, index);

    /// <summary>Another value for a field. An object that a script holds of the old one keeps that, as goja's does.</summary>
    public void Replace(int index, object? value)
    {
        if (_places?[index] is { } held)
        {
            held.Leave();
            _places[index] = null;
        }
        Values[index] = value;
    }

    private sealed class Place(DbxStruct owner, int index) : IGoPlace
    {
        private DbxStruct? _owner = owner;
        private object? _own;

        public object Value
        {
            get => (_owner is { } s ? s.Values[index] : _own)!;
            set
            {
                if (_owner is { } s) s.Values[index] = value;
                else _own = value;
            }
        }

        public void Leave() => (_own, _owner) = (Value, null);
    }

    public static DbxStruct Zero(DbxShape shape)
    {
        var values = new object?[shape.Fields.Length];
        for (var i = 0; i < values.Length; i++) values[i] = shape.Fields[i].Type.Zero();
        return new DbxStruct(shape, values);
    }

    public string? MarshalGoJson()
    {
        var sb = new StringBuilder("{");
        for (var i = 0; i < Values.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(GoJsonWriter.TryMarshal(Shape.Fields[i].Key)).Append(':').Append(GoJsonWriter.TryMarshal(Values[i]) ?? "null");
        }
        return sb.Append('}').ToString();
    }
}

/// <summary>dbx.NullStringMap: each column's value as a nullable string (PocketBase reads records through it).</summary>
internal sealed class DbxNullStringMap : Dictionary<string, string?>
{
    public DbxNullStringMap() : base(StringComparer.Ordinal) { }
}

/// <summary>
/// dbx's Rows (one, all, column, row, ScanStruct) and database/sql's Scan with its conversions (convertAssign), as a
/// script's targets get the values: Go's errors ("sql: Scan error on column index 0, name \"n\": converting NULL to int64
/// is unsupported", "Invalid variable type: must be a pointer") and panics.
/// </summary>
internal static class DbxScan
{
    private const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    private static DbxError VarType(string s) => new("Invalid variable type: " + s);

    // A scan destination: a place holding a value of a Go type (a pointer to it, in Go).
    private readonly record struct Slot(DbxType Type, Func<object?> Get, Action<object?> Set);

    private static readonly Slot Discard = new(DbxType.NullString, () => null, _ => { });

    internal static Rec BlankRecord()
    {
        var c = new Collection();
        c.EnsureSystemFields();
        return Rec.New(c.Prepare());
    }

    // PocketBase's Record.PostScan: an id is required, and the record of no collection panics (its FieldsData).
    private static void PostScanRecord(Rec r)
    {
        if (string.IsNullOrEmpty(r.Id)) throw new DbxError("missing record primary key");
        if (r.Collection.Id.Length == 0 && r.Collection.Name.Length == 0) throw new GoPanicException(NilPanic);
        r.MarkAsNotNew();
    }

    // ---- dbx's Rows -----------------------------------------------------------------------------------------------

    /// <summary>dbx's rows.one: the first row into a struct (or a NullStringMap); no row is sql.ErrNoRows.</summary>
    public static void One(DbxRows rows, object? target)
    {
        if (!rows.Next()) throw rows.IterError is { } err ? new DbxError(err) : DbxError.NoRowsError();
        switch (target)
        {
            case null:
                throw new GoPanicException(NilPanic);
            case DbxNullStringMap map:
                ScanMap(rows, map);
                return;
            case GoPtr { Elem.Kind: GoKind.JsonMap or GoKind.Map }:
            case GoJsonMap or Dictionary<string, object?>:
                throw VarType("must be a NullStringMap");
            default:
                ScanStruct(rows, target);
                return;
        }
    }

    /// <summary>dbx's rows.all: every row appended to the slice as a new struct (or NullStringMap).</summary>
    public static void All(DbxRows rows, object? target)
    {
        if (target is not (GoSlice or GoPtr or DbxStruct or Rec or Collection)) throw VarType("must be a pointer");
        if (target is not GoSlice slice) throw VarType("must be a slice of struct or NullStringMap");
        var et = slice.Elem;
        if (et.Kind is GoKind.Map or GoKind.JsonMap or GoKind.NullStringMap)
        {
            while (rows.Next())
            {
                if (et.Kind != GoKind.NullStringMap) throw VarType("must be a slice of struct or NullStringMap");
                var map = new DbxNullStringMap();
                ScanMap(rows, map);
                slice.Items.Add(map);
            }
            return;
        }
        var bt = et.Kind == GoKind.Ptr ? et.Elem! : et;
        if (bt.Kind is not (GoKind.Struct or GoKind.Record or GoKind.Collection or GoKind.Time or GoKind.DateTime))
            throw VarType("must be a slice of struct or NullStringMap");
        while (rows.Next())
        {
            var ev = bt.Zero();
            ScanInto(rows, ev);
            if (ev is Rec r) PostScanRecord(r);
            else if (ev is Collection c) PostScanCollection(c);
            slice.Items.Add(ev);
        }
    }

    /// <summary>dbx's rows.column: the first column of each row appended to the slice.</summary>
    public static void Column(DbxRows rows, object? target)
    {
        if (target is not GoSlice slice) throw VarType("must be a pointer to a slice");
        var count = rows.Columns.Length;
        while (rows.Next())
        {
            var ev = slice.Elem.Zero();
            var slots = new Slot[count];
            slots[0] = new Slot(slice.Elem, () => ev, v => ev = v);
            for (var i = 1; i < count; i++) slots[i] = Discard;
            Scan(rows, slots);
            slice.Items.Add(ev);
        }
    }

    /// <summary>dbx's rows.row: the first row's columns into the targets.</summary>
    public static void Row(DbxRows rows, object?[] targets)
    {
        if (!rows.Next()) throw rows.IterError is { } err ? new DbxError(err) : DbxError.NoRowsError();
        Scan(rows, [.. targets.Select(DestSlot)]);
    }

    /// <summary>dbx's Rows.ScanStruct: the current row into a struct's fields by their db names.</summary>
    public static void ScanStruct(DbxRows rows, object? target)
    {
        switch (target)
        {
            case DbxStruct or Rec or Collection:
                break;
            case GoPtr p:
                // a pointer to a non-struct (dbx's indirect allocates a nil pointer on the way)
                if (p.Elem.Kind is GoKind.Struct or GoKind.Record or GoKind.Collection)
                {
                    p.Value ??= p.Elem.Zero();
                    target = p.Value;
                    break;
                }
                throw VarType("must be a pointer to a struct");
            case GoSlice:
                throw VarType("must be a pointer to a struct");
            default:
                throw VarType("must be a pointer");
        }
        ScanInto(rows, target);
        if (target is Rec r) PostScanRecord(r);
        else if (target is Collection c) PostScanCollection(c);
    }

    // The current row into a struct value's fields.
    private static void ScanInto(DbxRows rows, object? target)
    {
        var cols = rows.Columns;
        switch (target)
        {
            case DbxStruct s:
                var slots = new Slot[cols.Length];
                for (var i = 0; i < cols.Length; i++) slots[i] = FieldSlot(s, cols[i]) ?? Discard;
                Scan(rows, slots);
                return;
            case Rec r:
                var rslots = new Slot[cols.Length];
                for (var i = 0; i < cols.Length; i++)
                    rslots[i] = cols[i] == "id" ? new Slot(DbxType.String, () => r.Id, v => r.RawSet("id", v)) : Discard;
                Scan(rows, rslots);
                return;
            case Collection c:
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < cols.Length; i++) row[cols[i]] = rows.Current[i];
                c.ScanRow(row);
                return;
            default:
                // a struct without db fields (time.Time, types.DateTime): every column is discarded
                Scan(rows, [.. cols.Select(_ => Discard)]);
                return;
        }
    }

    // The field for a column. A struct in the struct has no column of its own: "v.x" is the field x of the one in v,
    // which is made when a query has such a column.
    private static Slot? FieldSlot(DbxStruct s, string column)
    {
        while (true)
        {
            if (s.Shape.ByKey.TryGetValue(column, out var index))
                return Inner(index) is not null ? null : new Slot(s.Shape.Fields[index].Type, () => s.Values[index], v => s.Values[index] = v);
            var dot = column.IndexOf('.');
            if (dot < 0 || !s.Shape.ByKey.TryGetValue(column[..dot], out index) || Inner(index) is not { } shape) return null;
            if (s.Values[index] is not DbxStruct inner) s.Values[index] = inner = DbxStruct.Zero(shape);
            (s, column) = (inner, column[(dot + 1)..]);
        }

        DbxShape? Inner(int i) => s.Shape.Fields[i].Type is { Kind: GoKind.Ptr, Elem: { Kind: GoKind.Struct } elem } ? elem.Shape : null;
    }

    private static void PostScanCollection(Collection c)
    {
        c.MarkAsNotNew();
        c.Prepare();
    }

    /// <summary>dbx's Rows.ScanMap on the current row (database/sql's checks first).</summary>
    public static void ScanMapChecked(DbxRows rows, DbxNullStringMap map)
    {
        if (rows.Closed) throw new DbxError(rows.IterError ?? "sql: Rows are closed");
        if (rows.Position < 0) throw new DbxError("sql: Scan called without calling Next");
        ScanMap(rows, map);
    }

    // dbx's Rows.ScanMap: each column as a nullable string.
    private static void ScanMap(DbxRows rows, DbxNullStringMap map)
    {
        var row = rows.Current;
        for (var i = 0; i < rows.Columns.Length; i++) map[rows.Columns[i]] = NullString(row[i]);
    }

    private static string? NullString(object? v) => v switch
    {
        null => null,
        string s => s,
        byte[] b => GoUtf8.Decode(b),
        GoTime t => t.Rfc3339Nano(),
        _ => AsString(v),
    };

    // A row() target as a scan destination: a pointer's element; anything else is no pointer to Go.
    private static Slot DestSlot(object? target) => target switch
    {
        GoPtr p => new Slot(p.Elem, () => p.Value, v => p.Value = v),
        DbxStruct s => new Slot(s.Shape.Type, () => s, _ => { }),
        Rec r => new Slot(DbxType.Record, () => r, _ => { }),
        Collection c => new Slot(DbxType.Collection, () => c, _ => { }),
        GoSlice sl => new Slot(DbxType.SliceOf(sl.Elem), () => sl, _ => { }),
        _ => new Slot(null!, () => null, _ => { }),
    };

    // database/sql's Rows.Scan: the current row's values into the destinations, in order.
    private static void Scan(DbxRows rows, Slot[] dests)
    {
        if (rows.Closed) throw new DbxError(rows.IterError ?? "sql: Rows are closed");
        if (rows.Position < 0) throw new DbxError("sql: Scan called without calling Next");
        var row = rows.Current;
        if (dests.Length != row.Length)
            throw new DbxError("sql: expected " + row.Length.ToString(CultureInfo.InvariantCulture) + " destination arguments in Scan, not " + dests.Length.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < row.Length; i++)
        {
            if (ConvertAssign(dests[i], row[i]) is { } error)
                throw new DbxError("sql: Scan error on column index " + i.ToString(CultureInfo.InvariantCulture) + ", name " + Mail.GoMime.Quote(rows.Columns[i]) + ": " + error);
        }
    }

    /// <summary>Scans the current row into JavaScript targets (Rows.scan in a script).</summary>
    public static void ScanTargets(DbxRows rows, object?[] targets) => Scan(rows, [.. targets.Select(DestSlot)]);

    // ---- database/sql's convertAssign ------------------------------------------------------------------------------

    // GeoPoint.Scan: a text is JSON, any other value is written as JSON first; NULL leaves the point as it is
    private static string? ScanGeoPoint(Slot dest, object? src)
    {
        if (src is null) return null;
        var point = dest.Get() is GeoPoint old ? old : default;
        var json = src as byte[] ?? Encoding.UTF8.GetBytes(src as string ?? GoJsonWriter.TryMarshal(src) ?? "");
        if (GeoPoint.Decode(json, ref point) is { } error)
            return "[GeoPoint] unable to scan value " + (src is byte[] bytes ? "[" + string.Join(' ', bytes) + "]" : AsString(src)) + ": " + error;
        dest.Set(point);
        return null;
    }

    private static string? ConvertAssign(Slot dest, object? src)
    {
        var t = dest.Type;
        if (t is null) return "destination not a pointer";
        if (ReferenceEquals(t, DbxType.NullString)) return null; // NullString.Scan: NULL or any value as text
        switch (src)
        {
            case string s when t.Kind == GoKind.String:
                dest.Set(s);
                return null;
            case byte[] b when t.Kind == GoKind.String:
                dest.Set(GoUtf8.Decode(b));
                return null;
            case GoTime tm when t.Kind == GoKind.Time:
                dest.Set(tm);
                return null;
            case GoTime tm when t.Kind == GoKind.String:
                dest.Set(tm.Rfc3339Nano());
                return null;
            case null when t.Kind == GoKind.Interface:
                dest.Set(null);
                return null;
        }
        switch (t.Kind)
        {
            case GoKind.String when src is bool or long or double:
                dest.Set(AsString(src));
                return null;
            case GoKind.Bool:
                if (ConvertBool(src, out var bv) is { } boolError) return boolError;
                dest.Set(bv);
                return null;
            case GoKind.Interface:
                dest.Set(src);
                return null;
            // Scanners
            case GoKind.JsonMap:
                return ScanJsonMap(dest, src);
            case GoKind.JsonArray:
                return ScanJsonArray(dest, src);
            case GoKind.GeoPoint:
                return ScanGeoPoint(dest, src);
            case GoKind.DateTime:
                dest.Set(src switch
                {
                    GoTime tm => tm.Instant,
                    string { Length: 0 } => GoInstant.Zero,
                    _ => GoDate.ParseDateTime(src is long or string ? src : AsString(src)),
                });
                return null;
        }
        // reflect: an assignable value, then conversions through text
        if ((src is long && t.Kind == GoKind.Int64) || (src is double && t.Kind == GoKind.Float64))
        {
            dest.Set(src);
            return null;
        }
        switch (t.Kind)
        {
            case GoKind.Ptr:
                if (src is null)
                {
                    dest.Set(null);
                    return null;
                }
                var p = new GoPtr(t.Elem!, t.Elem!.Zero());
                dest.Set(p);
                return ConvertAssign(new Slot(p.Elem, () => p.Value, v => p.Value = v), src);
            case GoKind.Int64:
            {
                if (src is null) return "converting NULL to int64 is unsupported";
                var s = AsString(src);
                if (ParseInt10(s, out var n) is { } err) return "converting driver.Value type " + GoTypes.NameOf(src, false) + " (" + Quoted(src, s) + ") to a int64: " + err;
                dest.Set(n);
                return null;
            }
            case GoKind.Float64:
            {
                if (src is null) return "converting NULL to float64 is unsupported";
                var s = AsString(src);
                var f = GoCast.ParseFloat(s, out var range);
                if (f is null) return "converting driver.Value type " + GoTypes.NameOf(src, false) + " (" + Quoted(src, s) + ") to a float64: " + (range ? "value out of range" : "invalid syntax");
                dest.Set(f.Value);
                return null;
            }
            case GoKind.String when src is null:
                return "converting NULL to string is unsupported";
        }
        return "unsupported Scan, storing driver.Value type " + GoTypes.NameOf(src, false) + " into type *" + t.Name;
    }

    // %q of a driver value's text: a blob's own bytes, which needn't be UTF-8
    private static string Quoted(object? src, string text) => src is byte[] bytes ? GoJsonV1.QuoteBytes(bytes) : Mail.GoMime.Quote(text);

    // database/sql's asString: Go's text of a driver value.
    internal static string AsString(object? v) => v switch
    {
        string s => s,
        byte[] b => GoUtf8.Decode(b),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => GoFloat.G(d),
        bool b => b ? "true" : "false",
        GoTime t => t.ToString(),
        null => "<nil>",
        _ => v.ToString() ?? "",
    };

    // driver.Bool.ConvertValue.
    private static string? ConvertBool(object? src, out bool value)
    {
        value = false;
        switch (src)
        {
            case bool b:
                value = b;
                return null;
            case string or byte[]:
                var s = src is string str ? str : GoUtf8.Decode((byte[])src);
                if (GoCast.ParseBool(s) is { } parsed)
                {
                    value = parsed;
                    return null;
                }
                return "sql/driver: couldn't convert " + Quoted(src, s) + " into type bool";
            case long l:
                if (l is 0 or 1)
                {
                    value = l == 1;
                    return null;
                }
                return "sql/driver: couldn't convert " + l.ToString(CultureInfo.InvariantCulture) + " into type bool";
            default:
                return "sql/driver: couldn't convert " + AsString(src) + " (" + GoTypes.NameOf(src, false) + ") into type bool";
        }
    }

    // strconv.ParseInt(s, 10, 64): the first problem met is the error.
    private static string? ParseInt10(string s, out long value)
    {
        value = 0;
        if (s.Length == 0) return "invalid syntax";
        var neg = false;
        var body = s.AsSpan();
        if (body[0] == '+') body = body[1..];
        else if (body[0] == '-') { neg = true; body = body[1..]; }
        if (body.Length == 0) return "invalid syntax";
        ulong n = 0;
        var range = false;
        foreach (var c in body)
        {
            if (c is < '0' or > '9') return "invalid syntax";
            if (n >= ulong.MaxValue / 10 + 1) { range = true; break; }
            var n1 = n * 10 + (ulong)(c - '0');
            if (n1 < n * 10) { range = true; break; }
            n = n1;
        }
        if (range) return "value out of range";
        if (!neg && n >= 1UL << 63) return "value out of range";
        if (neg && n > 1UL << 63) return "value out of range";
        value = neg ? (long)(0 - n) : (long)n;
        return null;
    }

    // types.JSONMap.Scan and types.JSONArray.Scan.
    private static string? ScanJsonMap(Slot dest, object? src)
    {
        if (JsonData(src) is not { } data) return "failed to unmarshal JSONMap[T] value: " + GoQ(src);
        if (data.Length == 0) data = "{}"u8.ToArray();
        var m = dest.Get() as GoJsonMap ?? new GoJsonMap(null);
        object? target = m.Map;
        var error = GoJsonText.Unmarshal(data, map: true, DbxType.JsonMap.Name, ref target);
        m.Map = target as Dictionary<string, object?>;
        dest.Set(m);
        return error;
    }

    private static string? ScanJsonArray(Slot dest, object? src)
    {
        if (JsonData(src) is not { } data) return "failed to unmarshal JSONArray value: " + GoQ(src);
        if (data.Length == 0) data = "[]"u8.ToArray();
        var a = dest.Get() as GoJsonArray ?? new GoJsonArray(null);
        object? target = a.Items;
        var error = GoJsonText.Unmarshal(data, map: false, DbxType.JsonArray.Name, ref target);
        a.Items = target as List<object?>;
        dest.Set(a);
        return error;
    }

    private static byte[]? JsonData(object? src) => src switch
    {
        null => [],
        byte[] b => b,
        string s => Encoding.UTF8.GetBytes(s),
        _ => null,
    };

    // fmt's %q of a driver value: a quoted rune for an integer, the quoted text of a Stringer.
    private static string GoQ(object? v) => v switch
    {
        long l => QuoteRune(l is < 0 or > 0x10FFFF || l is >= 0xD800 and <= 0xDFFF ? 0xFFFD : (int)l),
        double d => "%!q(float64=" + GoFloat.G(d) + ")",
        GoTime t => Mail.GoMime.Quote(t.ToString()),
        _ => Mail.GoMime.Quote(AsString(v)),
    };

    // strconv.QuoteRune.
    private static string QuoteRune(int r)
    {
        var sb = new StringBuilder("'");
        switch (r)
        {
            case '\'': sb.Append("\\'"); break;
            case '\\': sb.Append("\\\\"); break;
            case '\a': sb.Append("\\a"); break;
            case '\b': sb.Append("\\b"); break;
            case '\f': sb.Append("\\f"); break;
            case '\n': sb.Append("\\n"); break;
            case '\r': sb.Append("\\r"); break;
            case '\t': sb.Append("\\t"); break;
            case '\v': sb.Append("\\v"); break;
            default:
                var text = char.ConvertFromUtf32(r);
                var cat = CharUnicodeInfo.GetUnicodeCategory(text, 0);
                var printable = r >= 0x20 && r != 0x7F && cat is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    && (cat != UnicodeCategory.SpaceSeparator || r == ' ');
                if (printable) sb.Append(text);
                else if (r < 0x80) sb.Append("\\x").Append(r.ToString("x2", CultureInfo.InvariantCulture));
                else if (r < 0x10000) sb.Append("\\u").Append(r.ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append("\\U").Append(r.ToString("x8", CultureInfo.InvariantCulture));
                break;
        }
        return sb.Append('\'').ToString();
    }

    // ---- PocketBase's record queries ------------------------------------------------------------------------------

    /// <summary>PocketBase's newRecordFromNullStringMap: each field's value prepared from its column's text.</summary>
    public static Rec RecordFrom(Collection c, DbxNullStringMap data)
    {
        var r = Rec.FromNullStrings(c, data);
        PostScanRecord(r);
        return r;
    }
}
