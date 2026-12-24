using System.Text.Json;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    internal SyncOperation? ReadPendingOnlineExit()
    {
        lock (_gate)
        {
            using var db = Open();
            EnsurePendingOnlineExit(db);
            var row = db.Query("SELECT operation FROM pending_online_exit WHERE slot = 1").SingleOrDefault();
            return row is null ? null : JsonSerializer.Deserialize<SyncOperation>(row[0])
                ?? throw new InvalidDataException("El registro de confirmación está incompleto.");
        }
    }

    internal SyncOperation StageOnlineExit(Product product, string quantity, string note, Guid id, string device, ReviewIdentity actor)
    {
        if (!actor.CanRecordMovements || !product.Active)
            throw new InvalidOperationException("La cuenta o el producto no permiten registrar esta salida.");
        var units = ParseQuantity(product, quantity);
        note = note.Trim();
        if (note.Length > 180)
            throw new ArgumentException("Usa hasta 180 caracteres para la observación.");
        var operation = new SyncOperation(id, device, product.Sku, MovementKind.Exit, units, product.Unit,
            DateTimeOffset.UtcNow, note, new MovementAuthorization(actor.Id, actor.PermissionVersion));
        lock (_gate)
        {
            using var db = Open();
            EnsurePendingOnlineExit(db);
            if (IsUnpublishedProduct(db, product.Sku))
                throw new ArgumentException("Sincroniza o revisa el alta del producto antes de confirmar una salida.");
            db.Execute("INSERT INTO pending_online_exit(slot, operation) VALUES (1, ?)", JsonSerializer.Serialize(operation));
        }
        return operation;
    }

    internal Movement? FinishOnlineExit(SyncOperation operation, OnlineExitResponse result, ReviewIdentity actor)
    {
        if (operation.Authorization is not { } authorization || authorization.UserId != actor.Id || operation.Unit is null)
            throw new InvalidOperationException("La confirmación pertenece a otra cuenta o está incompleta.");

        lock (_gate)
        {
            using var db = OpenWithSyncReceipts();
            return db.Transaction(() =>
            {
                var pending = db.Query("SELECT operation FROM pending_online_exit WHERE slot = 1").SingleOrDefault();
                if (pending is null || pending[0] != JsonSerializer.Serialize(operation))
                    throw new InvalidOperationException("La salida pendiente cambió.");

                Movement? saved = null;
                if (result.Receipt is { } receipt)
                {
                    EnsureMovementAuthorizationTable(db);
                    var originalProduct = new Product(operation.Sku, operation.Sku, operation.Unit, 0, 0);
                    saved = InsertMovement(db, originalProduct, operation.Id.ToString("D"), MovementKind.Exit,
                        operation.Quantity, held: false, operation.RecordedAt, operation.Note,
                        actor with { PermissionVersion = authorization.PermissionVersion });
                    WriteSyncReceipt(db, receipt);
                }
                db.Execute("DELETE FROM pending_online_exit WHERE slot = 1");
                return saved;
            });
        }
    }

    private static void EnsurePendingOnlineExit(PlatformDatabase db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS pending_online_exit(
            slot INTEGER PRIMARY KEY CHECK(slot = 1), operation TEXT NOT NULL
        )
        """);
}
