using StockUp.App.Inventory;

namespace StockUp.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder().UseMauiApp<App>();
        builder.Services.AddMauiBlazorWebView();

        SyncLabSession lab;
#if STOCKUP_ANDROID_SYNC_LAB
        var files = global::Android.App.Application.Context.FilesDir!.AbsolutePath;
        var configuration = File.ReadAllLines(Path.Combine(files, "sync-lab.txt"));
        if (configuration.Length != 2 || !int.TryParse(configuration[1], out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("Falta la configuración privada de la prueba por USB.");
        var sessionId = SyncLabSession.ParseId(configuration[0]);
        lab = new SyncLabSession(sessionId, files, port, new DeviceLabSessionStorage(sessionId));
        Directory.CreateDirectory(lab.DirectoryPath);
        var trialStore = new InventoryStore(lab.DatabasePath);
        trialStore.Save(InventoryStore.Products[0], MovementKind.Entry, "5", SyncLabSession.OpeningMovementId,
            "Saldo inicial de la prueba local");
        global::Android.Webkit.WebView.SetWebContentsDebuggingEnabled(true);
        builder.Services.AddSingleton(trialStore);
#else
        var sessionId = Guid.Empty;
        var useDemoAdministrator = false;
#if WINDOWS
        if (Environment.GetEnvironmentVariable(SyncLabSession.EnvironmentKey) is { } sessionValue)
        {
            sessionId = SyncLabSession.ParseId(sessionValue);
            useDemoAdministrator = Environment.GetEnvironmentVariable(SyncLabSession.DemoSignInEnvironmentKey) == "1";
        }
#endif
        lab = new SyncLabSession(sessionId,
            sessionStorage: sessionId == Guid.Empty ? null : new DeviceLabSessionStorage(sessionId),
            useDemoAdministrator: useDemoAdministrator);
        builder.Services.AddSingleton(_ => new InventoryStore(lab.Enabled
            ? lab.DatabasePath
            : Path.Combine(FileSystem.AppDataDirectory, "stockup-phase0.db")));
        if (lab.Enabled)
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(lab.DirectoryPath, "webview"));
#endif
        builder.Services.AddSingleton(lab);
        return builder.Build();
    }
}
