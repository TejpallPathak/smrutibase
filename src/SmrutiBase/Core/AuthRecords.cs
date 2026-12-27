using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SmrutiBase;

/// <summary>
/// PocketBase's auth-support system collections and what happens around them, ported from its core/*_model.go and
/// apis/record_helpers.go: _mfas, _otps, _externalAuths and _authOrigins (definitions, the expiry clean-up), MFA
/// sessions (checkMFA), one-time passwords and sign-in origins (authAlert). Their record checks and the clean-ups when
/// an auth record changes or is deleted, or an auth collection is deleted, are hook handlers (SmrutiApp.RecordHooks.cs).
/// </summary>
internal static class AuthRecords
{
    public const string MfasId = "pbc_2279338944", OtpsId = "pbc_1638494021", ExternalAuthsId = "pbc_2281828961", AuthOriginsId = "pbc_4275539003";
    private const string OwnerRule = "@request.auth.id != '' && recordRef = @request.auth.id && collectionRef = @request.auth.collectionId";
    /// <summary>PocketBase keeps at most this many sign-in origins per record.</summary>
    private const int MaxAuthOrigins = 5;

    public static bool IsSystem(Collection c) => c.Id is MfasId or OtpsId or ExternalAuthsId or AuthOriginsId;

    // --- Definitions (PocketBase's init migration) -----------------------------------------------------------------

    /// <summary>The four collections, in PocketBase's creation order, each with the next timestamp.</summary>
    public static List<Collection> Definitions(Func<string> nextTimestamp)
    {
        static Field Text(string name, bool required = true, bool hidden = false) =>
            new() { Id = "text" + Field.Crc32(name), Name = name, Type = "text", System = true, Required = required, Hidden = hidden };
        Collection Make(string id, string name, string? deleteRule, List<Field> fields, List<string> indexes)
        {
            var at = nextTimestamp();
            return new Collection
            {
                Id = id, Name = name, Type = "base", System = true, Created = at, Updated = at,
                ListRule = OwnerRule, ViewRule = OwnerRule, DeleteRule = deleteRule,
                Fields = [Collection.IdField(), .. fields, .. CollectionStore.AutodateFields(system: true)],
                Indexes = indexes,
            };
        }
        return
        [
            Make(MfasId, "_mfas", null, [Text("collectionRef"), Text("recordRef"), Text("method")],
                ["CREATE INDEX `idx_mfas_collectionRef_recordRef` ON `_mfas` (collectionRef,recordRef)"]),
            Make(OtpsId, "_otps", null,
                [
                    Text("collectionRef"), Text("recordRef"),
                    // A low bcrypt cost, as PocketBase's: the code is short-lived.
                    new Field { Id = "password901924565", Name = "password", Type = "password", System = true, Hidden = true, Required = true, Cost = 8 },
                    Text("sentTo", required: false, hidden: true),
                ],
                ["CREATE INDEX `idx_otps_collectionRef_recordRef` ON `_otps` (collectionRef, recordRef)"]),
            Make(ExternalAuthsId, "_externalAuths", OwnerRule, [Text("collectionRef"), Text("recordRef"), Text("provider"), Text("providerId")],
                [
                    "CREATE UNIQUE INDEX `idx_externalAuths_record_provider` ON `_externalAuths` (collectionRef, recordRef, provider)",
                    "CREATE UNIQUE INDEX `idx_externalAuths_collection_provider` ON `_externalAuths` (collectionRef, provider, providerId)",
                ]),
            Make(AuthOriginsId, "_authOrigins", OwnerRule, [Text("collectionRef"), Text("recordRef"), Text("fingerprint")],
                ["CREATE UNIQUE INDEX `idx_authOrigins_unique_pairs` ON `_authOrigins` (collectionRef, recordRef, fingerprint)"]),
        ];
    }

    // --- Clean-ups -----------------------------------------------------------------------------------------------

    /// <summary>
    /// PocketBase's DeleteExpiredMFAs (the hourly __pbMFACleanup__ job): for every auth collection, the MFA sessions
    /// older than its mfa.duration, also when MFA is off (so none are left behind). Each is deleted through the model
    /// layer, so the delete hooks fire and realtime subscribers get the delete events. Stops at the first error.
    /// </summary>
    public static Task DeleteExpiredMfasAsync(AppState s) => DeleteExpiredAsync(s, MfasId, c => c.Auth.MfaDuration);

