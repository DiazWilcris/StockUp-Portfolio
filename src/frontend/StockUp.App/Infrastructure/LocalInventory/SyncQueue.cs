using System.Globalization;
using System.Text.Json;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    internal SyncOperation[] ReadSyncQueue(string device, Guid openingId, string? userId = null)
    {
        lock (_gate)
        {
            using var database = OpenWithSyncReceipts();
            EnsureMovementAuthorizationTable(database);
            EnsureCatalogSync(database);
            return database.Query("""
                SELECT m.id, m.created_at, m.kind, m.quantity, m.held, m.unit_version, m.unit_precision,
                    m.unit_symbol, COALESCE(n.note, ''), m.sku, COALESCE(a.user_id, ''), a.permission_version
                FROM movement m LEFT JOIN movement_note n ON n.operation_id = m.id
                LEFT JOIN movement_authorization a ON a.operation_id = m.id
                WHERE m.id <> ? AND NOT EXISTS (SELECT 1 FROM http_sync_receipt r WHERE r.operation_id = m.id)
                    AND NOT EXISTS (SELECT 1 FROM catalog_registration c WHERE c.sku = m.sku COLLATE NOCASE AND c.status <> 'Shared')
                    AND (? = '' OR a.user_id = ?)
                ORDER BY m.sequence
                """, openingId.ToString("D"), userId ?? "", userId ?? "").Select(row =>
                {
                    var movement = ReadMovement(row);
                    var authorization = row[10].Length == 0 ? null :
                        new MovementAuthorization(row[10], int.Parse(row[11], CultureInfo.InvariantCulture));
                    return new SyncOperation(Guid.Parse(movement.Id), device, row[9], movement.Kind,
                        movement.Units, movement.Unit, movement.RecordedAt, row[8], authorization);
                }).ToArray();
        }
    }

    internal Dictionary<string, string> ReadMovementAuthors()
    {
        lock (_gate)
        {
            using var database = Open();
            EnsureMovementAuthorizationTable(database);
            return database.Query("SELECT operation_id, user_id FROM movement_authorization")
                .ToDictionary(row => row[0], row => row[1]);
        }
    }

    private static void EnsureMovementAuthorizationTable(PlatformDatabase database) =>
        database.Execute("""
            CREATE TABLE IF NOT EXISTS movement_authorization(
                operation_id TEXT PRIMARY KEY REFERENCES movement(id),
                user_id TEXT NOT NULL, permission_version INTEGER NOT NULL
            )
            """);

    internal Dictionary<Guid, LocalSyncReceipt> ReadSyncReceipts()
    {
        lock (_gate)
        {
            using var database = OpenWithSyncReceipts();
            return ReadSyncReceipts(database);
        }
    }

    private static Dictionary<Guid, LocalSyncReceipt> ReadSyncReceipts(PlatformDatabase database, string? sku = null) =>
        (sku is null
            ? database.Query("SELECT receipt, received_at FROM http_sync_receipt")
            : database.Query("""
                SELECT r.receipt, r.received_at FROM http_sync_receipt r JOIN movement m ON m.id = r.operation_id WHERE m.sku = ?
                """, sku))
            .Select(row => new LocalSyncReceipt(JsonSerializer.Deserialize<SyncAcknowledgement>(row[0]) ??
                throw new InvalidDataException("El recibo guardado está incompleto."), ParseDate(row[1])))
            .ToDictionary(receipt => receipt.Acknowledgement.Id);

    internal void RecordSyncReceipt(SyncAcknowledgement receipt)
    {
        lock (_gate)
        {
            using var database = OpenWithSyncReceipts();
            WriteSyncReceipt(database, receipt);
        }
    }

    private static void WriteSyncReceipt(PlatformDatabase database, SyncAcknowledgement receipt) =>
        database.Execute("""
            INSERT INTO http_sync_receipt(operation_id, receipt, received_at) VALUES (?, ?, ?)
            ON CONFLICT(operation_id) DO NOTHING
            """, receipt.Id.ToString("D"), JsonSerializer.Serialize(receipt), DateTimeOffset.UtcNow.ToString("O"));

    private PlatformDatabase OpenWithSyncReceipts()
    {
        var database = Open();
        try
        {
            database.Execute("""
                CREATE TABLE IF NOT EXISTS http_sync_receipt(
                    operation_id TEXT PRIMARY KEY REFERENCES movement(id),
                    receipt TEXT NOT NULL,
                    received_at TEXT NOT NULL
                )
                """);
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }
}
