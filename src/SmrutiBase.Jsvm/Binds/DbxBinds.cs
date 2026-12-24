using System.Text;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's database API for scripts (B9 phase 2 step 4): <c>$dbx</c> (dbx's expressions), the query builders
/// <c>$app.db()</c>, <c>concurrentDB()</c>, <c>nonconcurrentDB()</c> and their aux versions, <c>recordQuery</c>,
/// <c>collectionQuery</c>, <c>logQuery</c>, <c>modelQuery</c> and <c>auxModelQuery</c>, and the scan targets of its
/// baseBinds: <c>DynamicModel</c> (a struct made from a shape, its fields under goja's names), <c>arrayOf</c> (a
/// pointer to a slice, which all() and column() fill) and the null helpers (pointers to a zero value). Values cross
/// as goja converts them: a whole number is Go's int64, a Date a local time.Time; errors are Go's (GoError), and Go's
/// panics (a nil expression, a bad shape, a record of no collection) end the request with a 500.
/// </summary>
internal static class DbxBinds
{
    // ---- expressions ------------------------------------------------------------------------------------------------

    // dbx's expression types are structs without exported fields: goja writes them as {} (LikeExp has its Like).
    static readonly JsClass<DbxExpr> ExpressionClass = new JsClass<DbxExpr>("Expression")
        .Method("build", 2, (c, e) => c.Vm.NewString(e.Build(Map(c, 1) ?? Params())))
        .Json(_ => "{}");

    static readonly JsClass<DbxHashExp> HashExpClass = new JsClass<DbxHashExp>("HashExp", ExpressionClass)
        .Json(h => GoJsonWriter.TryMarshal(h.Map) ?? "{}");

    static readonly JsClass<DbxLikeExp> LikeExpClass = new JsClass<DbxLikeExp>("LikeExp", ExpressionClass)
        .Value("like", l => l.Like)
        .Method("escape", 0, (c, l) =>
        {
            l.EscapeChars = c.Strings(0);
            return c.Vm.Dup(c.This);
        })
        .Method("match", 2, (c, l) =>
        {
            l.Left = c.Bool(0);
            l.Right = c.Bool(1);
            return c.Vm.Dup(c.This);
        })
        .Json(l => "{\"like\":" + GoJsonWriter.TryMarshal(l.Like) + "}");

    // ---- builders and queries ---------------------------------------------------------------------------------------

    static readonly JsClass<DbxDb> BuilderClass = new JsClass<DbxDb>("Builder")
        .Method("newQuery", 1, (c, db) => c.Return(db.NewQuery(c.String(0))))
        .Method("select", 0, (c, db) => c.Return(db.Select(c.Strings(0))))
        .Method("insert", 2, (c, db) => c.Return(db.Insert(c.String(0), Map(c, 1) ?? Params())))
        .Method("upsert", 2, (c, db) => c.Return(db.Upsert()))
        .Method("update", 3, (c, db) => c.Return(db.Update(c.String(0), Map(c, 1) ?? Params(), Expr(c, 2))))
        .Method("delete", 2, (c, db) => c.Return(db.Delete(c.String(0), Expr(c, 1))))
        .Method("createTable", 2, (c, db) => c.Return(db.CreateTable(c.String(0), TextMap(c, 1), c.Strings(2))))
        .Method("renameTable", 2, (c, db) => c.Return(db.RenameTable(c.String(0), c.String(1))))
        .Method("dropTable", 1, (c, db) => c.Return(db.DropTable(c.String(0))))
        .Method("truncateTable", 1, (c, db) => c.Return(db.TruncateTable(c.String(0))))
        .Method("addColumn", 3, (c, db) => c.Return(db.AddColumn(c.String(0), c.String(1), c.String(2))))
        .Method("dropColumn", 2, (c, db) => c.Return(db.DropColumn(c.String(0), c.String(1))))
        .Method("renameColumn", 3, (c, db) => c.Return(db.RenameColumn(c.String(0), c.String(1), c.String(2))))
        .Method("alterColumn", 3, (c, db) => c.Return(db.AlterColumn()))
        .Method("addPrimaryKey", 2, (c, db) => c.Return(db.AddPrimaryKey()))
        .Method("dropPrimaryKey", 2, (c, db) => c.Return(db.DropPrimaryKey()))
        .Method("addForeignKey", 5, (c, db) => c.Return(db.AddForeignKey()))
        .Method("dropForeignKey", 2, (c, db) => c.Return(db.DropForeignKey()))
        .Method("createIndex", 2, (c, db) => c.Return(db.CreateIndex(c.String(0), c.String(1), c.Strings(2), unique: false)))
        .Method("createUniqueIndex", 2, (c, db) => c.Return(db.CreateIndex(c.String(0), c.String(1), c.Strings(2), unique: true)))
        .Method("dropIndex", 2, (c, db) => c.Return(db.DropIndex(c.String(1))))
        .Method("quote", 1, (c, _) => c.Vm.NewString(DbxQuote.Quote(c.String(0))))
        .Method("quoteSimpleTableName", 1, (c, _) => c.Vm.NewString(DbxQuote.SimpleTableName(c.String(0))))
        .Method("quoteSimpleColumnName", 1, (c, _) => c.Vm.NewString(DbxQuote.SimpleColumnName(c.String(0))))
        .Method("generatePlaceholder", 1, (c, _) => c.Vm.NewString("?"))
        .Method("model", 1, (c, db) => c.Return(new DbxModelQuery(db, ModelArg(c, 0, "Builder.model"))))
        // dualDBBuilder's QueryBuilder is its concurrent builder's
        .Method("queryBuilder", 0, (c, db) => c.Return(new QueryBuilderRef(db)))
        .Method("unwrap", 0, (c, db) => c.Return(Raw(db)));

    // PocketBase's dualDBBuilder and a *dbx.DB: the pool under the builder (the dual one's readers).
    static RawDb Raw(DbxDb db) => new(new DbxDb(db.Db, db.Route == DbxRoute.Nonconcurrent ? DbxRoute.Nonconcurrent : DbxRoute.Concurrent, db.IsData, db.Context));

    /// <summary>dbx's DB: a builder with its pool's own members.</summary>
    sealed class RawDb(DbxDb builder) : IJsProxy
    {
        public DbxDb Builder { get; } = builder;
        public object Target => Builder;
    }

