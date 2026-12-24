namespace SmrutiBase;

// PocketBase's shallow copies of the app (core/base.go, core/db_tx.go): the transaction's app (createTxApp), which an
// event inside a transaction carries and runInTransaction hands to its function, UnsafeWithoutHooks and WithContext. A
// copy shares everything with the app but what it changes. The database scope itself is ambient (Db.TransactionAsync), so
// a copy only knows which transaction it belongs to.
public sealed partial class SmrutiApp
{
    private Db.TxScope? _tx;
    private SmrutiApp? _txParent;
    private GoContext? _context;

    // UnsafeWithoutHooks: the same app with hooks of its own, all empty (the field initializers make them).
    private SmrutiApp(SmrutiApp source)
    {
        args = source.args;
        rootCmd = source.rootCmd;
        migrationsDir = source.migrationsDir;
        MigrationsTemplateLang = source.MigrationsTemplateLang;
        RootFlagValues = source.RootFlagValues;
        isDev = source.isDev;
        QueryTimeout = source.QueryTimeout;
        DataDir = source.DataDir;
        EncryptionEnv = source.EncryptionEnv;
        StoppingForRestart = source.StoppingForRestart;
        _state = source._state;
        _store = source._store;
        _cron = source._cron;
        _logger = source._logger;
        _tx = source._tx;
        _txParent = source._txParent;
        _context = source._context;
    }

    /// <summary>
    /// PocketBase's UnsafeWithoutHooks: the app with no hook handlers at all, the system ones included, so a save checks
    /// nothing, sets no dates and leaves files alone.
    /// </summary>
    internal SmrutiApp UnsafeWithoutHooks() => new(this);

    /// <summary>
    /// The app of the innermost open transaction of the current flow (PocketBase's createTxApp: a copy whose parent is
    /// this app), or this app outside one or when it already is that app. Made once per transaction.
    /// </summary>
    internal SmrutiApp InTransaction()
    {
        // The app of a transaction that has ended stands for the app it was made from.
        if (_tx is { Ended: true }) return _txParent!.InTransaction();
        if (Db.CurrentTx is not { } scope || ReferenceEquals(scope, _tx)) return this;
        foreach (var (source, view) in scope.Apps)
            if (ReferenceEquals(source, this)) return view;
        var app = (SmrutiApp)MemberwiseClone();
        app._tx = scope;
        app._txParent = this;
        scope.Apps.Add((this, app));
        return app;
    }

    /// <summary>PocketBase's IsTransactional: whether this app is a transaction's.</summary>
    internal bool IsTransactional => _tx is not null;

    /// <summary>
    /// PocketBase's TxInfo().OnComplete: <paramref name="callback"/> runs when this app's transaction ends, with null
    /// after the commit or the error after a rollback.
    /// </summary>
    internal void OnTxComplete(Func<Exception?, Task> callback) => _tx?.OnComplete.Add(callback);

    /// <summary>The app's context (PocketBase's Context()).</summary>
    internal GoContext Context() => _context ?? GoContext.Background;

    /// <summary>PocketBase's WithContext: the app whose queries end with <paramref name="context"/>.</summary>
    internal SmrutiApp WithContext(GoContext context)
    {
        var app = (SmrutiApp)MemberwiseClone();
        app._context = context;
        return app;
    }

    /// <summary>The context given by <see cref="WithContext"/>, or null (the app's own, which has the query timeout).</summary>
    internal GoContext? CustomContext => _context;

    /// <summary>Throws the context's error once it is over, as database/sql does before it runs a statement.</summary>
    internal void CheckContext()
    {
        if (_context?.Err() is { } error) throw new DbxError(error);
    }
}
