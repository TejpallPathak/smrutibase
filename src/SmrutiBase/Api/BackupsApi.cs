using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace SmrutiBase;

/// <summary>/api/backups (superusers only) and /api/files/token, with PocketBase's responses and errors.</summary>
internal static class BackupsApi
{
    private const string Invalid = "An error occurred while validating the submitted data.";

    internal static void Map(RouterGroup api, AppState s)
    {
        var g = api.Group("/backups");
        g.Get("", e => List(e.HttpContext, s)).Bind(Apis.RequireSuperuserAuth());
        g.Post("", e => Create(e.HttpContext, s)).Bind(Apis.RequireSuperuserAuth());
        // Backups can be larger than the normal 32 MB request limit.
        g.Post("/upload", e => Upload(e.HttpContext, s)).Bind(Apis.BodyLimit(0), Apis.RequireSuperuserAuth());
        // Downloads authenticate with a file token in the query string, like PocketBase (links can't carry headers).
        g.Get("/{key}", e => Download(e.HttpContext, s, e.PathValue("key")));
        g.Delete("/{key}", e => Delete(e.HttpContext, s, e.PathValue("key"))).Bind(Apis.RequireSuperuserAuth());
        g.Post("/{key}/restore", e => Restore(e.HttpContext, s, e.PathValue("key"))).Bind(Apis.RequireSuperuserAuth());
    }

    /// <summary>
    /// POST /api/files/token (PocketBase's fileApi.fileToken): a short-lived token for protected files and backup
    /// downloads, through OnFileTokenRequest.
    /// </summary>
    internal static Task FileToken(RequestEvent e, AppState s)
    {
        // an extra check in case the handler is called in a different context
        var auth = e.Auth ?? throw new ApiException(401, "Missing auth context.");
        var ctx = e.HttpContext;
        return s.App.FileTokenRequestHook.Trigger(new FileTokenRequestEvent(e, auth, Jwt.CreateFile(auth.Collection, auth)), te =>
            RecordsApi.WriteAfterSuccessTx(true, s, () => Respond.Json(ctx, 200, w =>
            {
                w.WriteStartObject();
                w.WriteString("token", te.Token);
                w.WriteEndObject();
            })));
    }

    private static async Task List(HttpContext ctx, AppState s)
    {
        Req.RequireSuperuser(ctx);
        var items = await s.Backups.ListAsync();
        await Respond.Json(ctx, 200, w =>
        {
            w.WriteStartArray();
            foreach (var f in items)
            {
                w.WriteStartObject();
                w.WriteString("key", f.Key);
                w.WriteString("modified", Ids.Format(f.Modified));
                w.WriteNumber("size", f.Size);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    private static readonly GoShape CreateForm = GoShape.Struct("apis.backupCreateForm", ("name", GoShape.String));

    private static async Task Create(HttpContext ctx, AppState s)
    {
        Req.RequireSuperuser(ctx);
        if (s.Backups.IsActive) throw ApiException.BadRequest(BackupService.BusyCreate);
        // PocketBase's backupCreateForm: any body it can't bind (also an unsupported type) is the load error.
        string name;
        using (var payload = await RecordsApi.BindFormAsync(ctx, CreateForm, wrapApiErrors: true)) name = payload.String("name");
        if (name.Length > 0)
        {
            FieldError? error = Validators.RuneLength(name) > 150
                ? new("validation_length_out_of_range", "The length must be between 1 and 150.", [new("max", 150), new("min", 1)])
                : !BackupService.NameRule().IsMatch(name) ? ("validation_match_invalid", "Must be in a valid format.")
                : await s.Backups.ExistsAsync(name) ? ("validation_backup_name_exists", "The backup file name is invalid or already exists.")
                : null;
            if (error is not null) throw new ApiException(400, Invalid, new Dictionary<string, FieldError> { ["name"] = error });
        }
        // An empty name gets a generated one in the backup's last step (after OnBackupCreate), as in PocketBase. Any
        // error is PocketBase's BadRequestError("Failed to create backup.", err): the request log keeps err's text.
        try { await s.Backups.CreateAsync(name); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ApiException(400, "Failed to create backup.") { Details = ex.Message };
        }
        RequestEvent.WriteStatus(ctx, 204);
    }

    private static async Task Upload(HttpContext ctx, AppState s)
    {
        Req.RequireSuperuser(ctx);
        var required = new ApiException(400, Invalid, new Dictionary<string, FieldError> { ["file"] = ("validation_required", "Cannot be blank.") });
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw required;
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrEmpty(boundary)) throw required;
        var reader = new MultipartReader(boundary, ctx.Request.Body);
        while (await reader.ReadNextSectionAsync(ctx.RequestAborted) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd) || cd.Name.Value?.Trim('"') != "file") continue;
            // Go's Part.FileName: the filename parameter through filepath.Base
            var rawName = HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue ? cd.FileNameStar : cd.FileName).Value ?? "";
            var fileName = rawName.Length == 0 ? "" : GoFilepath.Base(rawName);
            if (fileName.Length == 0) continue;
            GoQuotedPrintable.Decode(section);
            await s.Backups.SaveUploadAsync(section.Body, fileName, ctx.RequestAborted);
            RequestEvent.WriteStatus(ctx, 204);
            return;
        }
        throw required;
    }

    private static async Task Download(HttpContext ctx, AppState s, string key)
    {
        var token = Req.First(ctx.Request.Query["token"]);
        if (token.Length == 0 || Jwt.LoadFile(s, token) is not { IsSuperuser: true } || !s.Settings.SuperuserIpAllowed(ctx))
            throw new ApiException(403, "Insufficient permissions to access the resource.");
        await s.Backups.ServeAsync(ctx, key);
    }

    private static async Task Delete(HttpContext ctx, AppState s, string key)
    {
        Req.RequireSuperuser(ctx);
        await s.Backups.DeleteAsync(key);
        RequestEvent.WriteStatus(ctx, 204);
    }

    private static async Task Restore(HttpContext ctx, AppState s, string key)
    {
        Req.RequireSuperuser(ctx);
        try { await s.Backups.RestoreAsync(key); }
        catch (Exception ex) when (ex is not (ApiException or OperationCanceledException))
        {
            s.Logs.AddApp(8, "Failed to restore backup", ("key", key), ("error", ex.Message));
            throw ApiException.BadRequest("Failed to restore backup.");
        }
        RequestEvent.WriteStatus(ctx, 204);
    }
}
