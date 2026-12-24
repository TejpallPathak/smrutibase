// The HTML of a system alert e-mail: PocketBase's core/system_alert.go. Mailer.SendSystemAlertAsync fills in its
// {{.AppName}} and {{.AlertDetails}} actions, escaped as Go's html/template does. Do not edit by hand.
namespace SmrutiBase.Mail;

internal static class SystemAlertLayout
{
    public const string Html =
        "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\" \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-strict.dtd\">\n" +
        "<html xmlns=\"http://www.w3.org/1999/xhtml\">\n" +
        "<head>\n" +
        "    <meta http-equiv=\"Content-Type\" content=\"text/html; charset=UTF-8\" />\n" +
        "    <meta name=\"viewport\" content=\"width=device-width,initial-scale=1\" />\n" +
        "    <style>\n" +
        "        body, html {\n" +
        "            padding: 0;\n" +
        "            margin: 0;\n" +
        "            border: 0;\n" +
        "            color: #16161a;\n" +
        "            background: #fff;\n" +
        "            font-size: 14px;\n" +
        "            line-height: 20px;\n" +
        "            font-weight: normal;\n" +
        "            font-family: Source Sans Pro, sans-serif, emoji;\n" +
        "        }\n" +
        "        body {\n" +
        "            padding: 20px 30px;\n" +
        "        }\n" +
        "        p {\n" +
        "            display: block;\n" +
        "            margin: 10px 0;\n" +
        "            font-family: inherit;\n" +
        "        }\n" +
        "        small {\n" +
        "            font-size: 12px;\n" +
        "            line-height: 16px;\n" +
        "        }\n" +
        "        strong {\n" +
        "            font-weight: bold;\n" +
        "        }\n" +
        "        em, i {\n" +
        "            font-style: italic;\n" +
        "        }\n" +
        "        a {\n" +
        "            color: inherit;\n" +
        "        }\n" +
        "        .alert {\n" +
        "        \tpadding: 15px;\n" +
        "        \tbackground: #e4e8ec;\n" +
        "        \tborder-radius: 5px;\n" +
        "        \twhite-space: pre-wrap;\n" +
        "        }\n" +
        "    </style>\n" +
        "</head>\n" +
        "<body>\n" +
        "\t<p>{{.AppName}} system alert occurred:</p>\n" +
        "\t<p class=\"alert\"><strong>{{.AlertDetails}}</strong></p>\n" +
        "\t<p>For more information you could explore the logs in the dashboard of your application.</p>\n" +
        "</body>\n" +
        "</html>";
}