    static readonly JsClass<RawDb> RawDbClass = new JsClass<RawDb>("DB", BuilderClass)
        .Property("builder", (vm, db) => vm.ToJs(db.Builder))
        .Property("fieldMapper", (vm, _) => DbxHookBinds.FieldMapper(vm))
        .Property("tableMapper", (vm, _) => DbxHookBinds.TableMapper(vm))
        .Method("clone", 0, (c, db) => c.Return(Raw(db.Builder)))
        .Method("context", 0, (c, db) => c.Return(db.Builder.Context))
        .Method("withContext", 1, (c, db) => c.Return(new RawDb(new DbxDb(db.Builder.Db, db.Builder.Route, db.Builder.IsData, AppBinds.ContextOf(c.Any(0))))))
        .Method("driverName", 0, (c, _) => c.Vm.NewString("sqlite"))
        .Method("quoteTableName", 1, (c, _) => c.Vm.NewString(DbxQuote.TableName(c.String(0))))
        .Method("quoteColumnName", 1, (c, _) => c.Vm.NewString(DbxQuote.ColumnName(c.String(0))))
        .UnsupportedMethods("begin", "beginTx", "transactional", "transactionalContext", "wrap", "db", "close")
        .Unsupported("logFunc", "perfFunc", "queryLogFunc", "execLogFunc");

    // dbx's ModelQuery (no exported fields: goja writes it as {}).
    static readonly JsClass<DbxModelQuery> ModelQueryClass = new JsClass<DbxModelQuery>("ModelQuery")
        .Method("exclude", 0, (c, q) => Same(c, q.Exclude(c.Strings(0))))
        .Action("insert", 0, (c, q) => q.Insert(c.Strings(0)))
        .Action("update", 0, (c, q) => q.Update(c.Strings(0)))
        .Action("delete", 0, (_, q) => q.Delete())
        .Method("withContext", 1, (c, q) =>
        {
            q.Context = AppBinds.ContextOf(c.Any(0));
            return c.Vm.Dup(c.This);
        })
        .Method("context", 0, (c, q) => c.Return(q.Context ?? GoContext.Background))
        .Json(_ => "{}");

    // dbx's SqliteQueryBuilder: its embedded *BaseQueryBuilder is its one exported field, whose db isn't exported.
    static readonly JsClass<QueryBuilderRef> QueryBuilderClass = new JsClass<QueryBuilderRef>("QueryBuilder")
        .Embedded("baseQueryBuilder", () => BaseQueryBuilderClass!)
        .Method("db", 0, (c, q) => c.Return(Raw(q.Builder)))
        .Method("buildSelect", 3, (c, _) => c.Vm.NewString(DbxQueryBuilder.BuildSelect(StringSlice(c, 0), c.Bool(1), c.String(2))))
        .Method("buildFrom", 1, (c, _) => c.Vm.NewString(DbxQueryBuilder.BuildFrom(StringSlice(c, 0))))
        .Method("buildGroupBy", 1, (c, _) => c.Vm.NewString(DbxQueryBuilder.BuildGroupBy(StringSlice(c, 0))))
        .Method("buildJoin", 2, (c, _) =>
        {
            var joins = Joins(c, 0);
            var (p, nil) = ParamsArg(c, 1);
            return Built(c, DbxQueryBuilder.BuildJoin(joins, p), p, nil);
        })
        .Method("buildWhere", 2, (c, _) =>
        {
            var e = Expr(c, 0);
            var (p, nil) = ParamsArg(c, 1);
            return Built(c, DbxQueryBuilder.BuildWhere(e, p), p, nil);
        })
        .Method("buildHaving", 2, (c, _) =>
        {
            var e = Expr(c, 0);
            var (p, nil) = ParamsArg(c, 1);
            return Built(c, DbxQueryBuilder.BuildHaving(e, p), p, nil);
        })
        .Method("buildOrderByAndLimit", 4, (c, _) =>
        {
            var sql = c.String(0);
            var cols = StringSlice(c, 1);
            return c.Vm.NewString(DbxQueryBuilder.BuildOrderByAndLimit(sql, cols, c.Int(2), c.Int(3)));
        })
        .Method("buildUnion", 2, (c, q) =>
        {
            var unions = Unions(c, 0, q.Builder);
            var (p, nil) = ParamsArg(c, 1);
            return Built(c, DbxQueryBuilder.BuildUnion(unions, p), p, nil);
        })
        .Method("combineUnion", 2, (c, _) => c.Vm.NewString(DbxQueryBuilder.CombineUnion(c.String(0), c.String(1))))
        .Method("buildOrderBy", 1, (c, _) => c.Vm.NewString(DbxQueryBuilder.BuildOrderBy(StringSlice(c, 0))))
        .Method("buildLimit", 2, (c, _) => c.Vm.NewString(DbxQueryBuilder.BuildLimit(c.Int(0), c.Int(1))))
        .Json(_ => "{\"baseQueryBuilder\":{}}");

    /// <summary>A builder's query builder (dbx's SqliteQueryBuilder of that builder's database).</summary>
    sealed class QueryBuilderRef(DbxDb builder)
    {
        public DbxDb Builder { get; } = builder;
    }

