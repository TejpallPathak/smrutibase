using System.Text;
using SmrutiBase.Blob;
using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>
/// PocketBase's BindFilesystem for JavaScript (B9 phase 2 step 4): <c>$filesystem</c> (the s3 and local filesystems and
/// the file constructors), the values it hands out, and BindCore's <c>toString</c>, <c>toBytes</c> and
/// <c>readerToString</c>, on the port of PocketBase's tools/filesystem (<see cref="Filesystem"/>). Every value is a Go
/// struct object as goja shows a Go pointer: its exported fields are own enumerable accessors in the struct's order,
/// then its methods (each a function named "reflect.methodValueCall", bound to the value) sorted by name; it refuses
/// other properties. A Go method's error is thrown as a GoError; a Go method returning several values returns them
/// as an array.
/// </summary>
internal static class FilesystemBinds
{
    const string Pkg = "ganigeorgiev.com/pocketbase/pocketbase/tools/filesystem.";
    // router.DefaultMaxMemory: what toString, toBytes and readerToString read from a reader at most by default
    const long DefaultMaxMemory = 32 << 20;

    // ---- the types -------------------------------------------------------------------------------------------------

    // filesystem.File
    static readonly GoType FileType = new("File",
    [
        new("reader", (vm, s) => ReaderValue(vm, ((FileUpload)s).Reader), (vm, s, v) => SetReader(vm, (FileUpload)s, v)),
        new("name", (vm, s) => vm.NewString(((FileUpload)s).Name), (vm, s, v) => ((FileUpload)s).Name = Str(vm, v)),
        new("originalName", (vm, s) => vm.NewString(((FileUpload)s).OriginalName), (vm, s, v) => ((FileUpload)s).OriginalName = Str(vm, v)),
        new("size", (vm, s) => vm.ToJs(((FileUpload)s).Size), (vm, s, v) => ((FileUpload)s).Size = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("asMap", 0, (vm, s, _) =>
        {
            var f = (FileUpload)s;
            return vm.ToJs(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = f.Name,
                ["originalName"] = f.OriginalName,
                ["size"] = f.Size,
            });
        }),
    ]);

    // filesystem.BytesReader
    static readonly GoType BytesReaderType = new("BytesReader",
    [
        new("bytes", (vm, s) => ByteArray(vm, ((BytesFileReader)s).Bytes), (vm, s, v) =>
        {
            if (FieldBytes(vm, v) is { } b) ((BytesFileReader)s).Bytes = b;
        }),
    ],
    [
        new("open", 0, (vm, s, _) => vm.ToJs(new GoBytesReader(((BytesFileReader)s).Bytes))),
    ]);

    // filesystem.PathReader
    static readonly GoType PathReaderType = new("PathReader",
    [
        new("path", (vm, s) => vm.NewString(((PathFileReader)s).Path), (vm, s, v) => ((PathFileReader)s).Path = Str(vm, v)),
    ],
    [
        new("open", 0, (vm, s, _) =>
        {
            var path = ((PathFileReader)s).Path;
            return vm.ToJs(GoOs.OpenRead(path));
        }),
    ]);

    // filesystem.MultipartReader
    static readonly GoType MultipartReaderType = new("MultipartReader",
    [
        new("header", (vm, s) => ((MultipartFileReader)s).Header is { } h ? vm.ToJs(h) : JSValue.Null, (vm, s, v) =>
        {
            if (v.IsNullish) ((MultipartFileReader)s).Header = null!;
            else if (FileHeaderOf(vm, v) is { } h) ((MultipartFileReader)s).Header = h;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to *multipart.FileHeader");
        }),
    ],
    [
        new("open", 0, (vm, s, _) => vm.ToJs(OpenHeader(((MultipartFileReader)s).Header ?? throw new GoPanicException(NilPanic)))),
    ]);

    // multipart.FileHeader
    static readonly GoType FileHeaderType = new("FileHeader",
    [
        new("filename", (vm, s) => vm.NewString(((GoFileHeader)s).Filename), (vm, s, v) => ((GoFileHeader)s).Filename = Str(vm, v)),
        new("header", (vm, s) => vm.ToJs(new GoMimeHeaderView((GoFileHeader)s)), (vm, s, v) =>
        {
            if (v.IsNullish) ((GoFileHeader)s).Header = null;
            else if (MimeHeaderOf(vm, v) is { } map) ((GoFileHeader)s).Header = map;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to textproto.MIMEHeader");
        }),
        new("size", (vm, s) => vm.ToJs(((GoFileHeader)s).Size), (vm, s, v) => ((GoFileHeader)s).Size = SecurityBinds.GoInt64(vm, v)),
    ],
    [
        new("open", 0, (vm, s, _) => vm.ToJs(OpenHeader((GoFileHeader)s))),
    ]);

    // textproto.MIMEHeader: a map type with methods, shown as only its methods
    static readonly GoType MimeHeaderType = new("MIMEHeader", [],
    [
        new("add", 2, (vm, s, a) =>
        {
            var map = ((GoMimeHeaderView)s).Header.Header ?? throw new GoPanicException("assignment to entry in nil map");
            var key = GoHeader.CanonicalKey(JsConvert.String(vm, JsVm.Arg(a, 0)));
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(JsConvert.String(vm, JsVm.Arg(a, 1)));
            return JSValue.Undefined;
        }),
        new("del", 1, (vm, s, a) =>
        {
            ((GoMimeHeaderView)s).Header.Header?.Remove(GoHeader.CanonicalKey(JsConvert.String(vm, JsVm.Arg(a, 0))));
            return JSValue.Undefined;
        }),
        new("get", 1, (vm, s, a) =>
        {
            var map = ((GoMimeHeaderView)s).Header.Header;
            var key = GoHeader.CanonicalKey(JsConvert.String(vm, JsVm.Arg(a, 0)));
            return vm.NewString(map is not null && map.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : "");
        }),
        new("set", 2, (vm, s, a) =>
        {
            var map = ((GoMimeHeaderView)s).Header.Header ?? throw new GoPanicException("assignment to entry in nil map");
            map[GoHeader.CanonicalKey(JsConvert.String(vm, JsVm.Arg(a, 0)))] = [JsConvert.String(vm, JsVm.Arg(a, 1))];
            return JSValue.Undefined;
        }),
        new("values", 1, (vm, s, a) =>
        {
            var map = ((GoMimeHeaderView)s).Header.Header;
            var key = GoHeader.CanonicalKey(JsConvert.String(vm, JsVm.Arg(a, 0)));
            return map is not null && map.TryGetValue(key, out var list) ? vm.ToJs(list) : JSValue.Null;
        }),
    ]);

