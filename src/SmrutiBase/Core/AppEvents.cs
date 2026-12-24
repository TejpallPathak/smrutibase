using SmrutiBase.Mail;

namespace SmrutiBase;

// The app events that aren't about one model, ported from PocketBase's core/events.go: settings, backups and emails.

/// <summary>The settings were (re)loaded from the database (PocketBase's <c>core.SettingsReloadEvent</c>).</summary>
public sealed class SettingsReloadEvent : HookEvent
{
    public required SmrutiApp App { get; set; }
}

/// <summary>A backup is created or restored (PocketBase's <c>core.BackupEvent</c>).</summary>
public sealed class BackupEvent : HookEvent
{
    public required SmrutiApp App { get; set; }

    /// <summary>The backup's file name. Empty when a new backup gets a generated name, which is set before the zip is written.</summary>
    public required string Name { get; set; }

    /// <summary>
    /// Entries of the data folder to leave out, as in PocketBase. On a create, paths relative to the data folder: an
    /// entry and everything under it ("storage", "storage/COLLECTION_ID", "notes.txt") stays out of the zip, but data.db
    /// and auxiliary.db are always in it. On a restore, names of the data folder's own entries ("storage", "data.db"):
    /// each stays as it is and the backup's copy is ignored. The defaults: backups, .sb_temp, .notify (create only),
    /// .autocert_cache and lost+found.
    /// </summary>
    public required List<string> Exclude { get; set; }
}

/// <summary>An e-mail is about to be sent (PocketBase's <c>core.MailerEvent</c>); change <see cref="Message"/> before <c>e.Next()</c>.</summary>
public class MailerEvent : HookEvent
{
    public required SmrutiApp App { get; set; }

    /// <summary>The client that sends the message.</summary>
    public required MailClient Mailer { get; set; }

    public required MailMessage Message { get; set; }
}

/// <summary>
/// One of the auth e-mails is about to be sent to a record (PocketBase's <c>core.MailerRecordEvent</c>). <see cref="Meta"/>
/// holds what went into it: "token" (verification, password reset, email change, with "newEmail"), "otpId" and
/// "password" (OTP), or "info" (new sign-in alert).
/// </summary>
public sealed class MailerRecordEvent : MailerEvent, IHookTagger
{
    public required Rec Record { get; set; }

    public required Dictionary<string, object?> Meta { get; set; }

    /// <summary>The record's collection name and id.</summary>
    public IReadOnlyList<string> Tags => Record.HookTags;
}
