namespace SmrutiBase.Tests;

/// <summary>The placeholders of an email template (Mailer.Fill). The emails themselves are compared in tests/probe/mail-probe.mjs and mail-values-probe.mjs.</summary>
public class MailerFillTests
{
    private static readonly Dictionary<string, string> Values = new()
    {
        ["{APP_NAME}"] = "Acme", ["{TOKEN}"] = "secret", ["{RECORD:name}"] = "{TOKEN} {RECORD:email} {", ["{RECORD:email}"] = "ann@example.test", ["{EMPTY}"] = "",
    };

    [Theory]
    [InlineData("", "")]
    [InlineData("no placeholder } {", "no placeholder } {")]
    [InlineData("{APP_NAME}", "Acme")]
    [InlineData("{APP_NAME}{APP_NAME} and {EMPTY}{APP_NAME}!", "AcmeAcme and Acme!")]
    [InlineData("{NOPE} { APP_NAME} {{APP_NAME}} {{{APP_NAME}", "{NOPE} { APP_NAME} {Acme} {{Acme")]
    [InlineData("{APP_NAME {APP_NAME}", "{APP_NAME Acme")]
    [InlineData("{app_name} {APP_NAME", "{app_name} {APP_NAME")]
    public void Placeholders_are_filled_and_everything_else_stays(string template, string filled) => Assert.Equal(filled, Mailer.Fill(template, Values));

    [Fact]
    public void A_value_that_looks_like_a_placeholder_is_not_filled_again() =>
        Assert.Equal("Hello {TOKEN} {RECORD:email} {, secret", Mailer.Fill("Hello {RECORD:name}, {TOKEN}", Values));
}
