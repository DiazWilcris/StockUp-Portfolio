using System.Globalization;
using Microsoft.Extensions.Hosting;
using StockUp.App.Inventory;

internal static class SyncDesktopDemo
{
    internal static async Task ServeAsync(Guid sessionId, bool paired = false)
    {
        var lab = new SyncLabSession(sessionId);
        Directory.CreateDirectory(lab.DirectoryPath);

        var store = new InventoryStore(lab.DatabasePath);
        var coffee = InventoryStore.Products[0];
        var rice = InventoryStore.Products[1];
        var operatorUser = LabReviewCredentials.DefaultUsers.Single(user => user.Id == "revisor-lab");
        store.Save(coffee, MovementKind.Entry, "5", SyncLabSession.OpeningMovementId, "Saldo inicial de la prueba local");
        if (!paired)
        {
            SeedOwnedMovement(coffee, MovementKind.Exit, "4", new Guid("88af99db-5156-4594-9e56-1ea352ae131e"), "Salida ficticia para revisar");
            SeedOwnedMovement(rice, MovementKind.Entry, "1,25", new Guid("38cdfa82-a720-440d-8fac-f691aa477834"), "Entrada ficticia para sincronizar");
        }

        void SeedOwnedMovement(Product product, MovementKind kind, string quantity, Guid id, string note)
        {
            if (!store.Read(product).Movements.Any(movement => movement.Id == id.ToString("D")))
                store.Save(product, kind, quantity, id, note, operatorUser);
        }

        var serverPath = Path.Combine(lab.DirectoryPath, "servidor.db");
        var ledger = new LocalSyncLedger(serverPath, includeAndroid: paired);
        if (!File.Exists(serverPath))
        {
            foreach (var product in store.ReadCatalog())
                ledger.Seed(product.Sku, product.Unit, product.Sku == coffee.Sku ? 5 : 0);
        }
        if (!paired)
            ledger.Receive(new SyncOperation(new Guid("22d043de-d975-4091-a861-8c1b9396d71b"),
                "otro-dispositivo-ficticio", coffee.Sku, MovementKind.Exit, 3, coffee.Unit,
                DateTimeOffset.UnixEpoch, "Salida previa del segundo dispositivo de prueba"));

        await using var app = LocalSyncApi.Build(ledger, lab.Token, LabReviewCredentials.Load(lab.DirectoryPath));
        await app.StartAsync();
        var port = new Uri(app.Urls.Single()).Port;
        var stagingPath = lab.PortPath + ".tmp";
        await File.WriteAllTextAsync(stagingPath, port.ToString(CultureInfo.InvariantCulture));
        File.Move(stagingPath, lab.PortPath, overwrite: true);
        Console.WriteLine($"API local lista en 127.0.0.1:{port}");
        try
        {
            await app.WaitForShutdownAsync();
        }
        finally
        {
            File.Delete(lab.PortPath);
        }
    }
}