    static readonly JsClass<DbxSelect> SelectQueryClass = new JsClass<DbxSelect>("SelectQuery")
        .Method("select", 0, (c, q) => Same(c, q.Select(c.Strings(0))))
        .Method("andSelect", 0, (c, q) => Same(c, q.AndSelect(c.Strings(0))))
        .Method("distinct", 1, (c, q) => Same(c, q.Distinct(c.Bool(0))))
        .Method("selectOption", 1, (c, q) => Same(c, q.SelectOption(c.String(0))))
        .Method("from", 0, (c, q) => Same(c, q.From(c.Strings(0))))
        .Method("where", 1, (c, q) => Same(c, q.Where(Expr(c, 0))))
        .Method("andWhere", 1, (c, q) => Same(c, q.AndWhere(Expr(c, 0))))
        .Method("orWhere", 1, (c, q) => Same(c, q.OrWhere(Expr(c, 0))))
        .Method("join", 3, (c, q) => Same(c, q.AddJoin(c.String(0), c.String(1), Expr(c, 2))))
        .Method("innerJoin", 2, (c, q) => Same(c, q.AddJoin("INNER JOIN", c.String(0), Expr(c, 1))))
        .Method("leftJoin", 2, (c, q) => Same(c, q.AddJoin("LEFT JOIN", c.String(0), Expr(c, 1))))
        .Method("rightJoin", 2, (c, q) => Same(c, q.AddJoin("RIGHT JOIN", c.String(0), Expr(c, 1))))
        .Method("orderBy", 0, (c, q) => Same(c, q.OrderBy(c.Strings(0))))
        .Method("andOrderBy", 0, (c, q) => Same(c, q.AndOrderBy(c.Strings(0))))
        .Method("groupBy", 0, (c, q) => Same(c, q.GroupBy(c.Strings(0))))
        .Method("andGroupBy", 0, (c, q) => Same(c, q.AndGroupBy(c.Strings(0))))
        .Method("having", 1, (c, q) => Same(c, q.Having(Expr(c, 0))))
        .Method("andHaving", 1, (c, q) => Same(c, q.AndHaving(Expr(c, 0))))
        .Method("orHaving", 1, (c, q) => Same(c, q.OrHaving(Expr(c, 0))))
        .Method("union", 1, (c, q) => Same(c, q.AddUnion(QueryArg(c, 0, q.Owner), all: false)))
        .Method("unionAll", 1, (c, q) => Same(c, q.AddUnion(QueryArg(c, 0, q.Owner), all: true)))
        .Method("limit", 1, (c, q) => Same(c, q.Limit(c.Int(0))))
        .Method("offset", 1, (c, q) => Same(c, q.Offset(c.Int(0))))
        .Method("bind", 1, (c, q) => Same(c, q.Bind(Map(c, 0) ?? Params())))
        .Method("andBind", 1, (c, q) => Same(c, q.AndBind(Map(c, 0) ?? Params())))
        .Method("preFragment", 1, (c, q) => Same(c, q.PreFragment(c.String(0))))
        .Method("postFragment", 1, (c, q) => Same(c, q.PostFragment(c.String(0))))
        .Method("build", 0, (c, q) => c.Return(q.Build()))
        .Method("one", 1, (c, q) => One(c, q.One))
        .Method("all", 1, (c, q) => Fill(c, q.All))
        .Method("column", 1, (c, q) => Fill(c, q.Column))
        .Method("row", 0, (c, q) =>
        {
            q.Row(Targets(c, 0));
            return JSValue.Undefined;
        })
        .Method("rows", 0, (c, q) => c.Return(q.Rows()))
        .Method("model", 2, (c, q) =>
        {
            var pk = Norm(c.AnyMarkingFunctions(0));
            if (q.Model(pk, ModelArg(c, 1, "SelectQuery.model")) is Rec found) Replace(c, 1, found);
            return JSValue.Undefined;
        })
        .Method("withContext", 1, (c, q) =>
        {
            q.Context = AppBinds.ContextOf(c.Any(0));
            return c.Vm.Dup(c.This);
        })
        .Method("context", 0, (c, q) => c.Return(q.Context ?? GoContext.Background))
        .Method("info", 0, DbxHookBinds.Info)
        .Method("withBuildHook", 1, DbxHookBinds.WithBuildHook)
        .Property("fieldMapper", (vm, _) => DbxHookBinds.FieldMapper(vm))
        .Property("tableMapper", (vm, _) => DbxHookBinds.TableMapper(vm));

    static readonly JsClass<DbxQuery> QueryClass = new JsClass<DbxQuery>("Query")
        .Method("sql", 0, (c, q) => c.Vm.NewString(q.Sql))
        .Method("params", 0, (c, q) => c.Return(q.Params))
        .Method("bind", 1, (c, q) => Same(c, q.Bind(Map(c, 0) ?? Params())))
        .Method("execute", 0, (c, q) => c.Return(q.Execute()))
        .Method("one", 1, (c, q) => One(c, q.One))
        .Method("all", 1, (c, q) => Fill(c, q.All))
        .Method("column", 1, (c, q) => Fill(c, q.Column))
        .Method("row", 0, (c, q) =>
        {
            q.Row(Targets(c, 0));
            return JSValue.Undefined;
        })
        .Method("rows", 0, (c, q) => c.Return(q.Rows()))
        // dbx prepares the statement for repeated runs; here every run prepares it, so these only keep the API.
        .Method("prepare", 0, (c, _) => c.Vm.Dup(c.This))
        .Method("close", 0, (_, _) => JSValue.Undefined)
        .Method("withContext", 1, (c, q) =>
        {
            q.Context = AppBinds.ContextOf(c.Any(0));
            return c.Vm.Dup(c.This);
        })
        .Method("context", 0, (c, q) => c.Return(q.Context ?? GoContext.Background))
        .Method("withExecHook", 1, DbxHookBinds.WithExecHook)
        .Method("withOneHook", 1, DbxHookBinds.WithOneHook)
        .Method("withAllHook", 1, DbxHookBinds.WithAllHook)
        .Property("fieldMapper", (vm, _) => DbxHookBinds.FieldMapper(vm))
        .LogFields()
        // dbx's Query.LastError is a field
        .Value("lastError", q => q.LastError is { } error ? new DbxError(error) : null);

    static readonly JsClass<DbxResult> ResultClass = new JsClass<DbxResult>("Result")
        .Method("rowsAffected", 0, (_, r) => JSValue.Number(r.RowsAffected))
        .Method("lastInsertId", 0, (_, r) => JSValue.Number(r.LastInsertId))
        // database/sql's driverResult: its one exported field is the embedded sync.Locker (the driver connection),
        // whose one exported member is its embedded sync.Mutex, which has none
        .Json(_ => "{\"locker\":{\"mutex\":{}}}");