    /// <summary>PocketBase's DeleteExpiredOTPs (the hourly __pbOTPCleanup__ job), as <see cref="DeleteExpiredMfasAsync"/> with otp.duration.</summary>
    public static Task DeleteExpiredOtpsAsync(AppState s) => DeleteExpiredAsync(s, OtpsId, c => c.Auth.OtpDuration);

    private static async Task DeleteExpiredAsync(AppState s, string collectionId, Func<Collection, long> seconds)
    {
        foreach (var owner in s.Collections.All.Where(c => c.IsAuth).ToList())
        {
            var c = s.Collections.Get(collectionId);
            var q = new SqlQuery();
            q.Wheres.Add(Sql.Col(c.Name, "collectionRef") + " = " + q.P.Add(owner.Id));
            q.Wheres.Add(Sql.Col(c.Name, "created") + " < " + q.P.Add(Ids.Format(DateTime.UtcNow.AddSeconds(-seconds(owner)))));
            foreach (var item in s.Records.Query(c, q, int.MaxValue, 0)) await s.App.DeleteAsync(item);
        }
    }

    // --- Shared helpers ------------------------------------------------------------------------------------------

    /// <summary>Whether <paramref name="rec"/> was created more than <paramref name="seconds"/> ago.</summary>
    public static bool HasExpired(Rec rec, long seconds) =>
        !DateTime.TryParseExact(rec.RawGet("created") as string, "yyyy-MM-dd HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created)
        || DateTime.UtcNow - created > TimeSpan.FromSeconds(seconds);

    /// <summary>A new record of these collections for <paramref name="owner"/>; the save gives it its id and dates.</summary>
    private static Rec NewRecord(AppState s, string collectionId, Rec owner)
    {
        var rec = Rec.New(s.Collections.Get(collectionId));
        rec.RawSet("collectionRef", owner.Collection.Id);
        rec.RawSet("recordRef", owner.Id);
        return rec;
    }

    private static List<Rec> ByOwner(AppState s, string collectionId, Rec owner)
    {
        var c = s.Collections.Get(collectionId);
        var q = new SqlQuery();
        q.Wheres.Add(Sql.Col(c.Name, "collectionRef") + " = " + q.P.Add(owner.Collection.Id));
        q.Wheres.Add(Sql.Col(c.Name, "recordRef") + " = " + q.P.Add(owner.Id));
        q.Orders.Add(Sql.Col(c.Name, "created") + " DESC");
        return s.Records.Query(c, q, 1000, 0);
    }

    // --- MFA (checkMFA) -------------------------------------------------------------------------------------------

    /// <summary>
    /// PocketBase's checkMFA for a sign-in by <paramref name="method"/> ("password", "otp", "oauth2"; empty for
    /// impersonate and refresh, which skip it). Returns the id of a new MFA session when the client must sign in once
    /// more with another method, or null to go on. A second sign-in passes the session's id as mfaId (query or body).
    /// </summary>
    public static async Task<string?> CheckMfaAsync(HttpContext ctx, AppState s, Rec rec, string method, Payload? body, RequestInfo info)
    {
        var c = rec.Collection;
        if (!c.Auth.MfaEnabled || method.Length == 0) return null;
        if (!WantsMfa(s, rec, info)) return null;

        var mfaId = Req.First(ctx.Request.Query["mfaId"]);
        if (mfaId.Length == 0 && body is not null)
        {
            // Bound into a struct field, as PocketBase reads it.
            JsonElement? sent;
            try { sent = body.Struct("mfaId"); }
            catch (BodyLoadException) { throw ApiException.BadRequest("Failed to read MFA Id."); }
            if (sent is { } v)
                mfaId = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString()!,
                    JsonValueKind.Null => "",
                    _ => throw ApiException.BadRequest("Failed to read MFA Id."),
                };
        }

        if (mfaId.Length == 0)
        {
            var mfa = NewRecord(s, MfasId, rec);
            mfa.RawSet("method", method);
            await s.App.SaveAsync(mfa);
            return mfa.Id;
        }

        var existing = s.Records.FindById(s.Collections.Get(MfasId), mfaId);
        if (existing is null || HasExpired(existing, c.Auth.MfaDuration))
        {
            if (existing is not null) await s.App.DeleteAsync(existing);
            throw ApiException.BadRequest("Invalid or expired MFA session.");
        }
        if (!Equals(existing.RawGet("recordRef"), rec.Id) || !Equals(existing.RawGet("collectionRef"), c.Id))
            throw ApiException.BadRequest("Invalid MFA session.");
        if (Equals(existing.RawGet("method"), method))
            throw ApiException.BadRequest("A different authentication method is required.");
        await s.App.DeleteAsync(existing);
        return null;
    }

