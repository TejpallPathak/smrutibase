// The HTML layout around every e-mail body: PocketBase's mails/templates/layout.go (v0.43), with its
// {{template "content" .}} action written as {CONTENT}. Do not edit by hand.
namespace SmrutiBase.Mail;

internal static class MailLayout
{
    public const string Html =
        "\n" +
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
        "        strong {\n" +
        "            font-weight: bold;\n" +
        "        }\n" +
        "        em, i {\n" +
        "            font-style: italic;\n" +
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
        "        hr {\n" +
        "            display: block;\n" +
        "            height: 1px;\n" +
        "            border: 0;\n" +
        "            width: 100%;\n" +
        "            background: #e1e6ea;\n" +
        "            margin: 10px 0;\n" +
        "        }\n" +
        "        a {\n" +
        "            color: inherit;\n" +
        "        }\n" +
        "        .hidden {\n" +
        "            display: none !important;\n" +
        "        }\n" +
        "        .btn {\n" +
        "            display: inline-block;\n" +
        "            vertical-align: top;\n" +
        "            border: 0;\n" +
        "            cursor: pointer;\n" +
        "            color: #fff !important;\n" +
        "            background: #16161a !important;\n" +
        "            text-decoration: none !important;\n" +
        "            line-height: 40px;\n" +
        "            width: auto;\n" +
        "            min-width: 150px;\n" +
        "            text-align: center;\n" +
        "            padding: 0 20px;\n" +
        "            margin: 5px 0;\n" +
        "            font-family: Source Sans Pro, sans-serif, emoji;\n" +
        "            font-size: 14px;\n" +
        "            font-weight: bold;\n" +
        "            border-radius: 6px;\n" +
        "            box-sizing: border-box;\n" +
        "        }\n" +
        "    </style>\n" +
        "</head>\n" +
        "<body>\n" +
        "    {CONTENT}\n" +
        "</body>\n" +
        "</html>\n";
}