    static readonly JsClass<DbxRows> RowsClass = new JsClass<DbxRows>("Rows")
        .Embedded("rows", () => SqlRowsClass!)
        .Method("next", 0, (_, r) => JSValue.Bool(r.Next()))
        .Action("scan", 0, (c, r) => DbxScan.ScanTargets(r, Targets(c, 0)))
        .Action("scanStruct", 1, (c, r) => DbxScan.ScanStruct(r, c.Any(0)))
        // goja passes a copy of the object as Go's map, so the values never reach the script (only the errors do).
        .Action("scanMap", 1, (_, r) => DbxScan.ScanMapChecked(r, new DbxNullStringMap()))
        .Method("columns", 0, (c, r) => r.Closed ? throw new DbxError("sql: Rows are closed") : c.Return(r.Columns))
        .Action("close", 0, (_, r) => r.Closed = true)
        .Method("err", 0, (c, r) => r.IterError is { } e ? c.Return(new DbxError(e)) : JSValue.Null)
        .Method("nextResultSet", 0, (_, _) => JSValue.Bool(false))
        .Method("columnTypes", 0, DbxHookBinds.ColumnTypes);

    static readonly JsClass<DbxRows> SqlRowsClass = RowsClass.View("SqlRows");

    static readonly JsClass<QueryBuilderRef> BaseQueryBuilderClass = QueryBuilderClass.View("BaseQueryBuilder");

    // ---- scan targets -----------------------------------------------------------------------------------------------

    // A DynamicModel: its fields are the object's own accessors (see DefineFields); the prototype has nothing.
    static readonly JsClass<DbxStruct> DynamicModelClass = new("DynamicModel");

    // arrayOf(model): a real array of the slice's items, standing for the slice.
    static readonly JsClass<GoSlice> SliceClass = new JsClass<GoSlice>("Slice").ArrayOf(s => s.Items);

    // A pointer (the null helpers, a pointer field once set): its JSON is the value's, and a number, string or boolean
    // is its value in an expression, as goja's wrapper of one is.
    static readonly JsClass<GoPtr> PtrClass = new JsClass<GoPtr>("Ptr")
        .Method("valueOf", 0, (c, p) => p.Value is string or long or double or bool ? c.Return(p.Value) : c.Vm.Dup(c.This))
        .Method("toString", 0, (c, p) => c.Vm.NewString(p.Value is string or long or bool ? GoCast.ToString(p.Value)
            : p.Value is double d ? JsConvert.Format(d) : "[object Object]"))
        .Json(p => p.MarshalGoJson());

    // types.JSONMap[any]: its methods only (goja doesn't show a named map type's entries); its JSON is the map's.
    static readonly JsClass<GoJsonMap> JsonMapClass = new JsClass<GoJsonMap>("JSONMap")
        .Method("get", 1, (c, m) => c.Return(m.Map is { } map && map.TryGetValue(c.String(0), out var v) ? v : null))
        .Action("set", 2, (c, m) =>
        {
            var key = c.String(0);
            var value = Norm(c.AnyMarkingFunctions(1));
            if (m.Map is null) throw new GoPanicException("assignment to entry in nil map");
            m.Map[key] = value;
        })
        .Method("string", 0, (c, m) => c.Vm.NewString(m.Json()))
        .Method("value", 0, (c, m) => c.Vm.NewString(m.Json()))
        .Action("scan", 1, ScanMap)
        .MarshalJson(m => m.Json())
        .Stringer(m => m.Json())
        .Json(m => m.Json());

