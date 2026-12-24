namespace SmrutiBase;

/// <summary>
/// /api/crons (superusers only), PocketBase's cron API: <c>GET /api/crons</c> lists the app's cron jobs, and
/// <c>POST /api/crons/{id}</c> runs one at once, in the background.
/// </summary>
internal static class CronsApi
{
    internal static void Map(RouterGroup api, AppState s)
    {
        var g = api.Group("/crons").Bind(Apis.RequireSuperuserAuth());
        g.Get("", e => List(e, s));
        g.Post("/{id}", e => Run(e, s));
    }

    /// <summary>
    /// PocketBase's cronsList: the jobs sorted with Go's stable sort and PocketBase's comparator, which puts the system
    /// jobs ("__pb...") after the app's own (in the order they were added) and sorts the app's own by id.
    /// </summary>
    private static Task List(RequestEvent e, AppState s)
    {
        var jobs = s.App.Cron().Jobs();
        Go.SortStableFunc(jobs, (a, b) =>
        {
            if (a.Id.StartsWith("__pb", StringComparison.Ordinal)) return 1;
            if (b.Id.StartsWith("__pb", StringComparison.Ordinal)) return -1;
            return Go.CompareStrings(a.Id, b.Id);
        });
        return Respond.Json(e.HttpContext, 200, w =>
        {
            w.WriteStartArray();
            foreach (var j in jobs)
            {
                w.WriteStartObject();
                w.WriteString("id", j.Id);
                w.WriteString("expression", j.Expression);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    /// <summary>PocketBase's cronRun: 404 for an unknown id, otherwise the job starts in the background and the answer is 204.</summary>
    private static Task Run(RequestEvent e, AppState s)
    {
        var id = e.PathValue("id");
        var job = s.App.Cron().Jobs().Find(j => j.Id == id) ?? throw ApiException.NotFound("Missing or invalid cron job.");
        Routine.FireAndForget(job.RunAsync);
        return e.NoContent(204);
    }
}
