using System.Net.Http.Json;
using System.Security.Cryptography;
using StockUp.App.Inventory;

internal static class BackupRestoreDemo
{
    internal static void RestorePairedFixture(Guid session)
    {
        var lab = new SyncLabSession(session);
        var input = Path.Combine(lab.DirectoryPath, "recovery-input");
        var output = Path.Combine(lab.DirectoryPath, "recovery-output");
        var archive = Path.Combine(lab.DirectoryPath, "paired-recovery-" + Guid.NewGuid().ToString("N") + ".stockbackup");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            LabSyncBackup.Capture(input, archive, key);
            LabSyncBackup.Restore(archive, output, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            File.Delete(archive);
        }
        Console.WriteLine("OK Copia cifrada de la sesión real de prueba restaurada en otro directorio.");
    }

    internal static async Task RunAsync()
    {
        var workspace = Directory.CreateTempSubdirectory("StockUp-RecoveryLab-");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            await RunScenarioAsync(workspace.FullName, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            workspace.Delete(recursive: true);
        }
    }

    private static async Task RunScenarioAsync(string workspace, byte[] key)
    {
        var source = Directory.CreateDirectory(Path.Combine(workspace, "origen-ficticio")).FullName;
        var central = new LocalSyncLedger(Server(source), includeAndroid: true);
        var windows = new InventoryStore(Windows(source));
        var android = new InventoryStore(Android(source));
        var coffee = InventoryStore.Products[0];
        var rice = InventoryStore.Products[1];
        var opening = Guid.NewGuid();
        var reviewer = LabReviewCredentials.DefaultUsers.Single(identity => identity.CanResolve && !identity.IsAdministrator);
        central.Seed(coffee.Sku, coffee.Unit, 5);
        central.Seed(rice.Sku, rice.Unit, 0);
        windows.Save(coffee, MovementKind.Entry, "5", opening);
        android.Save(coffee, MovementKind.Entry, "5", opening);
        windows.Save(coffee, MovementKind.Exit, "4", Guid.NewGuid(), "Salida ficticia desde Windows");
        android.Save(coffee, MovementKind.Exit, "3", Guid.NewGuid(), "Salida ficticia desde Android");

        var winOperation = windows.ReadSyncQueue(LabProtocol.Device, opening).Single();
        var androidOperation = android.ReadSyncQueue(LabProtocol.AndroidDevice, opening).Single();
        var winReceipt = Confirm(central, windows, winOperation);
        var conflictReceipt = Confirm(central, android, androidOperation);
        Check(winReceipt.Result.Decision == SyncDecision.Applied && conflictReceipt.Result.Decision == SyncDecision.InsufficientStock,
            "El ejercicio parte de una salida aplicada y una salida conflictiva.");

        var review = new ReviewCommand(Guid.NewGuid(), 0, ReviewAction.KeepOpen,
            "Recuento físico ficticio pendiente", null, 1, coffee.Unit);
        var originalCase = central.RecordReview(androidOperation.Id, review, reviewer);
        android.CacheReconciliationCases([originalCase]);
        var older = Path.Combine(workspace, "anterior.stockbackup");
        LabSyncBackup.Capture(source, older, key);

        android.Save(rice, MovementKind.Entry, "1,25", Guid.NewGuid(), "Entrada posterior al primer respaldo");
        var lateOperation = android.ReadSyncQueue(LabProtocol.AndroidDevice, opening).Single();
        var lateReceipt = Confirm(central, android, lateOperation);
        var latest = Path.Combine(workspace, "reciente.stockbackup");
        LabSyncBackup.Capture(source, latest, key);
        Directory.Move(source, Path.Combine(workspace, "origen-preservado"));

        var restored = Path.Combine(workspace, "restaurado");
        LabSyncBackup.Restore(latest, restored, key);
        var restoredWindows = new InventoryStore(Windows(restored));
        var restoredAndroid = new InventoryStore(Android(restored));
        var restoredCentral = new LocalSyncLedger(Server(restored), includeAndroid: true);
        var restoredCase = restoredCentral.ReadReconciliationCases().Single();
        var cachedCase = restoredAndroid.ReadReconciliationCases().Single().Value;
        Check(!restoredCase.Closed && restoredCase.OperationId == androidOperation.Id &&
              restoredCase.History.SequenceEqual(originalCase.History) && cachedCase.History.SequenceEqual(originalCase.History),
            "La restauración del respaldo cifrado conserva el conflicto abierto y su historial en el servidor y la copia Android.");
        Check(restoredCentral.Balance(coffee.Sku) == 1 && restoredCentral.Balance(rice.Sku) == 125 &&
              LabSyncBackup.UnmatchedReceipts(Server(restored), Windows(restored), Android(restored)).Length == 0 &&
              restoredWindows.ReadSyncReceipts().Count == 1 && restoredAndroid.ReadSyncReceipts().Count == 2 &&
              restoredWindows.ReadSyncQueue(LabProtocol.Device, opening).Length == 0 &&
              restoredAndroid.ReadSyncQueue(LabProtocol.AndroidDevice, opening).Length == 0,
            "Los tres recibos y los saldos se conservan; los dispositivos restaurados no vuelven a ponerlos en la cola.");
        Check(restoredWindows.Read(coffee).Movements.Select(move => move.Id).SequenceEqual([opening.ToString("D"), winOperation.Id.ToString("D")]) &&
              restoredAndroid.Read(coffee).Movements.Select(move => move.Id).SequenceEqual([opening.ToString("D"), androidOperation.Id.ToString("D")]) &&
              restoredAndroid.Read(rice).Movements.Single().Id == lateOperation.Id.ToString("D"),
            "Las copias locales conservan los movimientos originales una sola vez.");

        await using (var api = LocalSyncApi.Build(restoredCentral))
        {
            await api.StartAsync();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(api.Urls.Single()) };
            foreach (var (operation, receipt) in new[] { (winOperation, winReceipt), (androidOperation, conflictReceipt), (lateOperation, lateReceipt) })
            {
                using var response = await client.PostAsJsonAsync(LabProtocol.MovementsPath, operation);
                response.EnsureSuccessStatusCode();
                Check(await response.Content.ReadFromJsonAsync<SyncAcknowledgement>() == receipt,
                    "El reintento devuelve el mismo recibo y el mismo orden original.");
            }
            await api.StopAsync();
        }
        using (var database = new PlatformDatabase(Server(restored)))
            Check(database.Query("SELECT id FROM sync_receipt").Count == 3 && restoredCentral.Balance(coffee.Sku) == 1 &&
                  restoredCentral.Balance(rice.Sku) == 125 &&
                  restoredCentral.RecordReview(androidOperation.Id, review, reviewer).History.SequenceEqual(originalCase.History),
                "Los reintentos no duplican recibos, existencias ni eventos de revisión.");

