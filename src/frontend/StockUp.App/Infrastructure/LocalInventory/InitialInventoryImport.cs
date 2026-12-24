using System.Globalization;
using System.Text.Json;

namespace StockUp.App.Inventory;

internal enum InitialInventoryStatus { New, AlreadyImported, Review }
internal sealed record InitialInventoryCheck(InitialInventoryRow Row, InitialInventoryStatus Status, string Message);
internal sealed record InitialInventoryReceipt(Guid? BatchId, int Created, int Skipped);

internal sealed partial class InventoryStore
{
    internal InitialInventoryCheck[] PreviewInitialInventory(InitialInventoryFile file)
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalog(db);
            EnsureInitialInventoryTables(db);
            return db.Transaction(() => CheckInitialInventory(db, file.Rows));
        }
    }

    internal InitialInventoryReceipt ImportInitialInventory(InitialInventoryFile file, string fileName, ReviewIdentity actor,
        string? device = null)
    {
        if (!actor.IsAdministrator)
            throw new InvalidOperationException("Solo el administrador puede importar el inventario inicial de prueba.");
        if (file.Errors.Length > 0 || file.Rows.Length == 0)
            throw new InvalidOperationException("Corrige los errores del archivo antes de importar.");
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalog(db);
            EnsureInitialInventoryTables(db);
            if (device is not null)
                EnsureCatalogSync(db);
            return db.Transaction(() =>
            {
                var checks = CheckInitialInventory(db, file.Rows);
                if (checks.Any(check => check.Status == InitialInventoryStatus.Review))
                    throw new InvalidOperationException("Hay existencias o productos que requieren revisión. No se guardó el lote.");

                var additions = checks.Where(check => check.Status == InitialInventoryStatus.New).ToArray();
                var skipped = checks.Length - additions.Length;
                if (additions.Length == 0)
                    return new InitialInventoryReceipt(null, 0, skipped);

                var batchId = Guid.NewGuid();
                var batch = batchId.ToString("D");
                var timestamp = DateTimeOffset.UtcNow;
                db.Execute("""
                    INSERT INTO initial_inventory_batch(id, file_name, created_at, user_id, user_name) VALUES (?, ?, ?, ?, ?)
                    """, batch, Path.GetFileName(fileName), timestamp.ToString("O"), actor.Id, actor.Name);

                foreach (var check in additions)
                {
                    var row = check.Row;
                    var openingId = Guid.NewGuid();
                    var movementId = openingId.ToString("D");
                    WriteProduct(db, row.Product, update: false);
                    InsertMovement(db, row.Product, movementId, MovementKind.Entry, row.Units, held: false, timestamp);
                    db.Execute("""
                        INSERT INTO initial_inventory_row(sku, batch_id, movement_id, file_line, source)
                        VALUES (?, ?, ?, ?, ?)
                        """, row.Product.Sku, batch, movementId, row.Line.ToString(CultureInfo.InvariantCulture), Source(row));
                    if (device is not null)
                        StageProduct(db, row.Product, device, actor, new CatalogOpening(openingId, row.Units, timestamp,
                            new InitialInventoryOrigin(batch, Path.GetFileName(fileName), actor.Name, row.Line)));
                }
                return new InitialInventoryReceipt(batchId, additions.Length, skipped);
            });
        }
    }

    internal Dictionary<string, InitialInventoryOrigin> ReadInitialInventoryOrigins()
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureInitialInventoryTables(db);
            return db.Query("""
                SELECT r.movement_id, b.id, b.file_name, b.user_name, r.file_line
                FROM initial_inventory_row r JOIN initial_inventory_batch b ON b.id = r.batch_id
                """).ToDictionary(row => row[0], row => new InitialInventoryOrigin(row[1], row[2], row[3],
                    long.Parse(row[4], CultureInfo.InvariantCulture)));
        }
    }

    private static InitialInventoryCheck[] CheckInitialInventory(PlatformDatabase db, InitialInventoryRow[] rows)
    {
        return rows.Select(row =>
        {
            var previous = db.Query("SELECT source FROM initial_inventory_row WHERE sku = ?", row.Product.Sku).SingleOrDefault();
            if (previous is not null)
                return previous[0] == Source(row)
                    ? new InitialInventoryCheck(row, InitialInventoryStatus.AlreadyImported, "Ya importado")
                    : new InitialInventoryCheck(row, InitialInventoryStatus.Review, "Difiere del inventario inicial registrado.");
            var exists = db.Query("SELECT 1 FROM product WHERE sku = ?", row.Product.Sku).Count != 0 ||
                db.Query("SELECT 1 FROM movement WHERE sku = ? LIMIT 1", row.Product.Sku).Count != 0;
            return exists
                ? new InitialInventoryCheck(row, InitialInventoryStatus.Review, "El SKU ya existe. Revisa su historial antes de ajustar existencias.")
                : new InitialInventoryCheck(row, InitialInventoryStatus.New, "Listo para importar");
        }).ToArray();
    }

    private static string Source(InitialInventoryRow row)
    {
        var product = row.Product;
        return JsonSerializer.Serialize(new
        {
            product.Name, product.Category, product.Unit, row.Units,
            Price = product.Price.ToString("G29", CultureInfo.InvariantCulture),
            Minimum = product.Minimum.ToString("G29", CultureInfo.InvariantCulture)
        });
    }

    private static void EnsureInitialInventoryTables(PlatformDatabase db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS initial_inventory_batch(
                id TEXT PRIMARY KEY, file_name TEXT NOT NULL, created_at TEXT NOT NULL,
                user_id TEXT NOT NULL, user_name TEXT NOT NULL
            )
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS initial_inventory_row(
                sku TEXT PRIMARY KEY REFERENCES product(sku), batch_id TEXT NOT NULL REFERENCES initial_inventory_batch(id),
                movement_id TEXT NOT NULL UNIQUE REFERENCES movement(id), file_line INTEGER NOT NULL, source TEXT NOT NULL
            )
            """);
    }
}
