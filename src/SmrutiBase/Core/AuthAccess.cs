using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// PocketBase's access checks around auth records: CanAccessRecord (used for an auth collection's authRule),
/// hasAuthManageAccess (the manageRule, which lets a client change another record's email, verified flag or password
/// without the old one) and the manager part of autoResolveRecordsFlags (managed records show their email).
/// </summary>
internal static class AuthAccess
{
    /// <summary>
    /// app.CanAccessRecord: a superuser always passes, a null rule lets only superusers through, an empty rule lets
    /// everyone through, and otherwise the stored record must match the rule. A rule that can't be built fails.
    /// </summary>
    public static bool CanAccessRecord(AppState s, Rec rec, RequestInfo info, string? rule)
    {
        if (info.Superuser) return true;
        if (rule is null) return false;
        if (rule.Length == 0) return true;
        try { return s.Records.CanAccess(rec, rule, info, s.Collections); }
        catch (Exception ex) when (ex is FilterException or StoredValueException or SqliteException) { return false; }
    }

    /// <summary>hasAuthManageAccess for a stored record (update): a signed-in client whose request matches the manageRule.</summary>
    public static bool HasManageAccess(AppState s, Rec stored, RequestInfo info)
    {
        var c = stored.Collection;
        if (!c.IsAuth || string.IsNullOrEmpty(c.Auth.ManageRule) || info.Auth is null) return false;
        try { return s.Records.CanAccess(stored, c.Auth.ManageRule, info, s.Collections); }
        catch (Exception ex) when (ex is FilterException or StoredValueException or SqliteException) { return false; }
    }

    /// <summary>hasAuthManageAccess for a record being created: checked against the unsaved record with "verified" unset.</summary>
    public static bool HasManageAccessNew(AppState s, Rec unsaved, RequestInfo info)
    {
        var c = unsaved.Collection;
        if (!c.IsAuth || string.IsNullOrEmpty(c.Auth.ManageRule) || info.Auth is null) return false;
        try { return s.Records.MatchesRule(unsaved, c.Auth.ManageRule, info, s.Collections); }
        catch (Exception ex) when (ex is FilterException or StoredValueException or SqliteException) { return false; }
    }

    /// <summary>
    /// autoResolveRecordsFlags' manager step: the records (all of one auth collection) that match its manageRule for
    /// this request show their email whatever their emailVisibility. One query for the whole list. (The owner's own
    /// record and superusers are handled when the JSON is written.)
    /// </summary>
    public static void ResolveEmailVisibility(AppState s, RequestInfo info, IReadOnlyList<Rec> recs)
    {
        if (recs.Count == 0) return;
        var c = recs[0].Collection;
        if (!c.IsAuth || info.Superuser || string.IsNullOrEmpty(c.Auth.ManageRule)) return;
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(c.Name, "id") + " IN (" + string.Join(", ", recs.Select(r => q.P.Add(r.Id))) + ")");
        HashSet<string> managed;
        try
        {
            var resolver = new RecordResolver(s.Collections, c, info, allowHidden: true, q.P);
            q.Wheres.Add(FilterBuilder.BuildExpr(c.Auth.ManageRule, resolver));
            resolver.UpdateQuery(q);
            managed = s.Records.QueryIds(c, q);
        }
        catch (Exception ex) when (ex is FilterException or StoredValueException or SqliteException)
        {
            return;
        }
        foreach (var r in recs)
            if (managed.Contains(r.Id)) r.ShowEmail = true;
    }
}