        var restoredOld = Path.Combine(workspace, "restaurado-anterior");
        LabSyncBackup.Restore(older, restoredOld, key);
        var olderLedger = new LocalSyncLedger(Server(restoredOld), includeAndroid: true);
        var missing = LabSyncBackup.UnmatchedReceipts(Server(restoredOld), Windows(restored), Android(restored));
        Check(missing.SequenceEqual([lateOperation.Id]) && olderLedger.Balance(rice.Sku) == 0 &&
              !olderLedger.ReadReconciliationCases().Single().Closed,
            "Una copia anterior detecta la confirmación posterior por su ID y requiere conciliación sin reaplicarla.");
        File.Copy(Android(restored), Android(restoredOld), overwrite: true);
        var mixed = Path.Combine(workspace, "mezclado.stockbackup");
        Reject<InvalidDataException>(() => LabSyncBackup.Capture(restoredOld, mixed, key));
        Check(!File.Exists(mixed), "Un conjunto con un dispositivo más reciente que el servidor no genera un respaldo.");

        var altered = Path.Combine(workspace, "alterado.stockbackup");
        var data = File.ReadAllBytes(latest);
        data[^1] ^= 1;
        File.WriteAllBytes(altered, data);
        var rejected = Path.Combine(workspace, "restore-rechazado");
        Reject<CryptographicException>(() => LabSyncBackup.Restore(altered, rejected, key));
        Reject<IOException>(() => LabSyncBackup.Restore(latest, restored, key));
        Check(!Directory.Exists(rejected) && restoredCentral.Balance(coffee.Sku) == 1,
            "La copia alterada se rechaza y un destino existente se conserva.");
    }

    private static SyncAcknowledgement Confirm(LocalSyncLedger central, InventoryStore device, SyncOperation operation)
    {
        var result = new SyncAcknowledgement(operation.Id, central.Receive(operation));
        device.RecordSyncReceipt(result);
        return result;
    }

    private static string Server(string directory) => Path.Combine(directory, "servidor.db");
    private static string Windows(string directory) => Path.Combine(directory, "windows.db");
    private static string Android(string directory) => Path.Combine(directory, "redmi.db");

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
        Console.WriteLine("OK " + message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("La restauración de prueba debía rechazar la operación.");
    }
}
