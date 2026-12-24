using System.Text.Json;
using StockUp.App.Inventory;

internal static class SyncDemo
{
    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("StockUp-Sync-");
        try
        {
            var product = InventoryStore.Products[0];
            var windows = RecordOfflineExit(directory, product, "Windows simulado", 4);
            var android = RecordOfflineExit(directory, product, "Android simulado", 3);
            CheckOrder(Path.Combine(directory.FullName, "windows-first.db"), product, windows, android);
            CheckOrder(Path.Combine(directory.FullName, "android-first.db"), product, android, windows);
            await CheckConcurrentAsync(Path.Combine(directory.FullName, "concurrent.db"), product, windows, android);
            CheckRetryAndConflicts(Path.Combine(directory.FullName, "retries.db"), product, windows);
            CheckUnits(Path.Combine(directory.FullName, "units.db"), InventoryStore.Products[1], android);
            CheckRollback(Path.Combine(directory.FullName, "rollback.db"), product, windows);
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static SyncOperation RecordOfflineExit(DirectoryInfo directory, Product product, string device, int amount)
    {
        var path = Path.Combine(directory.FullName, $"{device}.db");
        var store = new InventoryStore(path);
        store.Save(product, MovementKind.Entry, "5", Guid.NewGuid());
        var original = store.Save(product, MovementKind.Exit, amount.ToString(), Guid.NewGuid());
        var local = new InventoryStore(path).Read(product);
        var persisted = local.Movements.Single(movement => movement.Id == original.Id);
        Check(persisted == original && !persisted.Held && local.Balance == 5 - amount,
            $"{device} conserva su propia salida y estimación local de {5 - amount}");
        return new SyncOperation(Guid.Parse(persisted.Id), device, product.Sku, persisted.Kind, persisted.Units,
            persisted.Unit, persisted.RecordedAt, persisted.Note);
    }

    private static void CheckOrder(string path, Product product, SyncOperation first, SyncOperation second)
    {
        var ledger = new LocalSyncLedger(path);
        ledger.Seed(product.Sku, product.Unit, 5);
        var accepted = ledger.Receive(first);
        var held = ledger.Receive(second);
        var expectedBalance = 5 - first.Quantity;
        var reopened = new LocalSyncLedger(path);
        Check(accepted.Decision == SyncDecision.Applied && accepted.BalanceAfter == expectedBalance &&
            held.Decision == SyncDecision.InsufficientStock && held.Sequence > accepted.Sequence &&
            reopened.Balance(product.Sku) == expectedBalance,
            $"Si llega primero {first.Device}, el saldo central simulado queda en {expectedBalance} y la otra salida se retiene");

        var compatibleEntry = first with { Id = Guid.NewGuid(), Kind = MovementKind.Entry, Quantity = 5 };
        reopened.Receive(compatibleEntry);
        using var database = new PlatformDatabase(path);
        var keptPayload = database.Query("SELECT payload FROM sync_receipt WHERE id = ?", second.Id.ToString("D")).Single()[0];
        Check(reopened.Receive(second) == held && reopened.Balance(product.Sku) == expectedBalance + 5 &&
            JsonSerializer.Deserialize<SyncOperation>(keptPayload) == second,
            "El reenvío de la salida retenida conserva su revisión y sus datos aunque después entre mercancía");
    }

    private static async Task CheckConcurrentAsync(string path, Product product, SyncOperation windows, SyncOperation android)
    {
        var ledger = new LocalSyncLedger(path);
        ledger.Seed(product.Sku, product.Unit, 5);
        var exits = await ReceiveTogetherAsync(ledger, windows, android);
        var applied = exits.Single(result => result.Decision == SyncDecision.Applied);
        var retained = exits.Single(result => result.Decision == SyncDecision.InsufficientStock);
        var balance = ledger.Balance(product.Sku);
        Check(applied.Sequence < retained.Sequence && balance is 1 or 2 && balance == applied.BalanceAfter,
            "Dos salidas concurrentes sobre el mismo saldo se serializan y solo una se aplica");

        var entry = windows with { Id = Guid.NewGuid(), Kind = MovementKind.Entry, Quantity = 2 };
        var retries = await ReceiveTogetherAsync(ledger, entry, entry);
        Check(retries[0].Decision == SyncDecision.Applied && retries[0] == retries[1] &&
            ledger.Balance(product.Sku) == balance + 2,
            "Dos envíos concurrentes del mismo movimiento devuelven un único recibo y un solo efecto");
    }

    private static async Task<SyncResult[]> ReceiveTogetherAsync(LocalSyncLedger ledger, SyncOperation first, SyncOperation second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SyncResult> SendAsync(SyncOperation operation)
        {
            await start.Task;
            return ledger.Receive(operation);
        }

        var sends = Task.WhenAll(SendAsync(first), SendAsync(second));
        start.SetResult();
        return await sends;
    }

    private static void CheckRetryAndConflicts(string path, Product product, SyncOperation source)
    {
        var ledger = new LocalSyncLedger(path);
        ledger.Seed(product.Sku, product.Unit, 5);
        var entry = source with { Kind = MovementKind.Entry, Quantity = 2 };
        var receipt = ledger.Receive(entry);
        var reopened = new LocalSyncLedger(path);
        Check(receipt.Decision == SyncDecision.Applied && receipt == reopened.Receive(entry) &&
            reopened.Balance(product.Sku) == 7,
            "Tras perder la respuesta y reabrir la base, el reintento devuelve el mismo recibo y aplica una sola entrada");

        var distinctEntry = entry with { Id = Guid.NewGuid() };
        Check(reopened.Receive(distinctEntry).Decision == SyncDecision.Applied && reopened.Balance(product.Sku) == 9,
            "Otra entrada válida con los mismos datos y otro identificador se aplica");

        var altered = entry with { Quantity = 8 };
        var conflict = reopened.Receive(altered);
        using var database = new PlatformDatabase(path);
        Check(conflict.Decision == SyncDecision.IdConflict && reopened.Receive(altered) == conflict &&
            reopened.Receive(entry) == receipt && reopened.Balance(product.Sku) == 9 &&
            database.Query("SELECT payload FROM sync_id_conflict WHERE operation_id = ?", entry.Id.ToString("D"))
                .Select(row => JsonSerializer.Deserialize<SyncOperation>(row[0])).Single() == altered,
            "El ID reutilizado con datos distintos conserva ambas versiones y registra una sola copia del conflicto");
    }

    private static void CheckUnits(string path, Product product, SyncOperation source)
    {
        var ledger = new LocalSyncLedger(path);
        ledger.Seed(product.Sku, product.Unit, 500);
        var operation = source with { Sku = product.Sku, Quantity = 125, Unit = product.Unit };
        MovementUnit?[] incompatible = [null, product.Unit with { Version = 2 }, product.Unit with { Precision = 1 }];
        foreach (var unit in incompatible)
        {
            var pending = operation with { Id = Guid.NewGuid(), Unit = unit };
            var result = ledger.Receive(pending);
            using var database = new PlatformDatabase(path);
            var payload = database.Query("SELECT payload FROM sync_receipt WHERE id = ?", pending.Id.ToString("D")).Single()[0];
            Check(result.Decision == SyncDecision.IncompatibleUnit && ledger.Balance(product.Sku) == 500 &&
                JsonSerializer.Deserialize<SyncOperation>(payload) == pending,
                $"Se conserva para revisión el movimiento con {DescribeUnit(unit)} sin alterar el saldo");
        }
        Check(ledger.Receive(operation with { Id = Guid.NewGuid() }).Decision == SyncDecision.Applied &&
            ledger.Balance(product.Sku) == 375, "La salida compatible de 1,25 kg deja un saldo simulado exacto de 3,75 kg");
    }

    private static void CheckRollback(string path, Product product, SyncOperation source)
    {
        var ledger = new LocalSyncLedger(path);
        ledger.Seed(product.Sku, product.Unit, 5);
        var operation = source with { Kind = MovementKind.Entry, Quantity = 2 };
        using var database = new PlatformDatabase(path);
        database.Execute("""
            CREATE TRIGGER sync_test_abort BEFORE INSERT ON sync_receipt
            BEGIN SELECT RAISE(ABORT, 'Fallo simulado al guardar el recibo'); END
            """);
        var failed = false;
        try
        {
            ledger.Receive(operation);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("Fallo simulado", StringComparison.Ordinal))
        {
            failed = true;
        }
        Check(failed && ledger.Balance(product.Sku) == 5 && database.Query("SELECT id FROM sync_receipt").Count == 0,
            "Un fallo al guardar el recibo revierte también el cambio de saldo");

        database.Execute("DROP TRIGGER sync_test_abort");
        var receipt = ledger.Receive(operation);
        Check(receipt.Decision == SyncDecision.Applied && ledger.Receive(operation) == receipt &&
            ledger.Balance(product.Sku) == 7 && database.Query("SELECT id FROM sync_receipt").Count == 1,
            "Después del fallo, el reintento guarda el saldo y un solo recibo");
    }

    private static string DescribeUnit(MovementUnit? unit) => unit is null
        ? "unidad histórica desconocida"
        : $"versión {unit.Version} y precisión {unit.Precision}";

    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
        Console.WriteLine($"OK {description}");
    }
}