    /// <summary>wantsMFA: an empty rule means every record; a rule that fails to run counts as "yes" and fails the sign-in.</summary>
    private static bool WantsMfa(AppState s, Rec rec, RequestInfo info)
    {
        var rule = rec.Collection.Auth.MfaRule;
        if (string.IsNullOrEmpty(rule)) return true;
        try { return s.Records.CanAccess(rec, rule, info, s.Collections); }
        catch (Exception ex) when (ex is FilterException or StoredValueException or SqliteException)
        {
            throw ApiException.BadRequest("Failed to authenticate.");
        }
    }

    // --- One-time passwords ---------------------------------------------------------------------------------------

    /// <summary>A new OTP for <paramref name="owner"/>; the save stores its password as a bcrypt hash (the field's cost, 8).</summary>
    public static async Task<Rec> CreateOtpAsync(AppState s, Rec owner, string password)
    {
        var otp = NewRecord(s, OtpsId, owner);
        otp.SetPassword("password", password);
        await s.App.SaveAsync(otp);
        return otp;
    }

    /// <summary>The record's OTPs, newest first.</summary>
    public static List<Rec> OtpsOf(AppState s, Rec owner) => ByOwner(s, OtpsId, owner);

    // --- Sign-in origins (authAlert) --------------------------------------------------------------------------------

    /// <summary>
    /// PocketBase's authAlert: the device fingerprint is MD5(IP + user agent). A known device updates its origin. A new
    /// one, unless it's the first sign-in, sends an alert e-mail first, and only a sent alert saves the origin. At most
    /// 5 origins are kept per record.
    /// </summary>
    public static async Task AuthAlertAsync(HttpContext ctx, AppState s, Rec rec)
    {
        var ip = s.Settings.RealIp(ctx);
        var agent = Encoding.UTF8.GetBytes(ctx.Request.Headers.UserAgent.ToString());
        // Go cuts the user agent at 200 bytes.
        var agentPart = agent.Length > 200 ? [.. agent.AsSpan(0, 200), .. "..."u8] : agent;
        var fingerprint = Crypto.Md5Hex([.. Encoding.UTF8.GetBytes(ip), .. agentPart]);
        var info = $"{Ids.Now()} - {ip} {Encoding.UTF8.GetString(agentPart)}";

        var origins = ByOwner(s, AuthOriginsId, rec);
        var current = origins.FirstOrDefault(o => Equals(o.RawGet("fingerprint"), fingerprint));
        if (origins.Count > 0 && current is null && rec.RawGet("email") is string { Length: > 0 })
        {
            // PocketBase waits at most 15 s for the alert e-mail.
            var send = Mailer.SendRecordAuthAlertAsync(s, rec, info);
            if (await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(15))) != send) throw new MailException("auth alert mail send wait timeout reached");
            await send;
        }

        if (current is null && origins.Count >= MaxAuthOrigins)
            for (var i = origins.Count - 1; i >= MaxAuthOrigins - 1; i--)
            {
                try { await s.App.DeleteAsync(origins[i]); }
                catch (Exception ex) { s.Logs.AddApp(4, "Failed to delete old AuthOrigin record", ("error", ex.Message), ("authOriginId", origins[i].Id)); }
            }

        if (current is null)
        {
            var origin = NewRecord(s, AuthOriginsId, rec);
            origin.RawSet("fingerprint", fingerprint);
            await s.App.SaveAsync(origin);
        }
        else await s.App.SaveAsync(current); // renews its "updated" date
    }
}
