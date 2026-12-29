# Third-party notices

SmrutiBase is MIT-licensed ([LICENSE](LICENSE)). Its binary contains the software below, under the licenses named here. Ship this file and `LICENSE` with every build.

## Inside the server binary

| Component | What it does in SmrutiBase | License | Copyright |
|---|---|---|---|
| [.NET runtime](https://github.com/dotnet/runtime) and [ASP.NET Core](https://github.com/dotnet/aspnetcore) | Compiled into the binary by Native AOT | MIT | .NET Foundation and Contributors. Their own third-party notices: [runtime](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT), [ASP.NET Core](https://github.com/dotnet/aspnetcore/blob/main/THIRD-PARTY-NOTICES.txt) |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | SQLite access | MIT | Microsoft Corporation |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) | SQLite bindings and the bundled SQLite library | Apache-2.0 | Copyright 2014-2026 SourceGear, LLC |
| [SQLite](https://sqlite.org) | The database engine | Public domain | The authors disclaim copyright |
| [BCrypt.Net-Next](https://github.com/BcryptNet/bcrypt.net) | Password hashing | MIT | Copyright (c) 2006 Damien Miller (jBCrypt); Copyright (c) 2013 Ryan D. Emerle (.Net port); Copyright (c) 2016/2021 Chris McKee (.Net-core port / patches) |
| [StbImageSharp](https://github.com/StbSharp/StbImageSharp) | Reading images for thumbnails | Unlicense OR MIT | Public domain |
| [StbImageWriteSharp](https://github.com/StbSharp/StbImageWriteSharp) | Writing thumbnails | Public domain | Public domain |
| [QuickJS-ng](https://github.com/quickjs-ng/quickjs) | The JavaScript engine for JS hooks (`src/SmrutiBase.Jsvm`), compiled from its pinned source and linked in | MIT; its Unicode data tables under the Unicode License V3 | Copyright (c) 2017-2026 Fabrice Bellard; Copyright (c) 2017-2024 Charlie Gordon; Copyright (c) 2023-2026 Ben Noordhuis; Copyright (c) 2023-2026 Saúl Ibarra Corretgé; parts Copyright (c) 2023 Marcin Kolny. Unicode data: Copyright © 1991-2026 Unicode, Inc. |

## Inside the embedded admin UI

| Component | License | Copyright |
|---|---|---|
| [Angular](https://github.com/angular/angular) | MIT | Copyright (c) 2010-2026 Google LLC. https://angular.dev/license |
| [PocketBase JavaScript SDK](https://github.com/pocketbase/js-sdk) | MIT | Copyright (c) 2022 - present, Gani Georgiev |
| [RxJS](https://github.com/ReactiveX/rxjs) | Apache-2.0 | Copyright (c) 2015-2018 Google, Inc., Netflix, Inc., Microsoft Corp. and contributors |
| [tslib](https://github.com/microsoft/tslib) | 0BSD | Copyright (c) Microsoft Corporation |

## Behaviour ported from

SmrutiBase copies PocketBase's API behaviour, error messages and validation rules. Some checks are ports of the Go code PocketBase uses:

| Project | Ported parts | License | Copyright |
|---|---|---|---|
| [PocketBase](https://ganigeorgiev.com/pocketbase/pocketbase) | API behaviour and messages, the test tables of its Go tests (`tests/unit/vectors/pocketbase.json`), the JavaScript hooks plugin (`plugins/jsvm`: the loader, the hook and router bindings, the executors pool and the watcher; `src/SmrutiBase.Jsvm`), its TypeScript declarations (`types.d.ts`, which also carry the comments of Go's standard library and of the Go libraries it shows), the migration templates (`plugins/migratecmd`; `MigrationTemplates.cs`), the cron scheduler and its syntax (`Core/Cron.cs`), the system cron jobs and the system alert email template (`SmrutiApp.Cron.cs`, `Core/Mail/SystemAlertLayout.cs`), `inflector.Sentenize`, the S3 client (`Core/S3/`) and the file storage layer `tools/filesystem` (`Core/Filesystem.cs`, `src/SmrutiBase.Jsvm/Binds/FilesystemBinds.cs`), the OAuth2 providers, sign-in and redirect flows and the redirect pages (`Core/OAuth2/`, `Api/OAuth2Api.cs`), the mailer, its HTML-to-text conversion and the email templates and layout (`Core/Mailer.cs`, `Core/Mail/`), the record values with their field setters and getters and the app's finders (`Core/RecordValues.cs`, `SmrutiApp.Find.cs`), the email confirm pages of the admin UI, and the provider logos that `/auth-methods` returns (`Core/OAuth2/ProviderLogos.cs`; each logo is a trademark of its owner) | MIT | Copyright (c) 2022 - present, Gani Georgiev |
| [goja](https://github.com/dop251/goja) | How JavaScript errors and Go errors read and convert (`Exception.Error()`, the compiler's syntax errors, `GoError`) and how values convert between JavaScript and the host (`src/SmrutiBase.Jsvm`) | MIT | Copyright (c) 2016 Dmitry Panov; Copyright (c) 2012 Robert Krimen |
| [goja_nodejs](https://github.com/dop251/goja_nodejs) | `require` (module resolution, `node_modules`, JSON modules, cycles) and the `util`, `console`, `process` and `buffer` modules (`src/SmrutiBase.Jsvm/Runtime/Require.cs`, `NodeModules.cs`, `BufferModule.cs`) | MIT | Copyright (c) 2016 Dmitry Panov |
| [golang.org/x/oauth2](https://github.com/golang/oauth2) | Auth-code URLs, the token exchange (header then form credentials), token parsing, expiry and refresh (`Core/OAuth2/OAuth2Client.cs`) | BSD-3-Clause | Copyright 2009 The Go Authors |
| [golang-jwt](https://github.com/golang-jwt/jwt) | id_token parsing and claim checks (`Core/OAuth2/IdToken.cs`); `ParseECPrivateKeyFromPEM` and ES256 signing for Apple's client secret (`Core/OAuth2/PemKeys.cs`, `Api/SettingsApi.cs`); the parser, its validator and HS256 tokens with their error texts for `$security` (`Core/GoJwt.cs`) | MIT | Copyright (c) 2012 Dave Grijalva; Copyright (c) 2021 golang-jwt maintainers |
| [mailyak](https://github.com/domodwyer/mailyak) | The MIME message: headers, multipart layout, quoted-printable bodies, attachments, `Message-ID` (`Core/Mail/MailClient.cs`) | MIT | Copyright (c) 2016 Dom Dwyer |
| [golang.org/x/crypto](https://github.com/golang/crypto) | `acme` and `acme/autocert`: the client of a certificate authority, the certificates' cache, checks and renewal behind automatic HTTPS (`Core/Acme/`), with test keys and tables of theirs (`tests/unit/Acme/`) | BSD-3-Clause | Copyright 2009 The Go Authors |
| [golang.org/x/net](https://github.com/golang/net) | `html`: the HTML5 tokenizer, tree builder and entity table used for the plain-text part of emails (`Core/Mail/HtmlTokenizer.cs`, `HtmlParser.cs`, `HtmlEntities.cs`) and its test documents (`tests/unit/vectors/html.json`); `http/httpproxy` and `http/httpguts`: the proxy from the environment and the header checks (`Core/GoHttp/GoProxy.cs`, `GoHeader.cs`) | BSD-3-Clause | Copyright 2009 The Go Authors |
| [cast](https://github.com/spf13/cast) | The value conversions the providers use (`Core/OAuth2/`) and the record getters use (`Core/GoCast.cs`, `Core/GoDate.cs`) | MIT | Copyright (c) 2014 Steve Francia |
| [dbx](https://github.com/pocketbase/dbx) (PocketBase's fork) | `NewQuery` placeholders, table and column quoting, `Bind` (`Core/DbQuery.cs`); the expressions, the query builders, `SelectQuery`, struct scanning and `ModelQuery` behind `$app.db()` and `$dbx` (`Core/Dbx/`) | MIT | Copyright (c) 2016, Qiang Xue; Copyright (c) 2022-present Gani Georgiev |
| [modernc.org/sqlite](https://gitlab.com/cznic/sqlite) | How the Go driver runs statements, binds values and words its errors (`Core/Dbx/DbxDriver.cs`) | BSD-3-Clause | Copyright (c) 2017 The Sqlite Authors |
| [fexpr](https://github.com/ganigeorgiev/fexpr) | The filter expression parser (`Core/FilterParser.cs`) | BSD-3-Clause | Copyright (c) 2022-present, Gani Georgiev |
| [Cobra](https://github.com/spf13/cobra) | The command line: finding and running commands, suggestions, help and usage texts, flag groups, shell completion with its script templates (`Core/GoCli.cs`, `GoCliCompletion.cs`, `GoCliScripts.cs`) | Apache-2.0 | Copyright 2013-2023 The Cobra Authors |
| [pflag](https://github.com/spf13/pflag) | Command-line flags: parsing, every value type, errors and usage texts (`Core/GoFlags.cs`, `GoFlagValues.cs`) | BSD-3-Clause | Copyright (c) 2012 Alex Ogier; Copyright (c) 2012 The Go Authors |
| [color](https://github.com/fatih/color) | When console output has colours (`Core/GoColor.cs`) | MIT | Copyright (c) 2013 Fatih Arslan |
| [govalidator](https://github.com/asaskevich/govalidator) | URL, host and e-mail checks (`Core/Validators.cs`) | MIT | Copyright (c) 2014-2026 Aliaksei (Alex) Saskevich |
| [ozzo-validation](https://github.com/go-ozzo/ozzo-validation) | Validation rule behaviour and messages | MIT | Copyright (c) 2016, Qiang Xue |
| [mimetype](https://github.com/gabriel-vasile/mimetype) | File type detection (`Core/MimeTypes/`) and its test vectors (`tests/unit/vectors/mimetype.json`) | MIT | Copyright (c) 2018 Gabriel Vasile |
| [imaging](https://github.com/disintegration/imaging) | Thumbnail resize, crop and EXIF orientation (`Core/Thumbs.cs`) | MIT | Copyright (c) 2012 Grigory Dryapak |
| [golang.org/x/image](https://github.com/golang/image) | The WebP decoder for thumbnails (`Core/WebP/`) and its test images (`tests/lib/webp/`), and the BMP reader and writer (`Core/BmpDecoder.cs`, `Core/Thumbs.cs`) | BSD-3-Clause | Copyright 2009 The Go Authors |
| [golang.org/x/text](https://github.com/golang/text) | `collate` with its tables for the root order, behind `localeCompare` in hooks (`tools/quickjs/collate.c`, `collate-tables.h`) | BSD-3-Clause; the order comes from Unicode data under the Unicode License V3 | Copyright 2009 The Go Authors |
| [Go](https://github.com/golang/go) | `http.ServeContent` (`Core/ServeContent.cs`); GIF and PNG encoders, LZW, Floyd-Steinberg and the Plan 9 palette (`Core/Thumbs.cs`); the PNG reader with `compress/zlib` and `compress/flate` (`Core/PngDecoder.cs`); `net/url` parsing and escaping and `encoding/xml` text escaping (`Core/S3/`); the `crypto/rsa` and `crypto/ed25519` signature checks and `crypto/ecdsa` P-256 signing (`Core/OAuth2/Signatures.cs`); `encoding/pem`, the `encoding/asn1` reading and `crypto/x509` private key parsing with their error texts (`Core/OAuth2/PemKeys.cs`); `encoding/json` string escaping (`Core/OAuth2/GoJson.cs`); `net/smtp`, `net/textproto`, `mime` Q-encoding and `mime/quotedprintable` (`Core/Mail/`); the test tables of `mime`'s media types (`tests/unit/vectors/mediatype.json`), of `regexp` and `regexp/syntax` (`tests/unit/vectors/regexp.json`) and of `html/template`, `text/template` and `fmt` (`tests/lib/go-templates.json`); `compress/gzip`'s reader and the error texts of `crypto/tls` and `crypto/x509` (`Core/GoHttp/GoGzip.cs`, `GoTls.cs`); `html/template` text escaping (`Core/Mailer.cs`); `slices.SortStableFunc` and `strings.Compare` (`Core/GoSort.cs`); `time.Parse` (`Core/GoDate.cs`); `encoding/base64` decoding with its errors (`Core/GoBase64.cs`); `encoding/json` v1 validation, decoding and marshalling with their error texts (`Core/GoJsonV1.cs`); `unicode/utf8` decoding (`Core/GoUtf8.cs`); `encoding/json/v2` marshalling (`Core/GoCast.cs`) and its error texts (`src/SmrutiBase.Jsvm/Binds/CoreBinds.cs`); `log/slog` attributes and groups (`Core/AppLogger.cs`); `path/filepath` and `syscall.Exec` (`Core/GoFilepath.cs`, `SmrutiApp.Restart.cs`); the `regexp/syntax` parser and the `unicode` tables and case folding (`Core/GoRegexp/`, the tables generated from Go's `tables.go` by `tools/gen-go-unicode.mjs`); the `net/http` client and its transport, `net/url`, `net/netip`, `net`'s dialer and errors, `net/textproto` header reading, `bufio` line reads and `mime/multipart`'s form writer (`Core/GoHttp/`, `src/SmrutiBase.Jsvm/Binds/HttpClientBinds.cs`) and its reader (`Core/Router/GoMultipart.cs`); `encoding/xml`'s decoder (`Core/GoXmlReader.cs`, `src/SmrutiBase.Jsvm/Binds/XmlBinds.cs`); `os`'s file calls and their errors per OS (`Core/GoOs.cs`), `http.DetectContentType` (`Core/GoSniff.cs`), `mime.ParseMediaType` and `FormatMediaType` (`Core/GoMediaType.cs`), `bytes.Reader` and `io.SectionReader` as a script sees them (`src/SmrutiBase.Jsvm/Binds/GoReaders.cs`); `os`'s files, folders, `os.Root` with the Windows `openat` emulation, `os.DirFS`, `os/exec`, `os.Process` and the `syscall` values under them (`Core/GoFile.cs`, `GoOsFiles.cs`, `GoOsTypes.cs`, `GoOsWindows.cs`, `GoErrnoWindows.cs`, `GoWinAt.cs`, `GoRoot.cs`, `GoExec.cs`, `src/SmrutiBase.Jsvm/Binds/OsBinds.cs`, `ExecBinds.cs`), `path/filepath`'s `Walk`, `WalkDir`, `Glob`, `Match`, `Rel` and `Abs` and `internal/filepathlite` (`Core/GoFilepathLocal.cs`), `strings.EqualFold` (`Core/GoStrings.cs`) and `time.Time`'s methods and formatting with `time.Duration` (`Core/GoTimeMethods.cs`, `src/SmrutiBase.Jsvm/Binds/TimeBinds.cs`); `text/template/parse`, `text/template`, `html/template`, `fmt`'s printing, `strconv`'s quoting and number formats, `path.Match` and `io/fs`'s `Glob` (`src/SmrutiBase.Jsvm/Template/`, `Core/GoFilepath.cs`) | BSD-3-Clause | Copyright 2009 The Go Authors |
| [RE2](https://github.com/google/re2) | Its search tests, in the unit tests only (`tests/unit/vectors/regexp.json`) | BSD-3-Clause | Copyright (c) 2009 The RE2 Authors |
| [BearSSL](https://bearssl.org) | The constant-time AES (`aes_ct64`: bitsliced S-box, key schedule, CTR) and GHASH (`ghash_ctmul64`) behind AES-GCM for `$security.encrypt`/`decrypt` (`Core/AesGcm.cs`) | MIT | Copyright (c) 2016 Thomas Pornin |
| [Go Cloud Development Kit](https://github.com/google/go-cloud) (through PocketBase's copy) | The blob layer PocketBase vendors (`Core/Blob/`): the bucket, its readers (seek and re-read rules) and writers (MD5 checks), list paging and errors with the key; fileblob (a file per key with its attributes in an `.attrs` file beside it, temporary files renamed on close) and s3blob; key escaping (`HexEscape`, `HexUnescape`) | Apache-2.0 | Copyright 2019 The Go Cloud Development Kit Authors |

SmrutiBase is an independent project. It is not affiliated with or endorsed by PocketBase.

## License texts

### MIT

Applies to each MIT component above, with that component's copyright line.

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Unicode License V3

Applies to the Unicode data tables inside QuickJS-ng and to the order of letters in `tools/quickjs/collate-tables.h`.

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

### Apache License 2.0

Applies to SQLitePCLRaw, RxJS, the Go Cloud Development Kit and Cobra. The ports of the last two are translations into C#, so their files are changed from the originals.

```text
                               Apache License
                         Version 2.0, January 2004
                      http://www.apache.org/licenses/

 TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

 1. Definitions.

    "License" shall mean the terms and conditions for use, reproduction,
    and distribution as defined by Sections 1 through 9 of this document.

    "Licensor" shall mean the copyright owner or entity authorized by
    the copyright owner that is granting the License.

    "Legal Entity" shall mean the union of the acting entity and all
    other entities that control, are controlled by, or are under common
    control with that entity. For the purposes of this definition,
    "control" means (i) the power, direct or indirect, to cause the
    direction or management of such entity, whether by contract or
    otherwise, or (ii) ownership of fifty percent (50%) or more of the
    outstanding shares, or (iii) beneficial ownership of such entity.

    "You" (or "Your") shall mean an individual or Legal Entity
    exercising permissions granted by this License.

    "Source" form shall mean the preferred form for making modifications,
    including but not limited to software source code, documentation
    source, and configuration files.

    "Object" form shall mean any form resulting from mechanical
    transformation or translation of a Source form, including but
    not limited to compiled object code, generated documentation,
    and conversions to other media types.

    "Work" shall mean the work of authorship, whether in Source or
    Object form, made available under the License, as indicated by a
    copyright notice that is included in or attached to the work
    (an example is provided in the Appendix below).

    "Derivative Works" shall mean any work, whether in Source or Object
    form, that is based on (or derived from) the Work and for which the
    editorial revisions, annotations, elaborations, or other modifications
    represent, as a whole, an original work of authorship. For the purposes
    of this License, Derivative Works shall not include works that remain
    separable from, or merely link (or bind by name) to the interfaces of,
    the Work and Derivative Works thereof.

    "Contribution" shall mean any work of authorship, including
    the original version of the Work and any modifications or additions
    to that Work or Derivative Works thereof, that is intentionally
    submitted to Licensor for inclusion in the Work by the copyright owner
    or by an individual or Legal Entity authorized to submit on behalf of
    the copyright owner. For the purposes of this definition, "submitted"
    means any form of electronic, verbal, or written communication sent
    to the Licensor or its representatives, including but not limited to
    communication on electronic mailing lists, source code control systems,
    and issue tracking systems that are managed by, or on behalf of, the
    Licensor for the purpose of discussing and improving the Work, but
    excluding communication that is conspicuously marked or otherwise
    designated in writing by the copyright owner as "Not a Contribution."

    "Contributor" shall mean Licensor and any individual or Legal Entity
    on behalf of whom a Contribution has been received by Licensor and
    subsequently incorporated within the Work.

 2. Grant of Copyright License. Subject to the terms and conditions of
    this License, each Contributor hereby grants to You a perpetual,
    worldwide, non-exclusive, no-charge, royalty-free, irrevocable
    copyright license to reproduce, prepare Derivative Works of,
    publicly display, publicly perform, sublicense, and distribute the
    Work and such Derivative Works in Source or Object form.

 3. Grant of Patent License. Subject to the terms and conditions of
    this License, each Contributor hereby grants to You a perpetual,
    worldwide, non-exclusive, no-charge, royalty-free, irrevocable
    (except as stated in this section) patent license to make, have made,
    use, offer to sell, sell, import, and otherwise transfer the Work,
    where such license applies only to those patent claims licensable
    by such Contributor that are necessarily infringed by their
    Contribution(s) alone or by combination of their Contribution(s)
    with the Work to which such Contribution(s) was submitted. If You
    institute patent litigation against any entity (including a
    cross-claim or counterclaim in a lawsuit) alleging that the Work
    or a Contribution incorporated within the Work constitutes direct
    or contributory patent infringement, then any patent licenses
    granted to You under this License for that Work shall terminate
    as of the date such litigation is filed.

 4. Redistribution. You may reproduce and distribute copies of the
    Work or Derivative Works thereof in any medium, with or without
    modifications, and in Source or Object form, provided that You
    meet the following conditions:

    (a) You must give any other recipients of the Work or
        Derivative Works a copy of this License; and

    (b) You must cause any modified files to carry prominent notices
        stating that You changed the files; and

    (c) You must retain, in the Source form of any Derivative Works
        that You distribute, all copyright, patent, trademark, and
        attribution notices from the Source form of the Work,
        excluding those notices that do not pertain to any part of
        the Derivative Works; and

    (d) If the Work includes a "NOTICE" text file as part of its
        distribution, then any Derivative Works that You distribute must
        include a readable copy of the attribution notices contained
        within such NOTICE file, excluding those notices that do not
        pertain to any part of the Derivative Works, in at least one
        of the following places: within a NOTICE text file distributed
        as part of the Derivative Works; within the Source form or
        documentation, if provided along with the Derivative Works; or,
        within a display generated by the Derivative Works, if and
        wherever such third-party notices normally appear. The contents
        of the NOTICE file are for informational purposes only and
        do not modify the License. You may add Your own attribution
        notices within Derivative Works that You distribute, alongside
        or as an addendum to the NOTICE text from the Work, provided
        that such additional attribution notices cannot be construed
        as modifying the License.

    You may add Your own copyright statement to Your modifications and
    may provide additional or different license terms and conditions
    for use, reproduction, or distribution of Your modifications, or
    for any such Derivative Works as a whole, provided Your use,
    reproduction, and distribution of the Work otherwise complies with
    the conditions stated in this License.

 5. Submission of Contributions. Unless You explicitly state otherwise,
    any Contribution intentionally submitted for inclusion in the Work
    by You to the Licensor shall be under the terms and conditions of
    this License, without any additional terms or conditions.
    Notwithstanding the above, nothing herein shall supersede or modify
    the terms of any separate license agreement you may have executed
    with Licensor regarding such Contributions.

 6. Trademarks. This License does not grant permission to use the trade
    names, trademarks, service marks, or product names of the Licensor,
    except as required for reasonable and customary use in describing the
    origin of the Work and reproducing the content of the NOTICE file.

 7. Disclaimer of Warranty. Unless required by applicable law or
    agreed to in writing, Licensor provides the Work (and each
    Contributor provides its Contributions) on an "AS IS" BASIS,
    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
    implied, including, without limitation, any warranties or conditions
    of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
    PARTICULAR PURPOSE. You are solely responsible for determining the
    appropriateness of using or redistributing the Work and assume any
    risks associated with Your exercise of permissions under this License.

 8. Limitation of Liability. In no event and under no legal theory,
    whether in tort (including negligence), contract, or otherwise,
    unless required by applicable law (such as deliberate and grossly
    negligent acts) or agreed to in writing, shall any Contributor be
    liable to You for damages, including any direct, indirect, special,
    incidental, or consequential damages of any character arising as a
    result of this License or out of the use or inability to use the
    Work (including but not limited to damages for loss of goodwill,
    work stoppage, computer failure or malfunction, or any and all
    other commercial damages or losses), even if such Contributor
    has been advised of the possibility of such damages.

 9. Accepting Warranty or Additional Liability. While redistributing
    the Work or Derivative Works thereof, You may choose to offer,
    and charge a fee for, acceptance of support, warranty, indemnity,
    or other liability obligations and/or rights consistent with this
    License. However, in accepting such obligations, You may act only
    on Your own behalf and on Your sole responsibility, not on behalf
    of any other Contributor, and only if You agree to indemnify,
    defend, and hold each Contributor harmless for any liability
    incurred by, or claims asserted against, such Contributor by reason
    of your accepting any such warranty or additional liability.

 END OF TERMS AND CONDITIONS
```

### BSD-3-Clause

Applies to Go, golang.org/x/oauth2, golang.org/x/crypto, golang.org/x/net, golang.org/x/image and golang.org/x/text, which use this exact text, and to modernc.org/sqlite, fexpr and pflag with their own copyright lines (see the table above). In pflag's text the name in the last condition is Google Inc.; in modernc.org/sqlite's and fexpr's it is "the copyright holder".

```text
Copyright 2009 The Go Authors.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * Neither the name of Google LLC nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### 0BSD (tslib)

```text
Permission to use, copy, modify, and/or distribute this software for any
purpose with or without fee is hereby granted.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES WITH
REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY
AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY SPECIAL, DIRECT,
INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM
LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR
OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR
PERFORMANCE OF THIS SOFTWARE.
```
