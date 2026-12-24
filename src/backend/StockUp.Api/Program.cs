using StockUp.Api;
using StockUp.Domain;
using StockUp.Infrastructure;

if (args is not ["--lab"] || !OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Ejecuta StockUp.Api en Windows con --lab para iniciar un ensayo local con datos ficticios.");
    return 1;
}

var session = Guid.NewGuid().ToString("N");
var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"StockUp-ApiLab-{session}"));
var ledger = new LocalSyncLedger(Path.Combine(directory.FullName, "servidor.db"), includeAndroid: true);
ledger.Seed("000125", new MovementUnit("bolsa", 1, 0), 5);
ledger.Seed("000126", new MovementUnit("kg", 1, 2), 0);
ledger.Seed("000127", new MovementUnit("unidad", 1, 0), 0);
ledger.Seed("000128", new MovementUnit("unidad", 1, 0), 0);

await using var app = LocalSyncApi.Build(ledger, session, LabReviewCredentials.Load(directory.FullName));
await app.StartAsync();
Console.WriteLine($"API local lista en {app.Urls.Single()}");
Console.WriteLine($"Sesión ficticia en {directory.FullName}");
await app.WaitForShutdownAsync();
return 0;
