using System.Text.Json;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    internal Dictionary<Guid, ReconciliationCase> ReadReconciliationCases()
    {
        lock (_gate)
        {
            using var database = OpenWithReconciliationCache();
            return database.Query("SELECT snapshot FROM sync_review_cache")
                .Select(row => JsonSerializer.Deserialize<ReconciliationCase>(row[0]) ??
                    throw new InvalidDataException("El historial de revisión guardado está incompleto."))
                .ToDictionary(review => review.OperationId);
        }
    }

    internal void CacheReconciliationCases(IEnumerable<ReconciliationCase> reviews)
    {
        lock (_gate)
        {
            using var database = OpenWithReconciliationCache();
            database.Transaction(() =>
            {
                foreach (var review in reviews)
                {
                    database.Execute("""
                        INSERT INTO sync_review_cache(operation_id, version, snapshot) VALUES (?, ?, ?)
                        ON CONFLICT(operation_id) DO UPDATE SET version = excluded.version, snapshot = excluded.snapshot
                        WHERE excluded.version >= sync_review_cache.version
                        """, review.OperationId.ToString("D"), review.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        JsonSerializer.Serialize(review));
                }
                return true;
            });
        }
    }

    private PlatformDatabase OpenWithReconciliationCache()
    {
        var database = Open();
        try
        {
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_review_cache(
                    operation_id TEXT PRIMARY KEY REFERENCES movement(id),
                    version INTEGER NOT NULL, snapshot TEXT NOT NULL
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
