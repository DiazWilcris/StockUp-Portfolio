using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using StockUp.App.Inventory;

internal static class SyncHttpDemo
{
    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("StockUp-SyncHttp-");
        try
        {
            await RunScenarioAsync(directory.FullName);
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static async Task RunScenarioAsync(string directory)
    {
        var product = InventoryStore.Products[0];
        var serverPath = Path.Combine(directory, "servidor.db");
        var ledger = new LocalSyncLedger(serverPath);
        ledger.Seed(product.Sku, product.Unit, 5);
        var windowsPath = Path.Combine(directory, "windows.db");
        var otherPath = Path.Combine(directory, "segundo-dispositivo.db");
        var openingId = Guid.NewGuid();
        var windows = new LocalSyncDevice(windowsPath, "windows-lab", openingId);
        var other = new LocalSyncDevice(otherPath, "segundo-lab", openingId);
        var windowsMovement = RecordExit(windowsPath, product, openingId, "4");
        var otherMovement = RecordExit(otherPath, product, openingId, "3");
        var first = windows.Pending().Single();
        var second = other.Pending().Single();
        Check(first.Id.ToString("D") == windowsMovement.Id && second.Id.ToString("D") == otherMovement.Id &&
              first.RecordedAt == windowsMovement.RecordedAt && second.Unit == otherMovement.Unit &&
              first.Note == windowsMovement.Note && first.Quantity == 4 && second.Quantity == 3,
            "Cada dispositivo recupera su salida de SQLite con el identificador y la carga original.");

        SyncResult applied;
        Uri stoppedAddress;
        await using (var app = LocalSyncApi.Build(ledger))
        {
            await app.StartAsync();
            stoppedAddress = new Uri(app.Urls.Single());
            Check(stoppedAddress.Host == "127.0.0.1", "La API ASP.NET Core escucha solo en el equipo local.");
            using var client = CreateClient(stoppedAddress, new DropResponseHandler());
            try
            {
                await windows.SendPendingAsync(client);
                throw new InvalidOperationException("La respuesta debió perderse antes de guardar el recibo.");
            }
            catch (HttpRequestException error) when (error.Message == DropResponseHandler.Message)
            {
                Check(windows.ReadAcknowledgements().Length == 0 && windows.Pending().Single() == first &&
                      ledger.Balance(product.Sku) == 1, "La respuesta perdida deja la salida pendiente en el cliente tras aplicarse en el servidor.");
            }

            using var database = new PlatformDatabase(serverPath);
            applied = ReadAppliedReceipt(database, first);
            await app.StopAsync();
        }

        using (var unreachable = CreateClient(stoppedAddress))
        {
            try
            {
                await other.SendPendingAsync(unreachable);
                throw new InvalidOperationException("El servidor detenido no debía responder.");
            }
            catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConnectionError)
            {
                Check(other.Pending().Single() == second && other.ReadAcknowledgements().Length == 0,
                    "Con la API detenida, el segundo dispositivo conserva su salida en la cola.");
            }
        }

        ledger = new LocalSyncLedger(serverPath);
        await using var restarted = LocalSyncApi.Build(ledger);
        await restarted.StartAsync();
        using var connected = CreateClient(new Uri(restarted.Urls.Single()));
        windows = new LocalSyncDevice(windowsPath, "windows-lab", openingId);
        await windows.SendPendingAsync(connected);
        var receipt = windows.ReadAcknowledgements().Single();
        Check(receipt.Id == first.Id && receipt.Result == applied && applied.Decision == SyncDecision.Applied &&
              ledger.Balance(product.Sku) == 1,
            "Tras reabrir cliente y servidor, el reintento devuelve el mismo recibo y mantiene el saldo.");
        await windows.SendPendingAsync(connected);
        Check(windows.Pending().Length == 0 && windows.ReadAcknowledgements().Length == 1,
            "El recibo persistido impide volver a incluir la salida en la cola.");

        await other.SendPendingAsync(connected);
        var conflict = other.ReadAcknowledgements().Single();
        Check(conflict.Id == second.Id && conflict.Result.Decision == SyncDecision.InsufficientStock && other.Pending().Length == 0 &&
              conflict.Result.Sequence > receipt.Result.Sequence && ledger.Balance(product.Sku) == 1 &&
              new InventoryStore(otherPath).Read(product).Movements.Any(movement => movement == otherMovement),
            "La segunda salida queda registrada para revisión y el saldo del servidor de prueba sigue en 1.");

        await CheckInvalidAndConflictingAsync(connected, serverPath, ledger, product, first, second, conflict);
    }

