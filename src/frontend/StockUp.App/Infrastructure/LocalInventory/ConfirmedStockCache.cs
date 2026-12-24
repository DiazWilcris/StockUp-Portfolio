using System.Text.Json;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    internal ConfirmedStockSnapshot? ReadConfirmedStock()
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureConfirmedStockTable(db);
            return ReadConfirmedStock(db);
        }
    }

    internal void SaveConfirmedStock(ConfirmedStockSnapshot snapshot, SyncAcknowledgement[] receipts)
    {
        if (snapshot.ObservedAt == default || snapshot.Items is null ||
            snapshot.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Sku) ||
                item.Unit is not { Version: > 0, Precision: >= 0 and <= 6 } ||
                string.IsNullOrWhiteSpace(item.Unit.Symbol) || item.Balance < 0 || item.Revision < 0) ||
            snapshot.Items.Select(item => item.Sku).Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Items.Length)
            throw new InvalidDataException("La API devolvió saldos confirmados incompletos o inválidos.");

        lock (_gate)
        {
            using var db = OpenWithSyncReceipts();
            EnsureConfirmedStockTable(db);
            db.Transaction(() =>
            {
                var previous = ReadConfirmedStock(db);
                if (previous is not null)
                {
                    var revisions = previous.Items.ToDictionary(item => item.Sku, item => item.Revision, StringComparer.OrdinalIgnoreCase);
                    if (snapshot.ObservedAt < previous.ObservedAt || snapshot.ReceiptSequence < previous.ReceiptSequence ||
                        snapshot.Items.Any(item => revisions.TryGetValue(item.Sku, out var revision) && item.Revision < revision))
                        throw new InvalidDataException("La API devolvió una versión anterior del saldo confirmado.");
                }

                db.Execute("""
                    INSERT INTO confirmed_stock_snapshot(slot, payload) VALUES (1, ?)
                    ON CONFLICT(slot) DO UPDATE SET payload = excluded.payload
                    """, JsonSerializer.Serialize(snapshot));
                foreach (var receipt in receipts)
                    WriteSyncReceipt(db, receipt);
                return true;
            });
        }
    }

    private static ConfirmedStockSnapshot? ReadConfirmedStock(PlatformDatabase db)
    {
        var row = db.Query("SELECT payload FROM confirmed_stock_snapshot WHERE slot = 1").SingleOrDefault();
        return row is null ? null : JsonSerializer.Deserialize<ConfirmedStockSnapshot>(row[0])
            ?? throw new InvalidDataException("La última consulta de existencias no se pudo leer.");
    }

    private static (decimal Balance, ConfirmedStock? Confirmed, DateTimeOffset? ObservedAt) ReconcileStock(
        PlatformDatabase db, Product product, Movement[] movements)
    {
        EnsureConfirmedStockTable(db);
        var snapshot = ReadConfirmedStock(db);
        var confirmed = snapshot?.Items.FirstOrDefault(item => string.Equals(item.Sku, product.Sku, StringComparison.OrdinalIgnoreCase));
        if (confirmed is not null && IsUnpublishedProduct(db, product.Sku))
            confirmed = null;
        var receipts = ReadSyncReceipts(db, product.Sku);
        var movementsAndReceipts = movements.Select(movement =>
            (Movement: movement, Receipt: receipts.GetValueOrDefault(Guid.Parse(movement.Id)))).ToArray();

        // Local-only products and older caches keep their historical basis until a compatible confirmation arrives.
        if (snapshot?.ReceiptSequence is null || confirmed?.Unit != product.Unit)
        {
            var local = movementsAndReceipts.Where(item => item.Receipt is null ||
                item.Receipt.Acknowledgement.Result.Decision == SyncDecision.Applied).Select(item => item.Movement).ToArray();
            return (ReadBalance(product, local), confirmed, snapshot?.ObservedAt);
        }

        EnsureMovementAuthorizationTable(db);
        var authored = db.Query("""
            SELECT m.id FROM movement m JOIN movement_authorization a ON a.operation_id = m.id WHERE m.sku = ?
            """, product.Sku).Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        var pendingDelta = movementsAndReceipts.Where(item => item.Receipt is null && !item.Movement.Held &&
                item.Movement.Unit == product.Unit && authored.Contains(item.Movement.Id))
            .Sum(item => (item.Movement.Kind == MovementKind.Entry ? 1 : -1) * Amount(product, item.Movement));
        return (Amount(product, confirmed.Balance) + pendingDelta, confirmed, snapshot.ObservedAt);
    }

    private static void EnsureConfirmedStockTable(PlatformDatabase db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS confirmed_stock_snapshot(
            slot INTEGER PRIMARY KEY CHECK(slot = 1), payload TEXT NOT NULL
        )
        """);
}