    // *bytes.Reader's methods, on the bytesReadSeekCloser and on its embedded reader
    static GoMethod[] BytesReaderMethods(Func<object, GoBytesReader> of, bool close)
    {
        var methods = new List<GoMethod>();
        if (close) methods.Add(new("close", 0, (_, _, _) => JSValue.Undefined));
        methods.AddRange(
        [
            new("len", 0, (vm, s, _) => vm.ToJs(of(s).GoLen())),
            new("read", 1, (vm, s, a) => JSValue.Number(of(s).GoRead(SecurityBinds.Bytes(vm, a, 0)))),
            new("readAt", 2, (vm, s, a) => JSValue.Number(of(s).GoReadAt(SecurityBinds.Bytes(vm, a, 0), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
            new("readByte", 0, (vm, s, _) => JSValue.Int32(of(s).GoReadByte())),
            new("readRune", 0, (vm, s, _) =>
            {
                var (rune, size) = of(s).GoReadRune();
                return vm.ToJs(new List<object?> { (long)rune, (long)size });
            }),
            new("reset", 1, (vm, s, a) =>
            {
                of(s).GoReset(SecurityBinds.Bytes(vm, a, 0));
                return JSValue.Undefined;
            }),
            new("seek", 2, (vm, s, a) => vm.ToJs(of(s).GoSeek(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
            new("size", 0, (vm, s, _) => vm.ToJs(of(s).GoSize())),
            new("unreadByte", 0, (_, s, _) =>
            {
                of(s).GoUnreadByte();
                return JSValue.Undefined;
            }),
            new("unreadRune", 0, (_, s, _) =>
            {
                of(s).GoUnreadRune();
                return JSValue.Undefined;
            }),
            new("writeTo", 1, (vm, s, a) => vm.ToJs(of(s).GoWriteTo(Writer(vm, a, 0)))),
        ]);
        return [.. methods];
    }

    // filesystem's bytesReadSeekCloser: the embedded *bytes.Reader and its methods, with Close
    static readonly GoType BytesReadSeekCloserType = new("bytesReadSeekCloser",
    [
        new("reader", (vm, s) => vm.ToJs(new GoBytesReaderView((GoBytesReader)s)), (vm, _, v) =>
            Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to *bytes.Reader")),
    ],
    BytesReaderMethods(s => (GoBytesReader)s, close: true));

    static readonly GoType BytesReaderViewType = new("bytes.Reader", [], BytesReaderMethods(s => ((GoBytesReaderView)s).Reader, close: false));

    // *io.SectionReader's methods, on the sectionReadCloser and on its embedded reader
    static GoMethod[] SectionReaderMethods(Func<object, GoSectionReader> of, bool close)
    {
        var methods = new List<GoMethod>();
        if (close) methods.Add(new("close", 0, (_, _, _) => JSValue.Undefined));
        methods.AddRange(
        [
            Later("io.SectionReader", "outer", 0),
            new("read", 1, (vm, s, a) => JSValue.Number(of(s).GoRead(SecurityBinds.Bytes(vm, a, 0)))),
            new("readAt", 2, (vm, s, a) => JSValue.Number(of(s).GoReadAt(SecurityBinds.Bytes(vm, a, 0), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
            new("seek", 2, (vm, s, a) => vm.ToJs(of(s).GoSeek(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1))))),
            new("size", 0, (vm, s, _) => vm.ToJs(of(s).GoSize())),
        ]);
        return [.. methods];
    }

    // mime/multipart's sectionReadCloser (an upload's Open): the embedded *io.SectionReader and a nil io.Closer
    static readonly GoType SectionReadCloserType = new("sectionReadCloser",
    [
        new("sectionReader", (vm, s) => vm.ToJs(new GoSectionReaderView((GoSectionReader)s)), (vm, _, v) =>
            Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to *io.SectionReader")),
        new("closer", (_, _) => JSValue.Null, (vm, _, v) =>
        {
            if (!v.IsNullish) Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to io.Closer");
        }),
    ],
    SectionReaderMethods(s => (GoSectionReader)s, close: true));

    static readonly GoType SectionReaderViewType = new("io.SectionReader", [], SectionReaderMethods(s => ((GoSectionReaderView)s).Reader, close: false));

    // blob.Reader
    static readonly GoType BlobReaderType = new("blob.Reader", [],
    [
        new("close", 0, (_, s, _) =>
        {
            ((BlobReader)s).CloseReader();
            return JSValue.Undefined;
        }),
        new("contentType", 0, (vm, s, _) => vm.NewString(((BlobReader)s).ContentType)),
        new("modTime", 0, (vm, s, _) => vm.ToJs(TimeOf(((BlobReader)s).ModTime, ((BlobReader)s).LocalTimes))),
        new("read", 1, (vm, s, a) =>
        {
            var buf = SecurityBinds.Bytes(vm, a, 0);
            var n = CoreBinds.WaitFor(((BlobReader)s).ReadAsync(buf.AsMemory()).AsTask());
            if (n == 0 && buf.Length > 0) throw new GoEofError();
            return JSValue.Number(n);
        }),
        new("seek", 2, (vm, s, a) =>
        {
            var r = (BlobReader)s;
            var whence = SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1));
            if (whence is < 0 or > 2) return vm.ToJs(r.Position);
            return vm.ToJs(r.Seek(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), (SeekOrigin)whence));
        }),
        new("size", 0, (vm, s, _) => vm.ToJs(((BlobReader)s).Size)),
        new("writeTo", 1, (vm, s, a) => vm.ToJs(CopyTo((BlobReader)s, Writer(vm, a, 0)))),
    ]);

    // blob.Writer
    static readonly GoType BlobWriterType = new("blob.Writer", [],
    [
        new("close", 0, (_, s, _) =>
        {
            CoreBinds.Wait(((BlobWriter)s).CloseAsync());
            return JSValue.Undefined;
        }),
        new("readFrom", 1, (vm, s, a) => vm.ToJs(CoreBinds.WaitFor(((BlobWriter)s).ReadFromAsync(Reader(vm, a, 0))))),
        new("write", 1, (vm, s, a) => JSValue.Number(CoreBinds.WaitFor(((BlobWriter)s).WriteAsync(SecurityBinds.Bytes(vm, a, 0)).AsTask()))),
    ]);

    // blob.Attributes
    static readonly GoType AttributesType = new("blob.Attributes",
    [
        new("cacheControl", (vm, s) => vm.NewString(((GoAttributesView)s).CacheControl), (vm, s, v) => ((GoAttributesView)s).CacheControl = Str(vm, v)),
        new("contentDisposition", (vm, s) => vm.NewString(((GoAttributesView)s).ContentDisposition), (vm, s, v) => ((GoAttributesView)s).ContentDisposition = Str(vm, v)),
        new("contentEncoding", (vm, s) => vm.NewString(((GoAttributesView)s).ContentEncoding), (vm, s, v) => ((GoAttributesView)s).ContentEncoding = Str(vm, v)),
        new("contentLanguage", (vm, s) => vm.NewString(((GoAttributesView)s).ContentLanguage), (vm, s, v) => ((GoAttributesView)s).ContentLanguage = Str(vm, v)),
        new("contentType", (vm, s) => vm.NewString(((GoAttributesView)s).ContentType), (vm, s, v) => ((GoAttributesView)s).ContentType = Str(vm, v)),
        new("metadata", (vm, s) => vm.ToJs(((GoAttributesView)s).Metadata ?? new Dictionary<string, string>()), (vm, s, v) =>
        {
            if (v.IsNullish) ((GoAttributesView)s).Metadata = null;
            else if (StringMapOf(vm, v) is { } map) ((GoAttributesView)s).Metadata = map;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]string");
        }),
        new("createTime", (vm, s) => vm.ToJs(((GoAttributesView)s).CreateTime), (vm, s, v) =>
        {
            if (vm.GetHost(v) is GoTime t) ((GoAttributesView)s).CreateTime = t;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to time.Time");
        }),
        new("modTime", (vm, s) => vm.ToJs(((GoAttributesView)s).ModTime), (vm, s, v) =>
        {
            if (vm.GetHost(v) is GoTime t) ((GoAttributesView)s).ModTime = t;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to time.Time");
        }),
        new("size", (vm, s) => vm.ToJs(((GoAttributesView)s).Size), (vm, s, v) => ((GoAttributesView)s).Size = SecurityBinds.GoInt64(vm, v)),
        new("md5", (vm, s) => ((GoAttributesView)s).Md5 is { } m ? ByteArray(vm, m) : JSValue.Null, (vm, s, v) =>
        {
            if (v.IsNullish) ((GoAttributesView)s).Md5 = null;
            else if (FieldBytes(vm, v) is { } b) ((GoAttributesView)s).Md5 = b;
        }),
        new("eTag", (vm, s) => vm.NewString(((GoAttributesView)s).ETag), (vm, s, v) => ((GoAttributesView)s).ETag = Str(vm, v)),
    ], []);

    // blob.ListObject
    static readonly GoType ListObjectType = new("blob.ListObject",
    [
        new("key", (vm, s) => vm.NewString(((GoListObjectView)s).Key), (vm, s, v) => ((GoListObjectView)s).Key = Str(vm, v)),
        new("modTime", (vm, s) => vm.ToJs(((GoListObjectView)s).ModTime), (vm, s, v) =>
        {
            if (vm.GetHost(v) is GoTime t) ((GoListObjectView)s).ModTime = t;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to time.Time");
        }),
        new("size", (vm, s) => vm.ToJs(((GoListObjectView)s).Size), (vm, s, v) => ((GoListObjectView)s).Size = SecurityBinds.GoInt64(vm, v)),
        new("md5", (vm, s) => ((GoListObjectView)s).Md5 is { } m ? ByteArray(vm, m) : JSValue.Null, (vm, s, v) =>
        {
            if (v.IsNullish) ((GoListObjectView)s).Md5 = null;
            else if (FieldBytes(vm, v) is { } b) ((GoListObjectView)s).Md5 = b;
        }),
        new("isDir", (vm, s) => JSValue.Bool(((GoListObjectView)s).IsDir), (vm, s, v) => ((GoListObjectView)s).IsDir = vm.ToBoolean(v)),
    ], []);

    // an error in a []error (deletePrefix's result)
    static readonly GoType ErrorValueType = new("error", [],
    [
        new("error", 0, (vm, s, _) => vm.NewString(((GoErrorValue)s).Text)),
    ]);

    // filesystem.System
    static readonly GoType SystemType = new("System", [],
    [
        new("attributes", 1, (vm, s, a) => vm.ToJs(AttributesOf(CoreBinds.WaitFor(Fs(s).AttributesAsync(Arg(vm, a, 0))), Fs(s).Driver is FileBlobDriver))),
        new("close", 0, (_, s, _) =>
        {
            Fs(s).Close();
            return JSValue.Undefined;
        }),
        new("copy", 2, (vm, s, a) =>
        {
            CoreBinds.Wait(Fs(s).CopyAsync(Arg(vm, a, 0), Arg(vm, a, 1)));
            return JSValue.Undefined;
        }),
        new("createThumb", 3, (vm, s, a) =>
        {
            CoreBinds.Wait(Fs(s).CreateThumbAsync(Arg(vm, a, 0), Arg(vm, a, 1), Arg(vm, a, 2)));
            return JSValue.Undefined;
        }),
        new("delete", 1, (vm, s, a) =>
        {
            CoreBinds.Wait(Fs(s).DeleteAsync(Arg(vm, a, 0)));
            return JSValue.Undefined;
        }),
        new("deletePrefix", 1, (vm, s, a) =>
            vm.ToJs(CoreBinds.WaitFor(Fs(s).DeletePrefixAsync(Arg(vm, a, 0))).ConvertAll(e => new GoErrorValue(e)))),
        new("exists", 1, (vm, s, a) => JSValue.Bool(CoreBinds.WaitFor(Fs(s).ExistsAsync(Arg(vm, a, 0))))),
        new("getFile", 1, (vm, s, a) => vm.ToJs(CoreBinds.WaitFor(Fs(s).GetReaderAsync(Arg(vm, a, 0))))),
        new("getReader", 1, (vm, s, a) => vm.ToJs(CoreBinds.WaitFor(Fs(s).GetReaderAsync(Arg(vm, a, 0))))),
        new("getReuploadableFile", 2, (vm, s, a) =>
            vm.ToJs(CoreBinds.WaitFor(Fs(s).GetReuploadableFileAsync(Arg(vm, a, 0), vm.ToBoolean(JsVm.Arg(a, 1)))))),
        new("isEmptyDir", 1, (vm, s, a) => JSValue.Bool(CoreBinds.WaitFor(Fs(s).IsEmptyDirAsync(Arg(vm, a, 0))))),
        new("list", 1, (vm, s, a) =>
        {
            var local = Fs(s).Driver is FileBlobDriver;
            return vm.ToJs(CoreBinds.WaitFor(Fs(s).ListAsync(Arg(vm, a, 0))).ConvertAll(o => new GoListObjectView
            {
                Key = o.Key,
                ModTime = TimeOf(o.ModTime, local),
                Size = o.Size,
                Md5 = o.MD5,
                IsDir = o.IsDir,
            }));
        }),
        new("newWriter", 2, (vm, s, a) => vm.ToJs(CoreBinds.WaitFor(Fs(s).NewWriterAsync(Arg(vm, a, 0), WriterOptions(vm, a, 1))))),
        new("onDelete", 0, (vm, s, _) => vm.ToJs(HookBinds.HookRef.Of("onDelete", Fs(s).OnDelete()))),
        new("onNewWriter", 0, (vm, s, _) => vm.ToJs(HookBinds.HookRef.Of("onNewWriter", Fs(s).OnNewWriter()))),
        new("serve", 4, (vm, s, a) =>
        {
            var res = JsVm.Arg(a, 0);
            var req = JsVm.Arg(a, 1);
            if (res.IsNullish) throw new GoPanicException(NilPanic);
            if (vm.GetHost(res) is not HttpBinds.ResponseView view)
                throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, res) + " to http.ResponseWriter");
            if (req.IsNullish) throw new GoPanicException(NilPanic);
            if (vm.GetHost(req) is not HttpBinds.HttpRequestView)
                throw SecurityBinds.Param(1, "could not convert " + SecurityBinds.GoString(vm, req) + " to *http.Request");
            CoreBinds.Wait(Fs(s).ServeAsync(view.Event.HttpContext, Arg(vm, a, 2), Arg(vm, a, 3)));
            return JSValue.Undefined;
        }),
        new("setContext", 1, (vm, s, a) =>
        {
            var v = JsVm.Arg(a, 0);
            if (!v.IsNullish) throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to context.Context");
            Fs(s).Context = default;
            return JSValue.Undefined;
        }),
        new("upload", 2, (vm, s, a) =>
        {
            CoreBinds.Wait(Fs(s).UploadAsync(SecurityBinds.Bytes(vm, a, 0), Arg(vm, a, 1)));
            return JSValue.Undefined;
        }),
        new("uploadFile", 2, (vm, s, a) =>
        {
            var v = JsVm.Arg(a, 0);
            if (v.IsNullish) throw new GoPanicException(NilPanic);
            if (vm.GetHost(v) is not FileUpload file)
                throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to *filesystem.File");
            if (file.Reader is null) throw new GoPanicException(NilPanic);
            CoreBinds.Wait(Fs(s).UploadFileAsync(file, Arg(vm, a, 1)));
            return JSValue.Undefined;
        }),
        new("uploadMultipart", 2, (vm, s, a) =>
        {
            var v = JsVm.Arg(a, 0);
            if (v.IsNullish) throw new GoPanicException(NilPanic);
            var fh = FileHeaderOf(vm, v) ?? throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to multipart.FileHeader");
            CoreBinds.Wait(Fs(s).UploadMultipartAsync(fh, Arg(vm, a, 1)));
            return JSValue.Undefined;
        }),
    ]);

    // the hooks' events; the file key may be changed, and the options are the ones the writer is made with
    static readonly JsClass<FilesystemDeleteEvent> DeleteEventClass = new JsClass<FilesystemDeleteEvent>("DeleteEvent", CoreBinds.EventClass)
        .Value("filesystem", e => e.Filesystem)
        .Value("fileKey", e => e.FileKey, (e, v) => e.FileKey = GoCast.ToString(v));

    static readonly JsClass<FilesystemNewWriterEvent> NewWriterEventClass = new JsClass<FilesystemNewWriterEvent>("NewWriterEvent", CoreBinds.EventClass)
        .Value("filesystem", e => e.Filesystem)
        .Value("fileKey", e => e.FileKey, (e, v) => e.FileKey = GoCast.ToString(v))
        .Property("options", (vm, e) => vm.ToJs(e.Options), (vm, e, v) => e.Options = vm.GetHost(v) as BlobWriterOptions ?? WriterOptions(vm, [v], 0))
        .Value("writer", e => e.Writer, (e, v) => e.Writer = v as BlobWriter);

    // blob.WriterOptions
    static readonly GoType WriterOptionsType = new("blob.WriterOptions",
    [
        new("bufferSize", (_, s) => JSValue.Int32(((BlobWriterOptions)s).BufferSize), (vm, s, v) => ((BlobWriterOptions)s).BufferSize = (int)SecurityBinds.GoInt64(vm, v)),
        new("maxConcurrency", (_, s) => JSValue.Int32(((BlobWriterOptions)s).MaxConcurrency), (vm, s, v) => ((BlobWriterOptions)s).MaxConcurrency = (int)SecurityBinds.GoInt64(vm, v)),
        Text("cacheControl", o => o.CacheControl, (o, v) => o.CacheControl = v),
        Text("contentDisposition", o => o.ContentDisposition, (o, v) => o.ContentDisposition = v),
        Text("contentEncoding", o => o.ContentEncoding, (o, v) => o.ContentEncoding = v),
        Text("contentLanguage", o => o.ContentLanguage, (o, v) => o.ContentLanguage = v),
        Text("contentType", o => o.ContentType, (o, v) => o.ContentType = v),
        new("disableContentTypeDetection", (_, s) => JSValue.Bool(((BlobWriterOptions)s).DisableContentTypeDetection),
            (vm, s, v) => ((BlobWriterOptions)s).DisableContentTypeDetection = vm.ToBoolean(v)),
        new("contentMD5", (vm, s) => ByteArray(vm, ((BlobWriterOptions)s).ContentMD5 ?? []), (vm, s, v) =>
        {
            if (v.IsNullish) ((BlobWriterOptions)s).ContentMD5 = null;
            else if (FieldBytes(vm, v) is { } b) ((BlobWriterOptions)s).ContentMD5 = b;
        }),
        new("metadata", (vm, s) => MailBinds.NewMapView(JsRuntime.Of(vm), ((BlobWriterOptions)s).Metadata ??= new(StringComparer.Ordinal)), (vm, s, v) =>
        {
            if (JsConvert.Export(vm, v) is Dictionary<string, object?> map)
                ((BlobWriterOptions)s).Metadata = map.ToDictionary(p => p.Key, p => GoCast.ToString(p.Value), StringComparer.Ordinal);
            else if (v.IsNullish) ((BlobWriterOptions)s).Metadata = null;
            else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]string");
        }),
    ], []);

    static GoField Text(string name, Func<BlobWriterOptions, string> get, Action<BlobWriterOptions, string> set) =>
        new(name, (vm, s) => vm.NewString(get((BlobWriterOptions)s)), (vm, s, v) => set((BlobWriterOptions)s, Str(vm, v)));

    static readonly JsClass<BlobWriterOptions> WriterOptionsClass = Struct<BlobWriterOptions>(WriterOptionsType);

    internal static readonly JsClass<FileUpload> FileClass = Struct<FileUpload>(FileType);
    static readonly JsClass<BytesFileReader> BytesReaderClass = Struct<BytesFileReader>(BytesReaderType);
    static readonly JsClass<PathFileReader> PathReaderClass = Struct<PathFileReader>(PathReaderType);
    static readonly JsClass<MultipartFileReader> MultipartReaderClass = Struct<MultipartFileReader>(MultipartReaderType);
    static readonly JsClass<GoFileHeader> FileHeaderClass = Struct<GoFileHeader>(FileHeaderType);
    static readonly JsClass<GoMimeHeaderView> MimeHeaderClass = Struct<GoMimeHeaderView>(MimeHeaderType);
    static readonly JsClass<GoBytesReader> BytesReadSeekCloserClass = Struct<GoBytesReader>(BytesReadSeekCloserType);
    static readonly JsClass<GoBytesReaderView> BytesReaderViewClass = Struct<GoBytesReaderView>(BytesReaderViewType);
    static readonly JsClass<GoSectionReader> SectionReadCloserClass = Struct<GoSectionReader>(SectionReadCloserType);
    static readonly JsClass<GoSectionReaderView> SectionReaderViewClass = Struct<GoSectionReaderView>(SectionReaderViewType);
    static readonly JsClass<BlobReader> BlobReaderClass = Struct<BlobReader>(BlobReaderType);
    static readonly JsClass<BlobWriter> BlobWriterClass = Struct<BlobWriter>(BlobWriterType);
    static readonly JsClass<GoAttributesView> AttributesClass = Struct<GoAttributesView>(AttributesType);
    static readonly JsClass<GoListObjectView> ListObjectClass = Struct<GoListObjectView>(ListObjectType);
    static readonly JsClass<Filesystem> SystemClass = Struct<Filesystem>(SystemType);

    // an error value's String(): goja shows a Go error with its Error() text
    static readonly JsClass<GoErrorValue> ErrorValueClass = Struct<GoErrorValue>(ErrorValueType).Stringer(e => e.Text);

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(FileClass);
        GC.KeepAlive(DeleteEventClass);
        GC.KeepAlive(NewWriterEventClass);
        GC.KeepAlive(WriterOptionsClass);
        GC.KeepAlive(BytesReaderClass);
        GC.KeepAlive(PathReaderClass);
        GC.KeepAlive(MultipartReaderClass);
        GC.KeepAlive(FileHeaderClass);
        GC.KeepAlive(MimeHeaderClass);
        GC.KeepAlive(BytesReadSeekCloserClass);
        GC.KeepAlive(BytesReaderViewClass);
        GC.KeepAlive(SectionReadCloserClass);
        GC.KeepAlive(SectionReaderViewClass);
        GC.KeepAlive(BlobReaderClass);
        GC.KeepAlive(BlobWriterClass);
        GC.KeepAlive(AttributesClass);
        GC.KeepAlive(ListObjectClass);
        GC.KeepAlive(SystemClass);
        GC.KeepAlive(ErrorValueClass);
    }

    // ---- the globals -------------------------------------------------------------------------------------------------

    /// <summary>PocketBase's BindFilesystem (<c>$filesystem</c>) and BindCore's <c>readerToString</c>, <c>toBytes</c> and <c>toString</c>.</summary>
    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        rt.SetGlobal("readerToString", vm.NewFunction("readerToString", 2, (v, _, a) =>
            v.NewString(Encoding.UTF8.GetString(ReadAll(Reader(v, a, 0), SecurityBinds.GoInt64(v, JsVm.Arg(a, 1)))))));
        rt.SetGlobal("toBytes", vm.NewFunction("toBytes", 2, (v, _, a) => ByteArray(v, ToBytes(v, JsVm.Arg(a, 0), SecurityBinds.GoInt64(v, JsVm.Arg(a, 1))))));
        rt.SetGlobal("toString", vm.NewFunction("toString", 2, (v, _, a) => v.NewString(ToText(v, JsVm.Arg(a, 0), SecurityBinds.GoInt64(v, JsVm.Arg(a, 1))))));

        var fs = vm.NewObject();
        try
        {
            // in BindFilesystem's order
            vm.Define(fs, "s3", vm.NewFunction(Pkg + "NewS3", 6, (v, _, a) => v.ToJs(Filesystem.NewS3(
                Arg(v, a, 0), Arg(v, a, 1), Arg(v, a, 2), Arg(v, a, 3), Arg(v, a, 4), v.ToBoolean(JsVm.Arg(a, 5))))));
            vm.Define(fs, "local", vm.NewFunction(Pkg + "NewLocal", 1, (v, _, a) => v.ToJs(Filesystem.NewLocal(Arg(v, a, 0)))));
            vm.Define(fs, "fileFromPath", vm.NewFunction(Pkg + "NewFileFromPath", 1, (v, _, a) => v.ToJs(FileUpload.FromPathGo(Arg(v, a, 0)))));
            vm.Define(fs, "fileFromBytes", vm.NewFunction(Pkg + "NewFileFromBytes", 2, (v, _, a) =>
                v.ToJs(FileUpload.FromBytesGo(SecurityBinds.Bytes(v, a, 0), Arg(v, a, 1)))));
            vm.Define(fs, "fileFromMultipart", vm.NewFunction(Pkg + "NewFileFromMultipart", 1, (v, _, a) =>
            {
                var arg = JsVm.Arg(a, 0);
                if (arg.IsNullish) throw new GoPanicException(NilPanic);
                var fh = FileHeaderOf(v, arg) ?? throw SecurityBinds.Param(0, "could not convert " + SecurityBinds.GoString(v, arg) + " to multipart.FileHeader");
                return v.ToJs(FileUpload.FromMultipart(fh));
            }));
            vm.Define(fs, "fileFromURL", vm.NewFunction("ganigeorgiev.com/pocketbase/pocketbase/plugins/jsvm.BindFilesystem.func1", 2, (v, _, a) =>
            {
                var timeout = SecurityBinds.GoInt64(v, JsVm.Arg(a, 1));
                if (timeout == 0) timeout = 120;
                return v.ToJs(FileFromUrl(Arg(v, a, 0), timeout));
            }));
        }
        catch
        {
            vm.Free(fs);
            throw;
        }
        rt.SetGlobal("$filesystem", fs);
    }

