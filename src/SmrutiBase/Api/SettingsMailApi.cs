namespace SmrutiBase;

internal static partial class SettingsApi
{
    private static readonly GoShape TestEmailForm = GoShape.Struct("forms.TestEmailSend",
        ("email", GoShape.String), ("template", GoShape.String), ("collection", GoShape.String));

    /// <summary>
    /// POST /api/settings/test/email {email, template, collection?} (PocketBase's TestEmailSend form): sends one of
    /// the auth e-mails of a collection (default _superusers) to the given address, for a made-up record whose
    /// visible fields read "__pb_test_name__". 204, a 400 with the form errors, or a 400 with the mailer's raw error.
    /// </summary>
    private static async Task TestEmail(HttpContext ctx, AppState s)
    {
        Req.RequireSuperuser(ctx);
        string email, template, collection;
        using (var payload = await RecordsApi.BindFormAsync(ctx, TestEmailForm, wrapApiErrors: true))
        {
            email = payload.String("email");
            template = payload.String("template");
            collection = payload.String("collection");
        }

        var form = new TestEmailSendForm(s.App) { Email = email, Template = template, Collection = collection };
        if (form.Errors() is { Count: > 0 } errors) throw new ApiException(400, "Failed to send the test email.", errors);
        try
        {
            await form.SubmitAsync();
        }
        catch (Exception ex) when (ex is MailException or IOException or FormSubmitException)
        {
            throw ApiException.BadRequest(Inflector.Sentenize("Failed to send the test email. Raw error: \n" + ex.Message));
        }
        RequestEvent.WriteStatus(ctx, 204);
    }
}
