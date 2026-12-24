namespace SmrutiBase;

// The backup and mailer hooks (PocketBase's OnBackup* and OnMailer* hooks in core/app.go). Backups fire them around
// the zip and the restore, scheduled backups included; every e-mail goes through OnMailerSend, and each auth e-mail
// first through its own OnMailerRecord*Send hook (tagged with the record's collection).
public sealed partial class SmrutiApp
{
    private readonly Hook<BackupEvent> _onBackupCreate = new();
    private readonly Hook<BackupEvent> _onBackupRestore = new();
    private readonly Hook<MailerEvent> _onMailerSend = new();
    private readonly Hook<MailerRecordEvent> _onMailerRecordAuthAlertSend = new();
    private readonly Hook<MailerRecordEvent> _onMailerRecordPasswordResetSend = new();
    private readonly Hook<MailerRecordEvent> _onMailerRecordVerificationSend = new();
    private readonly Hook<MailerRecordEvent> _onMailerRecordEmailChangeSend = new();
    private readonly Hook<MailerRecordEvent> _onMailerRecordOtpSend = new();

    /// <summary>Runs on every backup creation, from the API or the backups.cron schedule; the zip is written once <c>e.Next()</c> runs.</summary>
    public Hook<BackupEvent> OnBackupCreate() => _onBackupCreate;

    /// <summary>Runs before a backup is restored; the restore happens once <c>e.Next()</c> runs.</summary>
    public Hook<BackupEvent> OnBackupRestore() => _onBackupRestore;

    /// <summary>Runs for every e-mail the app sends; it is sent once <c>e.Next()</c> runs.</summary>
    public Hook<MailerEvent> OnMailerSend() => _onMailerSend;

    /// <summary>Runs before a new sign-in alert is sent to an auth record. Tags: the record's collection name or id.</summary>
    public TaggedHook<MailerRecordEvent> OnMailerRecordAuthAlertSend(params string[] tags) => new(_onMailerRecordAuthAlertSend, tags);

    /// <summary>Runs before a password reset e-mail is sent to an auth record. Tags: the record's collection name or id.</summary>
    public TaggedHook<MailerRecordEvent> OnMailerRecordPasswordResetSend(params string[] tags) => new(_onMailerRecordPasswordResetSend, tags);

    /// <summary>Runs before a verification e-mail is sent to an auth record. Tags: the record's collection name or id.</summary>
    public TaggedHook<MailerRecordEvent> OnMailerRecordVerificationSend(params string[] tags) => new(_onMailerRecordVerificationSend, tags);

    /// <summary>Runs before an email change confirmation is sent to the new address. Tags: the record's collection name or id.</summary>
    public TaggedHook<MailerRecordEvent> OnMailerRecordEmailChangeSend(params string[] tags) => new(_onMailerRecordEmailChangeSend, tags);

    /// <summary>Runs before a one-time password is sent to an auth record. Tags: the record's collection name or id.</summary>
    public TaggedHook<MailerRecordEvent> OnMailerRecordOTPSend(params string[] tags) => new(_onMailerRecordOtpSend, tags);

    // For Mailer and BackupService, which trigger them.
    internal Hook<MailerEvent> MailerSendHook => _onMailerSend;
    internal Hook<MailerRecordEvent> MailerRecordAuthAlertSendHook => _onMailerRecordAuthAlertSend;
    internal Hook<MailerRecordEvent> MailerRecordPasswordResetSendHook => _onMailerRecordPasswordResetSend;
    internal Hook<MailerRecordEvent> MailerRecordVerificationSendHook => _onMailerRecordVerificationSend;
    internal Hook<MailerRecordEvent> MailerRecordEmailChangeSendHook => _onMailerRecordEmailChangeSend;
    internal Hook<MailerRecordEvent> MailerRecordOtpSendHook => _onMailerRecordOtpSend;
}