    // filesystem.NewFileFromURL: a GET with Go's client, a status outside 200-399 refused, the body as a file named
    // after path.Base of the URL.
    static FileUpload FileFromUrl(string url, long seconds)
    {
        // context.WithTimeout: a negative timeout is already expired
        using var cts = new CancellationTokenSource(seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(seconds, int.MaxValue / 1000)));
        var req = GoHttpClient.NewRequest("GET", GoStr.FromText(url), []);
        var res = CoreBinds.WaitFor(GoHttpClient.DoAsync(req, cts.Token));
        if (res.StatusCode is < 200 or > 399)
            throw new GoNetError(GoStr.FromText("failed to download url " + url + " (" + res.StatusCode + ")"));
        var body = CoreBinds.WaitFor(res.ReadBodyAsync(cts.Token));
        return FileUpload.FromBytesGo(body, Filesystem.GoPathBase(url));
    }

    // ---- toString, toBytes, readerToString -------------------------------------------------------------------------

    // io.ReadAll(io.LimitReader(r, max)), max 0 meaning router.DefaultMaxMemory; a read error is thrown.
    static byte[] ReadAll(Stream r, long max)
    {
        if (max == 0) max = DefaultMaxMemory;
        var ms = new MemoryStream();
        var buf = new byte[512];
        while (max > 0)
        {
            var n = r.Read(buf, 0, (int)Math.Min(buf.Length, max));
            if (n == 0) break;
            ms.Write(buf, 0, n);
            max -= n;
        }
        return ms.ToArray();
    }

    // toString: a reader read; otherwise cast.ToStringE of the exported value, or its JSON (json.Deterministic), or "".
    static string ToText(JsVm vm, JSValue v, long max)
    {
        if (vm.GetHost(v) is Stream r) return Encoding.UTF8.GetString(ReadAll(r, max));
        var x = Exported(vm, v);
        if (GoCast.TryToString(x, out var s)) return s;
        return Json(x) ?? "";
    }

    // toBytes: nil, a string, bytes, a JSONRaw or a reader as they are; otherwise cast.ToUint8SliceE, cast.ToStringE,
    // then the value's JSON (json.Deterministic), or no bytes.
    static byte[] ToBytes(JsVm vm, JSValue v, long max)
    {
        if (vm.GetHost(v) is Stream r) return ReadAll(r, max);
        var x = Exported(vm, v);
        switch (x)
        {
            case null: return [];
            case string str: return Encoding.UTF8.GetBytes(str);
            case byte[] b: return b;
            case GoJsonRaw raw: return Encoding.UTF8.GetBytes(raw.ToString());
        }
        if (x is List<object?> list && Uint8Slice(list) is { } slice) return slice;
        if (GoCast.TryToString(x, out var s)) return Encoding.UTF8.GetBytes(s);
        return Json(x) is { } json ? Encoding.UTF8.GetBytes(json) : [];
    }

    // goja's Export as an `any` argument: a symbol as its description; an ArrayBuffer as a goja.ArrayBuffer, which
    // cast and Go's JSON can't use (here a value of its own).
    static object? Exported(JsVm vm, JSValue v)
    {
        if (v.IsSymbol)
        {
            var description = vm.Get(v, "description");
            try
            {
                return description.IsUndefined ? "" : vm.ToNetString(description);
            }
            finally
            {
                vm.Free(description);
            }
        }
        if (vm.IsArrayBuffer(v)) return ArrayBufferValue.Instance;
        return JsConvert.ExportMarkingFunctions(vm, v);
    }

    sealed class ArrayBufferValue
    {
        public static readonly ArrayBufferValue Instance = new();
    }

    // json.Marshal(v, json.Deterministic(true)); null when Go can't write the value
    static string? Json(object? x) =>
        x is ArrayBufferValue ? null : GoJsonWriter.TryMarshal(x, CoreBinds.GoFuncType, JsonValue, out _);

    // what Go's JSON sees of a filesystem value: a File's tagged fields, a reader's exported fields
    static object? JsonValue(object? v) => v switch
    {
        FileUpload f => new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = f.Name, ["originalName"] = f.OriginalName, ["size"] = f.Size },
        BytesFileReader b => new Dictionary<string, object?>(StringComparer.Ordinal) { ["Bytes"] = b.Bytes },
        PathFileReader p => new Dictionary<string, object?>(StringComparer.Ordinal) { ["Path"] = p.Path },
        ArrayBufferValue => null,
        _ => v,
    };

    // cast.ToUint8SliceE of a []any: each item through cast.ToUint8E (Go's uint8 conversion keeps the low 8 bits); null
    // when an item can't be converted
    static byte[]? Uint8Slice(List<object?> list)
    {
        var r = new byte[list.Count];
        for (var i = 0; i < list.Count; i++)
        {
            switch (GoCast.Plain(list[i]))
            {
                case null: r[i] = 0; break;
                case bool b: r[i] = b ? (byte)1 : (byte)0; break;
                case long l when l >= 0: r[i] = unchecked((byte)l); break;
                case double d when d >= 0: r[i] = unchecked((byte)(d < 9.2233720368547758E18 ? (long)d : 0)); break;
                case string s:
                    if (ParseUint(s) is not { } u) return null;
                    r[i] = unchecked((byte)u);
                    break;
                default: return null;
            }
        }
        return r;
    }

    // cast's parseUint: strconv.ParseUint(strings.TrimLeft(trimDecimal(s), "+"), 0, 0); "" is 0
    static ulong? ParseUint(string s)
    {
        if (s.Length == 0) return 0;
        if (s.Contains('.'))
        {
            var m = System.Text.RegularExpressions.Regex.Match(s, "^([-+]?[0-9]*)\\.[0-9]*\\z");
            if (m.Success)
            {
                s = m.Groups[1].Value;
                s = s switch { "-" or "+" => s + "0", "" => "0", _ => s };
            }
        }
        s = s.TrimStart('+');
        if (s.StartsWith('-')) return null;
        return GoCast.ParseInt(s) is { } n and >= 0 ? (ulong)n : null;
    }

    // ---- conversions -----------------------------------------------------------------------------------------------

    static Filesystem Fs(object s) => (Filesystem)s;

    // a string parameter
    static string Arg(JsVm vm, ReadOnlySpan<JSValue> a, int index) => JsConvert.String(vm, JsVm.Arg(a, index));

    // A Go string field's value: nullish is "", a symbol its description, anything else String(value).
    internal static string Str(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return "";
        if (v.IsSymbol) return Exported(vm, v) as string ?? "";
        return vm.ToNetString(v);
    }

    // A []byte as goja shows it: an array of numbers that goes back to Go as the []byte.
    internal static JSValue ByteArray(JsVm vm, byte[] bytes) => vm.NewByteSlice(bytes);

    // A []byte field's new value; null (after Fail) when it can't be converted.
    internal static byte[]? FieldBytes(JsVm vm, JSValue v)
    {
        try
        {
            return SecurityBinds.Bytes(vm, [v], 0);
        }
        catch (JsErrorException e)
        {
            const string Prefix = "could not convert function call parameter 0: ";
            Fail(vm, e.Message.StartsWith(Prefix, StringComparison.Ordinal) ? e.Message[Prefix.Length..] : e.Message);
            return null;
        }
    }

    // goja's objectGoReflect._put: a value of the wrong type is a TypeError in strict code and ignored otherwise.
    internal static void Fail(JsVm vm, string message)
    {
        if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "Go struct conversion error: " + message);
    }

    // a File's reader: nil, the opening function of a reuploadable file (goja shows a Go func as a function that
    // calls it), or the reader's object
    static JSValue ReaderValue(JsVm vm, FileReader? r) => r switch
    {
        null => JSValue.Null,
        OpenFuncFileReader open => vm.NewFunction(Pkg + "(*System).GetReuploadableFile.func1", 0, (v, _, _) => v.ToJs(open.Open())),
        _ => vm.ToJs(r),
    };

    static void SetReader(JsVm vm, FileUpload f, JSValue v)
    {
        if (v.IsNullish) f.Reader = null!;
        else if (vm.GetHost(v) is FileReader r) f.Reader = r;
        else Fail(vm, "could not convert " + SecurityBinds.GoString(vm, v) + " to filesystem.FileReader");
    }

    // A *multipart.FileHeader argument: the object one stands for, or one made from a plain object's fields (goja
    // matches the JavaScript names filename, header and size); null for anything else.
    static GoFileHeader? FileHeaderOf(JsVm vm, JSValue v)
    {
        if (!v.IsObject) return null;
        var host = vm.GetHost(v);
        if (host is GoFileHeader h) return h;
        if (host is not null || vm.IsFunction(v)) return null;
        var fh = new GoFileHeader(null, "", 0);
        foreach (var key in vm.Keys(v))
        {
            var item = vm.Get(v, key);
            try
            {
                switch (key)
                {
                    case "filename":
                        fh.Filename = Str(vm, item);
                        break;
                    case "size":
                        fh.Size = SecurityBinds.GoInt64(vm, item);
                        break;
                    case "header":
                        fh.Header = item.IsNullish ? null : MimeHeaderOf(vm, item);
                        break;
                }
            }
            finally
            {
                vm.Free(item);
            }
        }
        return fh;
    }

    // a textproto.MIMEHeader from an object of string arrays (keys as given, not made canonical, as goja copies a map)
    static Dictionary<string, List<string>>? MimeHeaderOf(JsVm vm, JSValue v)
    {
        if (vm.GetHost(v) is GoMimeHeaderView view) return view.Header.Header;
        if (JsConvert.Export(vm, v) is not Dictionary<string, object?> map) return null;
        var r = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (k, item) in map)
        {
            switch (item)
            {
                case null: r[k] = []; break;
                case List<object?> list: r[k] = list.ConvertAll(GoCast.ToString); break;
                default: return null;
            }
        }
        return r;
    }

    // a map[string]string from an object
    static Dictionary<string, string>? StringMapOf(JsVm vm, JSValue v)
    {
        if (JsConvert.Export(vm, v) is not Dictionary<string, object?> map) return null;
        var r = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, item) in map) r[k] = GoCast.ToString(item);
        return r;
    }

    // FileHeader.Open: an upload's content as a sectionReadCloser, or os.Open of the (empty) temporary file name
    internal static Stream OpenHeader(GoFileHeader fh)
    {
        if (fh.Content is { } content)
        {
            var stream = content.OpenReadStream();
            return new GoSectionReader(stream, stream.Length);
        }
        return GoOs.OpenRead("");
    }

    // an io.Reader argument: nil panics (io.ReadAll on a nil reader), anything that isn't a reader is a TypeError
    internal static Stream Reader(JsVm vm, ReadOnlySpan<JSValue> a, int index)
    {
        var v = JsVm.Arg(a, index);
        if (v.IsNullish) throw new GoPanicException(NilPanic);
        if (vm.GetHost(v) is Stream s) return s;
        throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to io.Reader");
    }

    // an io.Writer argument: an *os.File, a blob.Writer or the response
    internal static Func<ReadOnlyMemory<byte>, int> Writer(JsVm vm, ReadOnlySpan<JSValue> a, int index)
    {
        var v = JsVm.Arg(a, index);
        if (v.IsNullish) throw new GoPanicException(NilPanic);
        switch (vm.GetHost(v))
        {
            case GoFile f:
                return b => f.GoWrite(b.Span);
            case BlobWriter w:
                return b => CoreBinds.WaitFor(w.WriteAsync(b).AsTask());
            case HttpBinds.ResponseView r:
                return b =>
                {
                    CoreBinds.Wait(r.Event.WriteRaw(b));
                    return b.Length;
                };
        }
        throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to io.Writer");
    }

    // io.Copy from a reader to a writer (WriteTo): the count copied
    internal static long CopyTo(Stream r, Func<ReadOnlyMemory<byte>, int> write)
    {
        var buf = new byte[32 * 1024];
        long total = 0;
        while (true)
        {
            var n = r.Read(buf, 0, buf.Length);
            if (n == 0) return total;
            var m = write(buf.AsMemory(0, n));
            total += m;
            if (m != n) throw new GoNetError("short write");
        }
    }

    // a *blob.WriterOptions argument: nil, or a plain object's fields
    static BlobWriterOptions? WriterOptions(JsVm vm, ReadOnlySpan<JSValue> a, int index)
    {
        var v = JsVm.Arg(a, index);
        if (v.IsNullish) return null;
        if (!v.IsObject || vm.GetHost(v) is not null || vm.IsFunction(v))
            throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to blob.WriterOptions");
        var opts = new BlobWriterOptions();
        if (JsConvert.Export(vm, v) is not Dictionary<string, object?> map) return opts;
        foreach (var (k, item) in map)
        {
            switch (k)
            {
                case "bufferSize": opts.BufferSize = (int)GoCast.ToInt64(item); break;
                case "maxConcurrency": opts.MaxConcurrency = (int)GoCast.ToInt64(item); break;
                case "cacheControl": opts.CacheControl = GoCast.ToString(item); break;
                case "contentDisposition": opts.ContentDisposition = GoCast.ToString(item); break;
                case "contentEncoding": opts.ContentEncoding = GoCast.ToString(item); break;
                case "contentLanguage": opts.ContentLanguage = GoCast.ToString(item); break;
                case "contentType": opts.ContentType = GoCast.ToString(item); break;
                case "disableContentTypeDetection": opts.DisableContentTypeDetection = GoCast.ToBool(item); break;
                case "contentMD5":
                    opts.ContentMD5 = item switch
                    {
                        byte[] b => b,
                        List<object?> list => [.. list.Select(x => unchecked((byte)GoCast.ToInt64(x)))],
                        string s => Encoding.UTF8.GetBytes(s),
                        _ => null,
                    };
                    break;
                case "metadata":
                    if (item is Dictionary<string, object?> md)
                    {
                        opts.Metadata = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var (mk, mv) in md) opts.Metadata[mk] = GoCast.ToString(mv);
                    }
                    break;
            }
        }
        return opts;
    }

    // blob.Attributes as a script's copy, with the local driver's times in the local zone (os.Stat's)
    static GoAttributesView AttributesOf(BlobAttributes a, bool local) => new()
    {
        CacheControl = a.CacheControl,
        ContentDisposition = a.ContentDisposition,
        ContentEncoding = a.ContentEncoding,
        ContentLanguage = a.ContentLanguage,
        ContentType = a.ContentType,
        Metadata = a.Metadata,
        CreateTime = TimeOf(a.CreateTime, local),
        ModTime = TimeOf(a.ModTime, local),
        Size = a.Size,
        Md5 = a.MD5,
        ETag = a.ETag,
    };

    // a blob time as Go's time.Time: the zero time in UTC, a local file's times in the local zone, S3's in UTC
    static GoTime TimeOf(DateTime utc, bool local)
    {
        var t = GoInstant.From(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return t.IsZero || !local ? GoTime.Utc(t) : GoTime.Local(t);
    }
}
