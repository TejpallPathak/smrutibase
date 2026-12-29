// The prebuilt `smrutibase` server: the SmrutiBase library with JavaScript hooks, as PocketBase's own main.go
// registers its jsvm and update plugins. The hooks flags (--hooksDir, --hooksWatch, --hooksPool) are read as main.go reads them.
using SmrutiBase;
using SmrutiBase.Jsvm;
using SmrutiBase.Server;

var app = new SmrutiApp(args);
UpdateCommand.Register(app);
try
{
    JsvmPlugin.MustRegister(app, JsvmConfig.FromCommandLine(app));
}
catch (JsvmPanicException panic)
{
    // Go prints a panic to stderr and exits with code 2 (its goroutine trace isn't reproduced).
    Console.Error.Write(panic.PanicText + "\n");
    return 2;
}
return await app.StartAsync();
