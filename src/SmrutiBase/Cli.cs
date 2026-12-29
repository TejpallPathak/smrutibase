using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// `smrutibase superuser create|upsert|update|delete|otp|ips`: PocketBase's superuser commands (cmd/superuser.go) with
/// its messages. An error is thrown to <see cref="SmrutiApp.StartAsync"/>, which hands it to OnTerminate and prints it
/// to stderr after a Go log timestamp with exit code 1, as PocketBase's main does; successes print in green when the
/// output is a terminal.
/// </summary>
internal static class SuperuserCli
{
    private sealed class CliError(string message) : Exception(message);

    public static async Task RunAsync(SmrutiApp app, IReadOnlyList<string> args)
    {
        // the command line (SmrutiApp's command tree) calls this with the subcommand's name first
        var command = args.Count > 0 ? args[0] : "";
        var rest = args.Skip(1).ToList();
        var state = app.State;
        switch (command)
        {
            case "create": await Save(state, rest, upsert: false); break;
            case "upsert": await Save(state, rest, upsert: true); break;
            case "update": await Update(state, rest); break;
            case "delete": await Delete(state, rest); break;
            case "otp": await Otp(state, rest); break;
            case "ips": await Ips(state, rest); break;
        }
    }

    // PocketBase's superuser create/upsert/update/delete commands: find the record, change it, app.Save or app.Delete,
    // and print the error that comes back (the field checks, a unique index, the last-superuser hook).
    private static async Task Save(AppState state, List<string> args, bool upsert)
    {
        var (email, password) = EmailAndPassword(args);
        var c = state.Collections.Get(Collection.SuperusersId);
        var rec = (upsert ? state.Records.FindByField(c, "email", email)?.Clone() : null) ?? Rec.New(c);
        rec.RawSet("email", email);
        rec.SetPassword(password);
        try { await state.App.SaveAsync(rec); }
        catch (Exception ex)
        {
            throw new CliError((upsert ? "failed to upsert superuser account: " : "failed to create new superuser account: ") + GoError(ex));
        }
        Green(upsert ? $"Successfully saved superuser {GoQuote(email)}!" : $"Successfully created new superuser {GoQuote(email)}!");
    }

    private static async Task Update(AppState state, List<string> args)
    {
        var (email, password) = EmailAndPassword(args);
        var c = state.Collections.Get(Collection.SuperusersId);
        var rec = state.Records.FindByField(c, "email", email)?.Clone() ?? throw new CliError($"superuser with email {GoQuote(email)} doesn't exist");
        rec.SetPassword(password); // the save gives it a new tokenKey, which signs out every session
        try { await state.App.SaveAsync(rec); }
        catch (Exception ex) { throw new CliError($"failed to change superuser {GoQuote(email)} password: {GoError(ex)}"); }
        Green($"Successfully changed superuser {GoQuote(email)} password!");
    }

    private static async Task Delete(AppState state, List<string> args)
    {
        var email = OneEmail(args);
        var c = state.Collections.Get(Collection.SuperusersId);
        if (state.Records.FindByField(c, "email", email) is not { } rec)
        {
            Color("33", $"superuser {GoQuote(email)} is missing or already deleted");
            return;
        }
        try { await state.App.DeleteAsync(rec); }
        catch (Exception ex) { throw new CliError($"failed to delete superuser {GoQuote(email)}: {GoError(ex)}"); }
        Green($"Successfully deleted superuser {GoQuote(email)}!");
    }

    /// <summary>The text of a Go error (<see cref="GoErrorText"/>).</summary>
    private static string GoError(Exception ex) => GoErrorText.Of(ex);

    private static async Task Otp(AppState state, List<string> args)
    {
        var email = OneEmail(args);
        var c = state.Collections.Get(Collection.SuperusersId);
        var rec = RecordsApi.FindByEmail(state, c, email) ?? throw new CliError($"superuser with email {GoQuote(email)} doesn't exist");
        if (!c.Auth.OtpEnabled) throw new CliError("OTP auth is not enabled for the _superusers collection");
        var pass = Crypto.RandomString("1234567890", (int)c.Auth.OtpLength);
        Rec otp;
        try { otp = await AuthRecords.CreateOtpAsync(state, rec, pass); }
        catch (ApiException e) { throw new CliError("failed to create OTP: " + e.Message); }
        Color("42;30", $"Successfully created OTP for superuser {GoQuote(rec.RawGet("email") as string ?? email)}:");
        Green($"├─ Id:    {otp.Id}");
        Green($"├─ Pass:  {pass}");
        Green($"└─ Valid: {c.Auth.OtpDuration}s");
        Console.WriteLine();
    }

    private static async Task Ips(AppState state, List<string> ips)
    {
        var bad = ips.Select((ip, i) => (ip, i)).Where(x => !Validators.IsIpOrSubnet(x.ip))
            .ToDictionary(x => x.i.ToString(System.Globalization.CultureInfo.InvariantCulture), x => x.ip.Length == 0 ? "cannot be blank" : "invalid IP or CIDR subnet");
        if (bad.Count > 0)
            throw new CliError("superuserIPs: (" + GoErrors(new SortedDictionary<string, string>(bad, StringComparer.Ordinal)) + ").");
        using var patch = Json.Parse(Json.Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("superuserIPs");
            foreach (var ip in ips) w.WriteStringValue(ip);
            w.WriteEndArray();
            w.WriteEndObject();
        }));
        var saved = await state.Settings.UpdateAsync(patch.RootElement, state.App.SaveAsync);
        if (ips.Count == 0)
        {
            Green("Successfully cleared SuperuserIPs setting!");
            return;
        }
        Color("42;30", "Successfully updated SuperuserIPs setting:");
        for (var i = 0; i < saved.SuperuserIPs.Count; i++)
            Green((i == saved.SuperuserIPs.Count - 1 ? "└─ " : "├─ ") + saved.SuperuserIPs[i]);
    }

    private static (string Email, string Password) EmailAndPassword(List<string> args)
    {
        if (args.Count != 2) throw new CliError("missing email and password arguments");
        if (args[0].Length == 0 || !Validators.IsEmail(args[0])) throw new CliError("missing or invalid email address");
        return (args[0], args[1]);
    }

    private static string OneEmail(List<string> args) =>
        args.Count == 0 || args[0].Length == 0 || !Validators.IsEmail(args[0]) ? throw new CliError("invalid or missing email address") : args[0];

    /// <summary>The password field's checks, worded as Go's raw validation messages.</summary>
    /// <summary>ozzo-validation's Errors.Error(): "key: message; key: message." with the keys sorted.</summary>
    private static string GoErrors(SortedDictionary<string, string> errors) =>
        string.Join("; ", errors.Select(e => e.Key + ": " + e.Value)) + ".";

    /// <summary>Go's %q for an ordinary string.</summary>
    private static string GoQuote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static void Green(string line) => Color("32", line);

    private static void Color(string code, string line) =>
        Console.WriteLine(Console.IsOutputRedirected ? line : $"\u001b[{code}m{line}\u001b[0m");
}