    private static async Task CheckInvalidAndConflictingAsync(HttpClient client, string path,
        LocalSyncLedger ledger, Product product, SyncOperation first, SyncOperation second, SyncAcknowledgement conflict)
    {
        var altered = first with { Quantity = first.Quantity - 1 };
        var unknownUnit = second with { Id = Guid.NewGuid(), Unit = null };
        using var database = new PlatformDatabase(path);
        var sameConflict = await PostAsync(client, second);
        var idConflict = await PostAsync(client, altered);
        var historical = await PostAsync(client, unknownUnit);
        Check(sameConflict == conflict && ReadPayload(database, second.Id) == second,
            "El reenvío de la salida retenida conserva su respuesta y sus datos originales.");
        Check(idConflict.Result.Decision == SyncDecision.IdConflict && ReadPayload(database, first.Id) == first &&
              JsonSerializer.Deserialize<SyncOperation>(database.Query(
                  "SELECT payload FROM sync_id_conflict WHERE operation_id = ?", first.Id.ToString("D")).Single()[0]) == altered,
            "El mismo ID con una cantidad distinta conserva ambas versiones sin aplicar la segunda.");
        Check(historical.Result.Decision == SyncDecision.IncompatibleUnit && ReadPayload(database, unknownUnit.Id) == unknownUnit,
            "Un movimiento histórico sin unidad se conserva para revisión sin asignarle una versión.");

        using var invalid = await client.PostAsJsonAsync(LabProtocol.MovementsPath, first with { Id = Guid.NewGuid(), Quantity = 0 });
        using var incompleteBody = new StringContent("""{"quantity":1}""", Encoding.UTF8, "application/json");
        using var incomplete = await client.PostAsync(LabProtocol.MovementsPath, incompleteBody);
        Check(invalid.StatusCode == HttpStatusCode.BadRequest && incomplete.StatusCode == HttpStatusCode.BadRequest &&
              database.Query("SELECT id FROM sync_receipt").Count == 3 && ledger.Balance(product.Sku) == 1,
            "Una cantidad inválida o una solicitud incompleta se rechaza sin crear recibos ni alterar el saldo.");
    }

    private static Movement RecordExit(string databasePath, Product product, Guid openingId, string amount)
    {
        var store = new InventoryStore(databasePath);
        store.Save(product, MovementKind.Entry, "5", openingId);
        return store.Save(product, MovementKind.Exit, amount, Guid.NewGuid(), "Salida ficticia de prueba");
    }

    private static SyncResult ReadAppliedReceipt(PlatformDatabase database, SyncOperation operation)
    {
        var row = database.Query("SELECT sequence, decision, balance_after FROM sync_receipt WHERE id = ?",
            operation.Id.ToString("D")).Single();
        return new SyncResult(Enum.Parse<SyncDecision>(row[1]), long.Parse(row[0]), long.Parse(row[2]));
    }

    private static SyncOperation? ReadPayload(PlatformDatabase database, Guid id) =>
        JsonSerializer.Deserialize<SyncOperation>(
            database.Query("SELECT payload FROM sync_receipt WHERE id = ?", id.ToString("D")).Single()[0]);

    private static async Task<SyncAcknowledgement> PostAsync(HttpClient client, SyncOperation operation)
    {
        using var response = await client.PostAsJsonAsync(LabProtocol.MovementsPath, operation);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SyncAcknowledgement>() ??
            throw new InvalidDataException("La API no devolvió un recibo.");
    }

    private static HttpClient CreateClient(Uri address, DelegatingHandler? observer = null)
    {
        var transport = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        if (observer is not null)
            observer.InnerHandler = transport;
        return new HttpClient((HttpMessageHandler?)observer ?? transport)
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    private sealed class DropResponseHandler : DelegatingHandler
    {
        internal const string Message = "Respuesta descartada antes de guardar el recibo.";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var response = await base.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            throw new HttpRequestException(Message);
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
        Console.WriteLine($"OK {description}");
    }
}