    // JSONMap.Scan: the JSON's entries over the map's own; a map that couldn't be read is empty
    static void ScanMap(JsCall c, GoJsonMap m)
    {
        var data = c.Any(0) switch
        {
            null => [],
            string s => System.Text.Encoding.UTF8.GetBytes(s),
            byte[] b => b,
            _ => throw new GoError("failed to unmarshal JSONMap[T] value: " + CommandBinds.Sprintf("%q", c, 0)),
        };
        try
        {
            using var doc = ModelBinds.DecodeJson(data.Length == 0 ? "{}"u8.ToArray() : data, MapShape);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) m.Map = null;
            else
                foreach (var p in doc.RootElement.EnumerateObject()) (m.Map ??= [])[p.Name] = GoCast.Plain(p.Value);
        }
        catch (GoError)
        {
            m.Map = [];
            throw;
        }
    }

    static readonly GoShape MapShape = GoShape.Map(GoShape.Any, "types.JSONMap[interface {}]");

    // types.JSONArray[any]: an array of its items.
    static readonly JsClass<GoJsonArray> JsonArrayClass = new JsClass<GoJsonArray>("JSONArray")
        .ArrayOf(a => a.Items ?? (System.Collections.IEnumerable)Array.Empty<object?>());

    /// <summary>Registers the classes before any VM is made.</summary>
    public static void Init()
    {
        DbxHookBinds.Init();
        GC.KeepAlive(RawDbClass);
        GC.KeepAlive(HashExpClass);
        GC.KeepAlive(LikeExpClass);
        GC.KeepAlive(BuilderClass);
        GC.KeepAlive(SelectQueryClass);
        GC.KeepAlive(ModelQueryClass);
        GC.KeepAlive(QueryBuilderClass);
        GC.KeepAlive(QueryClass);
        GC.KeepAlive(ResultClass);
        GC.KeepAlive(RowsClass);
        GC.KeepAlive(SliceClass);
        GC.KeepAlive(PtrClass);
        GC.KeepAlive(JsonMapClass);
        GC.KeepAlive(JsonArrayClass);
        DynamicModelClass.Decorate = DefineFields;
    }

    // ---- the globals ------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>$dbx</c>, <c>DynamicModel</c>, <c>arrayOf</c> and the null helpers (PocketBase's dbxBinds and the scan
    /// helpers of its baseBinds), in every VM.
    /// </summary>
    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        var dbx = vm.NewObject();
        try
        {
            void Fn(string name, int length, Func<JsCall, DbxExpr> make) =>
                vm.Set(dbx, name, vm.NewFunction(name, length, (v, th, args) => v.ToJs(make(new JsCall(v, th, args)))));

            Fn("exp", 2, c => new DbxExp(c.String(0), Map(c, 1)));
            Fn("hashExp", 1, c => new DbxHashExp(Map(c, 0) ?? Params()));
            Fn("not", 1, c => new DbxNotExp(Expr(c, 0)));
            Fn("and", 1, c => new DbxAndOrExp(Exprs(c, 0), "AND"));
            Fn("or", 1, c => new DbxAndOrExp(Exprs(c, 0), "OR"));
            Fn("in", 2, c => new DbxInExp(c.String(0), Values(c, 1), not: false));
            Fn("notIn", 2, c => new DbxInExp(c.String(0), Values(c, 1), not: true));
            Fn("like", 2, c => new DbxLikeExp(c.String(0), c.Strings(1), "LIKE", or: false));
            Fn("notLike", 2, c => new DbxLikeExp(c.String(0), c.Strings(1), "NOT LIKE", or: false));
            Fn("orLike", 2, c => new DbxLikeExp(c.String(0), c.Strings(1), "LIKE", or: true));
            Fn("orNotLike", 2, c => new DbxLikeExp(c.String(0), c.Strings(1), "NOT LIKE", or: true));
            Fn("exists", 1, c => new DbxExistsExp(Expr(c, 0), not: false));
            Fn("notExists", 1, c => new DbxExistsExp(Expr(c, 0), not: true));
            Fn("between", 3, c => new DbxBetweenExp(c.String(0), Value(c, 1), Value(c, 2), not: false));
            Fn("notBetween", 3, c => new DbxBetweenExp(c.String(0), Value(c, 1), Value(c, 2), not: true));
        }
        catch
        {
            vm.Free(dbx);
            throw;
        }
        rt.SetGlobal("$dbx", dbx);

        CoreBinds.Constructor(rt, "DynamicModel", 1, DynamicModelClass, (v, args) => NewDynamicModel(v, JsVm.Arg(args, 0)));

        // arrayOf(model): a pointer to a nil slice of the model's type (reflect.SliceOf(reflect.TypeOf(model))).
        rt.SetFunction("arrayOf", 1, (v, _, args) =>
        {
            var model = Norm(JsConvert.ExportMarkingFunctions(v, JsVm.Arg(args, 0)));
            var elem = GoTypes.TypeOf(model) ?? throw new GoPanicException(NilPanic);
            return v.ToJs(new GoSlice(elem));
        });

        // the null helpers: pointers to a zero value (a JSON array or object is a nil one, written [] and {})
        rt.SetFunction("nullString", 0, (v, _, _) => v.ToJs(new GoPtr(DbxType.String, "")));
        rt.SetFunction("nullInt", 0, (v, _, _) => v.ToJs(new GoPtr(DbxType.Int64, 0L)));
        rt.SetFunction("nullFloat", 0, (v, _, _) => v.ToJs(new GoPtr(DbxType.Float64, 0d)));
        rt.SetFunction("nullBool", 0, (v, _, _) => v.ToJs(new GoPtr(DbxType.Bool, false)));
        rt.SetFunction("nullArray", 0, (v, _, _) => v.ToJs(new GoPtr(DbxType.JsonArray, new GoJsonArray(null))));
        rt.SetFunction("nullObject", 0, (v, _, _) => v.ToJs(new GoPtr(DbxType.JsonMap, new GoJsonMap(null))));
    }

    // ---- the app's builders -----------------------------------------------------------------------------------------

    /// <summary>A builder on the data (<paramref name="aux"/> false) or auxiliary database.</summary>
    public static DbxDb Builder(SmrutiApp app, DbxRoute route, bool aux) =>
        aux ? new DbxDb(app.State.Aux, route, data: false, app.CustomContext) : new DbxDb(app.State.Data, route, data: true, app.CustomContext);

    /// <summary>
    /// PocketBase's RecordQuery: <c>SELECT `name`.* FROM `name`</c> on the concurrent builder, with execLockRetry and the
    /// hooks that read rows into records of the collection. An unknown collection gives a query on a made-up table
    /// whose context is already canceled, so running it fails.
    /// </summary>
    public static DbxSelect RecordQuery(SmrutiApp app, object? collectionOrName)
    {
        var collection = collectionOrName switch
        {
            Collection c => ModelBinds.Prepared(c),
            string name => app.FindCollectionByNameOrId(name),
            _ => null,
        };
        var table = collection is { Name.Length: > 0 } ? collection.Name : "@@__invalidCollectionModelOrIdentifier";
        var q = Builder(app, DbxRoute.Concurrent, aux: false).Select([DbxQuote.SimpleColumnName(table) + ".*"]).From([table]);
        q.Canceled = collection is null;
        q.BuildHook = built =>
        {
            built.LockRetry = true;
            built.RecordsOf = collection;
        };
        return q;
    }

    /// <summary>PocketBase's ModelQuery and AuxModelQuery: <c>SELECT {{table}}.* FROM `table`</c> with execLockRetry.</summary>
    public static DbxSelect ModelQuery(SmrutiApp app, string table, bool aux)
    {
        var q = Builder(app, DbxRoute.Concurrent, aux).Select(["{{" + table + "}}.*"]).From([table]);
        q.BuildHook = built => built.LockRetry = true;
        return q;
    }

    /// <summary>A model's table (core.Model's TableName): a record's collection, the collections table.</summary>
    public static string TableOf(object? model) => model switch
    {
        Rec r => r.Collection.Name,
        Collection => "_collections",
        LogEntry => LogEntry.LogsTable,
        IJsProxy { Target: Rec r } => r.Collection.Name,
        _ => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(model, deref: false) + " to core.Model"),
    };

    // ---- arguments --------------------------------------------------------------------------------------------------

    const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    static Dictionary<string, object?> Params() => new(StringComparer.Ordinal);

    // A Params or map argument (an object's own properties), with goja's numbers.
    static Dictionary<string, object?>? Map(JsCall c, int index) => Norm(c.AnyMarkingFunctions(index)) switch
    {
        Dictionary<string, object?> d => new Dictionary<string, object?>(d, StringComparer.Ordinal),
        DbxHashExp h => new Dictionary<string, object?>(h.Map, StringComparer.Ordinal),
        _ => null,
    };

    // createTable's columns: map[string]string.
    static Dictionary<string, string> TextMap(JsCall c, int index)
    {
        var r = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Map(c, index) is { } map)
            foreach (var (k, v) in map) r[k] = v as string ?? GoCast.ToString(v);
        return r;
    }

    static object? Value(JsCall c, int index) => Norm(c.AnyMarkingFunctions(index));

    static object?[] Values(JsCall c, int start)
    {
        if (start >= c.Count) return [];
        var r = new object?[c.Count - start];
        for (var i = start; i < c.Count; i++) r[i - start] = Value(c, i);
        return r;
    }

    // A dbx.Expression argument: nullish is nil, an expression itself, anything else goja's conversion error.
    internal static DbxExpr? Expr(JsCall c, int index)
    {
        var v = c[index];
        if (v.IsNullish) return null;
        if (c.Vm.GetHost(v) is DbxExpr e) return e;
        throw Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, v) + " to dbx.Expression");
    }

    // goja's error for a parameter it can't convert (counted from 0).
    static JsErrorException Param(int index, string message) =>
        new(JsErrorKind.TypeError, "could not convert function call parameter " + index + ": " + message);

    // A *dbx.Query as goja converts it: nullish is nil, a query itself, any other object a new empty Query (none of
    // its exported fields is found on the object), anything else an error.
    static DbxQuery? QueryFrom(JsVm vm, JSValue v, DbxDb owner, Func<string, Exception> fail)
    {
        if (v.IsNullish) return null;
        if (vm.GetHost(v) is DbxQuery q) return q;
        if (v.IsObject) return new DbxQuery(owner, concurrent: false, "");
        throw fail("could not convert " + SecurityBinds.GoString(vm, v) + " to dbx.Query");
    }

    static DbxQuery? QueryArg(JsCall c, int index, DbxDb owner) => QueryFrom(c.Vm, c[index], owner, m => Param(index, m));

    // An array, array-like or iterable argument as goja exports it to a slice, each element in turn; any other object
    // is "not an array or iterable" and any other value can't be converted.
    static void ForEachElement(JsVm vm, JSValue v, int index, string type, Action<JSValue, int> each)
    {
        if (!v.IsObject) throw Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to " + type);
        var array = v;
        var owned = false;
        if (!vm.IsArray(v))
        {
            var helper = vm.Eval(SecurityBinds.IterableHelper);
            try
            {
                array = vm.Call(helper, JSValue.Undefined, v);
            }
            finally
            {
                vm.Free(helper);
            }
            owned = true;
            if (array.IsNull) throw Param(index, "cannot convert " + SecurityBinds.GoString(vm, v) + " to " + type + ": not an array or iterable");
        }
        try
        {
            var n = vm.Length(array);
            for (uint i = 0; i < n; i++)
            {
                var item = vm.GetIndex(array, i);
                try
                {
                    each(item, (int)i);
                }
                finally
                {
                    vm.Free(item);
                }
            }
        }
        finally
        {
            if (owned) vm.Free(array);
        }
    }

    static string ElementError(JsVm vm, JSValue item, string type, int i) =>
        "could not convert array element " + SecurityBinds.GoString(vm, item) + " to " + type + " at " + i + ": ";

    // A []string parameter: nil when nullish, else String() of each element (a nullish one "").
    internal static string[] StringSlice(JsCall c, int index)
    {
        var vm = c.Vm;
        if (c[index].IsNullish) return [];
        var items = new List<string>();
        ForEachElement(vm, c[index], index, "[]string", (item, _) => items.Add(item.IsNullish ? "" : SecurityBinds.GoString(vm, item)));
        return [.. items];
    }

    // A string field of a struct read from an object: its property, nullish as "".
    static string StringProp(JsVm vm, JSValue obj, string name)
    {
        var v = vm.Get(obj, name);
        try
        {
            return v.IsNullish ? "" : SecurityBinds.GoString(vm, v);
        }
        finally
        {
            vm.Free(v);
        }
    }

    // A []dbx.JoinInfo parameter: each element an object whose join, table and on properties fill the struct.
    static List<DbxJoin> Joins(JsCall c, int index)
    {
        var vm = c.Vm;
        var list = new List<DbxJoin>();
        if (c[index].IsNullish) return list;
        const string Type = "[]dbx.JoinInfo";
        ForEachElement(vm, c[index], index, Type, (item, i) =>
        {
            if (item.IsNullish)
            {
                list.Add(new DbxJoin("", "", null));
                return;
            }
            if (!item.IsObject) throw Param(index, ElementError(vm, item, Type, i) + "could not convert " + SecurityBinds.GoString(vm, item) + " to dbx.JoinInfo");
            var join = StringProp(vm, item, "join");
            var table = StringProp(vm, item, "table");
            var on = vm.Get(item, "on");
            try
            {
                DbxExpr? expr = null;
                if (!on.IsNullish)
                {
                    var text = SecurityBinds.GoString(vm, on);
                    expr = vm.GetHost(on) as DbxExpr ?? throw Param(index, ElementError(vm, item, Type, i)
                        + "could not convert struct value " + text + " to dbx.Expression for field On: could not convert " + text + " to dbx.Expression");
                }
                list.Add(new DbxJoin(join, table, expr));
            }
            finally
            {
                vm.Free(on);
            }
        });
        return list;
    }

    // A []dbx.UnionInfo parameter: each element an object whose all and query properties fill the struct.
    static List<DbxUnion> Unions(JsCall c, int index, DbxDb owner)
    {
        var vm = c.Vm;
        var list = new List<DbxUnion>();
        if (c[index].IsNullish) return list;
        const string Type = "[]dbx.UnionInfo";
        ForEachElement(vm, c[index], index, Type, (item, i) =>
        {
            if (item.IsNullish)
            {
                list.Add(new DbxUnion(false, null));
                return;
            }
            if (!item.IsObject) throw Param(index, ElementError(vm, item, Type, i) + "could not convert " + SecurityBinds.GoString(vm, item) + " to dbx.UnionInfo");
            var all = vm.Get(item, "all");
            var query = vm.Get(item, "query");
            try
            {
                var q = QueryFrom(vm, query, owner, m => Param(index, ElementError(vm, item, Type, i)
                    + "could not convert struct value " + SecurityBinds.GoString(vm, query) + " to *dbx.Query for field Query: " + m));
                list.Add(new DbxUnion(vm.ToBoolean(all), q));
            }
            finally
            {
                vm.Free(all);
                vm.Free(query);
            }
        });
        return list;
    }

    // A dbx.Params parameter: goja hands Go a copy of the object (what the builder writes never reaches the script);
    // nullish is a nil map, which panics once written to.
    static (Dictionary<string, object?> Map, bool Nil) ParamsArg(JsCall c, int index)
    {
        var v = c[index];
        if (v.IsNullish) return (Params(), true);
        if (!v.IsObject) throw Param(index, "could not convert " + SecurityBinds.GoString(c.Vm, v) + " to dbx.Params");
        return (Map(c, index) ?? Params(), false);
    }

    static JSValue Built(JsCall c, string sql, Dictionary<string, object?> p, bool nil) =>
        nil && p.Count > 0 ? throw new GoPanicException("assignment to entry in nil map") : c.Vm.NewString(sql);

    // A model for model() and select().model(), as goja exports it (an ExternalAuth stands for its record). Values of
    // the types SmrutiBase models are checked as dbx checks them; any other host object is a PocketBase struct
    // (settings, a mail message) whose fields dbx would read, which SmrutiBase doesn't describe yet.
    static object? ModelArg(JsCall c, int index, string method)
    {
        var v = c.AnyMarkingFunctions(index);
        if (v is IJsProxy p) v = p.Target;
        return v switch
        {
            null or string or long or double or bool or byte[] or DateTime or GoTime or GoInstant or GoJsonMap or GoJsonArray
                or GoJsonRaw or List<object?> or Dictionary<string, object?> or DbxExpr or DbxStruct or Rec or Collection
                or GoSlice or GoPtr or JsFunctionMarker or GoFuncValue => v,
            _ => throw new NotSupportedYetException(method + " of a " + v.GetType().Name),
        };
    }

    internal static DbxExpr?[] Exprs(JsCall c, int start)
    {
        if (start >= c.Count) return [];
        var r = new DbxExpr?[c.Count - start];
        for (var i = start; i < c.Count; i++) r[i - start] = Expr(c, i);
        return r;
    }

    static DbxQuery QueryArg(JsCall c, int index) =>
        c.Host<DbxQuery>(index) ?? throw new JsErrorException(JsErrorKind.TypeError, "could not convert the argument to *dbx.Query");

    // Scan targets as goja exports them (an arrayOf array is its slice, a DynamicModel its struct).
    static object?[] Targets(JsCall c, int start)
    {
        if (start >= c.Count) return [];
        var r = new object?[c.Count - start];
        for (var i = start; i < c.Count; i++) r[i - start] = c.Any(i);
        return r;
    }

    // A builder method returns the query it was called on.
    static JSValue Same<T>(JsCall c, T _) => c.Vm.Dup(c.This);

    // one(): a Record target found by recordQuery's hook takes the found record (Go's *v = *record).
    static JSValue One(JsCall c, Func<object?, object?> one)
    {
        if (one(c.Any(0)) is Rec found) Replace(c, 0, found);
        return JSValue.Undefined;
    }

    static void Replace(JsCall c, int index, Rec found)
    {
        if (c.Vm.GetHost(c[index]) is Rec) c.Vm.SetHost(c[index], found);
    }

    // all() and column(): the slice the array stands for is filled, then the array shows it (also after an error,
    // as Go's slice keeps what was appended).
    internal static JSValue Fill(JsCall c, Action<object?> fill)
    {
        var target = c.Any(0);
        try
        {
            fill(target);
        }
        finally
        {
            if (target is GoSlice slice && c.Vm.IsArray(c[0])) JsRuntime.Of(c.Vm).FillArray(c[0], slice.Items);
        }
        return JSValue.Undefined;
    }

    /// <summary>
    /// goja's export as Go sees it: a whole number is an int64 (JavaScript keeps them as doubles past int32), and a
    /// function is a Go func; in lists and maps too.
    /// </summary>
    internal static object? Norm(object? value)
    {
        switch (value)
        {
            case double d:
                return Whole(d);
            case JsFunctionMarker:
                return GoFuncValue.Instance;
            case List<object?> or Dictionary<string, object?>:
                break;
            default:
                return value;
        }
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { value };
        var open = new Stack<object>();
        open.Push(value);
        while (open.Count > 0)
        {
            switch (open.Pop())
            {
                case List<object?> list:
                    for (var i = 0; i < list.Count; i++) list[i] = Step(list[i]);
                    break;
                case Dictionary<string, object?> map:
                    foreach (var key in map.Keys.ToList()) map[key] = Step(map[key]);
                    break;
            }
        }
        return value;

        object? Step(object? v)
        {
            if (v is List<object?> or Dictionary<string, object?> && seen.Add(v)) open.Push(v);
            return v switch
            {
                double d => Whole(d),
                JsFunctionMarker => GoFuncValue.Instance,
                _ => v,
            };
        }
    }

    static object Whole(double d) =>
        d == Math.Floor(d) && !double.IsInfinity(d) && !(d == 0 && double.IsNegative(d)) && d >= -9.2233720368547758E18 && d < 9.2233720368547758E18
            ? (long)d
            : d;

    // ---- DynamicModel -----------------------------------------------------------------------------------------------

    // PocketBase's newDynamicModel: a struct of the shape's keys in sorted order, each field named UcFirst(key) with
    // the key as its db, json and form tag, and the shape's value as its default (a map or slice through JSON as
    // types.JSONMap or types.JSONArray, a pointer nil). reflect.StructOf panics for a name Go can't export.
    static DbxStruct NewDynamicModel(JsVm vm, JSValue shapeValue)
    {
        if (Norm(JsConvert.ExportMarkingFunctions(vm, shapeValue)) is not Dictionary<string, object?> { Count: > 0 } shape)
            throw new GoPanicException("[DynamicModel] missing shape data");
        var keys = shape.Keys.ToList();
        keys.Sort(StringComparer.Ordinal);
        var fields = new DbxField[keys.Count];
        var goNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var value = shape[key] ?? throw new GoPanicException("reflect: call of reflect.Value.Type on zero Value");
            var goName = UcFirst(key);
            if (!IsExportedName(goName))
                throw new GoPanicException("reflect.StructOf: field \"" + goName + "\" is unexported but missing PkgPath");
            if (!goNames.Add(goName)) throw new GoPanicException("reflect.StructOf: duplicate field " + goName);
            var (type, def) = value switch
            {
                Dictionary<string, object?> map => (DbxType.JsonMap, (object?)new GoJsonMap(Reparse(map, isMap: true) as Dictionary<string, object?>)),
                List<object?> list => (DbxType.JsonArray, new GoJsonArray(Reparse(list, isMap: false) as List<object?>)),
                GoPtr or DbxStruct or Rec or Collection or GoSlice => (GoTypes.TypeOf(value)!, null),
                _ => (GoTypes.TypeOf(value)!, value),
            };
            fields[i] = new DbxField(key, goName, JsName(goName), type, def);
        }
        var s = new DbxShape(fields);
        var values = new object?[fields.Length];
        for (var i = 0; i < fields.Length; i++) values[i] = fields[i].Default;
        return new DbxStruct(s, values);
    }

    // json.Marshal, then types.JSONMap/JSONArray's Scan of the bytes (numbers become float64).
    static object? Reparse(object value, bool isMap)
    {
        if (GoJsonWriter.TryMarshal(value) is not { } json) return null;
        object? target = null;
        GoJsonText.Unmarshal(Encoding.UTF8.GetBytes(json), isMap, isMap ? DbxType.JsonMap.Name : DbxType.JsonArray.Name, ref target);
        return target;
    }

    // PocketBase's inflector.UcFirst.
    static string UcFirst(string s)
    {
        if (s.Length == 0) return s;
        var first = Rune.GetRuneAt(s, 0);
        return Rune.ToUpperInvariant(first) + s[first.Utf16SequenceLength..];
    }

    // reflect.StructOf's checks: a valid Go identifier whose first letter is upper case (exported).
    static bool IsExportedName(string name)
    {
        var first = true;
        foreach (var r in name.EnumerateRunes())
        {
            if (first)
            {
                if (!Rune.IsUpper(r)) return false;
                first = false;
            }
            else if (!(Rune.IsLetter(r) || Rune.IsDigit(r) || r.Value == '_')) return false;
        }
        return !first;
    }

    /// <summary>PocketBase's FieldMapper (convertGoToJSName): a Go name as JavaScript sees it.</summary>
    internal static string JsName(string name)
    {
        if (name == "OAuth2") return "oauth2";
        var run = 0;
        var runBytes = 0;
        foreach (var r in name.EnumerateRunes())
        {
            if (r.Value != '_' && !Rune.IsUpper(r) && !Rune.IsDigit(r)) break;
            run++;
            runBytes += r.Utf16SequenceLength;
        }
        if (runBytes == name.Length) return name.ToLowerInvariant();
        if (run > 1)
        {
            var lastStart = runBytes - Rune.GetRuneAt(name, PrevRuneStart(name, runBytes)).Utf16SequenceLength;
            return name[..lastStart].ToLowerInvariant() + name[lastStart..];
        }
        if (run == 1) return name[..runBytes].ToLowerInvariant() + name[runBytes..];
        return name;
    }

    static int PrevRuneStart(string s, int end) => end >= 2 && char.IsLowSurrogate(s[end - 1]) ? end - 2 : end - 1;

    // A DynamicModel object's fields: own enumerable accessors under goja's names, in the struct's order, sharing one
    // getter and setter per key in each VM; the object can't get other properties (goja's struct objects).
    static void DefineFields(JsRuntime rt, JSValue obj, object value)
    {
        var s = (DbxStruct)value;
        var vm = rt.Vm;
        var accessors = rt.Item("dbx.fields", () => new FieldAccessors(vm));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in s.Shape.Fields)
        {
            if (!names.Add(f.JsName)) continue;
            var (get, set) = accessors.For(f.Key);
            vm.DefineAccessor(obj, f.JsName, get, set, enumerable: true);
        }
        vm.PreventExtensions(obj);
    }

    sealed class FieldAccessors(JsVm vm) : IDisposable
    {
        readonly Dictionary<string, (JSValue Get, JSValue Set)> _byKey = new(StringComparer.Ordinal);

        public (JSValue Get, JSValue Set) For(string key)
        {
            if (_byKey.TryGetValue(key, out var pair)) return pair;
            var get = vm.NewFunction("get", 0, (v, th, _) =>
                v.GetHost(th) is DbxStruct s && s.Shape.ByKey.TryGetValue(key, out var i) ? v.ToJs(s.Values[i]) : JSValue.Undefined);
            JSValue set;
            try
            {
                set = vm.NewFunction("set", 1, (v, th, args) =>
                {
                    if (v.GetHost(th) is DbxStruct s && s.Shape.ByKey.TryGetValue(key, out var i))
                        s.Values[i] = FieldValue(v, s.Shape.Fields[i].Type, JsVm.Arg(args, 0));
                    return JSValue.Undefined;
                });
            }
            catch
            {
                vm.Free(get);
                throw;
            }
            _byKey[key] = (get, set);
            return (get, set);
        }

        public void Dispose()
        {
            foreach (var (get, set) in _byKey.Values)
            {
                vm.Free(get);
                vm.Free(set);
            }
            _byKey.Clear();
        }
    }

    // goja's conversion of an assigned value to the field's Go type.
    static object? FieldValue(JsVm vm, DbxType t, JSValue v)
    {
        switch (t.Kind)
        {
            case GoKind.String:
                return vm.ToNetString(v);
            case GoKind.Int64:
            {
                var d = vm.ToNumber(v);
                if (double.IsNaN(d)) return 0L;
                if (d >= 9.2233720368547758E18) return long.MaxValue;
                if (d <= -9.2233720368547758E18) return long.MinValue;
                return (long)d;
            }
            case GoKind.Float64:
                return vm.ToNumber(v);
            case GoKind.Bool:
                return vm.ToBoolean(v);
            case GoKind.Ptr:
                if (v.IsNullish) return null;
                if (vm.GetHost(v) is GoPtr p && p.Elem.Name == t.Elem!.Name) return p;
                return new GoPtr(t.Elem!, FieldValue(vm, t.Elem!, v));
            case GoKind.JsonMap:
                return Norm(JsConvert.ExportMarkingFunctions(vm, v)) switch
                {
                    null => new GoJsonMap(null),
                    GoJsonMap m => m,
                    Dictionary<string, object?> d => new GoJsonMap(d),
                    var other => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(other, deref: false) + " to " + t.Name),
                };
            case GoKind.JsonArray:
                return Norm(JsConvert.ExportMarkingFunctions(vm, v)) switch
                {
                    null => new GoJsonArray(null),
                    GoJsonArray a => a,
                    List<object?> l => new GoJsonArray(l),
                    var other => throw new JsErrorException(JsErrorKind.TypeError, "could not convert " + GoTypes.NameOf(other, deref: false) + " to " + t.Name),
                };
            default:
                return Norm(JsConvert.ExportMarkingFunctions(vm, v));
        }
    }
}
