using System.Globalization;
using System.Text.Json;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    private static void EnsureCatalogSync(PlatformDatabase db)
    {
        db.Execute("""
        CREATE TABLE IF NOT EXISTS catalog_registration(
            id TEXT PRIMARY KEY, sku TEXT NOT NULL COLLATE NOCASE, author TEXT NOT NULL,
            payload TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('Pending','Shared','Review')), reason TEXT
        )
        """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS catalog_revision(
                registration_id TEXT PRIMARY KEY REFERENCES catalog_registration(id), revision INTEGER NOT NULL
            )
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS catalog_edit(
                id TEXT PRIMARY KEY, registration_id TEXT NOT NULL REFERENCES catalog_registration(id),
                author TEXT NOT NULL, expected_revision INTEGER NOT NULL, payload TEXT NOT NULL,
                reason TEXT, UNIQUE(registration_id, expected_revision)
            )
            """);
        db.Execute("CREATE TABLE IF NOT EXISTS catalog_review_cache(id INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
        db.Execute("CREATE TABLE IF NOT EXISTS catalog_edit_archive(id TEXT PRIMARY KEY, payload TEXT NOT NULL)");
        db.Execute("CREATE TABLE IF NOT EXISTS catalog_registration_archive(id TEXT PRIMARY KEY, payload TEXT NOT NULL)");
    }

    private static bool IsUnpublishedProduct(PlatformDatabase db, string sku)
    {
        EnsureCatalogSync(db);
        return db.Query("SELECT 1 FROM catalog_registration WHERE sku = ? AND status <> 'Shared' LIMIT 1", sku).Count != 0;
    }

    private static void StageProduct(PlatformDatabase db, Product product, string device, ReviewIdentity actor, CatalogOpening? opening = null)
    {
        var registration = new CatalogRegistration(Guid.NewGuid(), product, device, actor.Id, opening);
        SaveCatalogRegistration(db, registration, "Pending");
    }

    private static void StageProductEdit(PlatformDatabase db, Product product, ReviewIdentity actor)
    {
        var row = db.Query("""
            SELECT id, payload FROM catalog_registration WHERE sku = ? AND status IN ('Pending','Shared')
            """, product.Sku).SingleOrDefault();
        if (row is null)
            return;

        var registration = JsonSerializer.Deserialize<CatalogRegistration>(row[1])
            ?? throw new InvalidDataException("El alta del producto está incompleta.");
        if (product.Unit != registration.Product.Unit)
            throw new ArgumentException("La unidad de un producto compartido se conserva.");
        if (db.Query("SELECT 1 FROM catalog_edit WHERE registration_id = ? AND reason IS NOT NULL LIMIT 1", row[0]).Count > 0)
            throw new ArgumentException("El producto tiene una edición en revisión.");
        var lastPending = db.Query("""
            SELECT expected_revision FROM catalog_edit WHERE registration_id = ? ORDER BY expected_revision DESC LIMIT 1
            """, row[0]).SingleOrDefault();
        var expected = lastPending is null ? ReadCatalogRevision(db, row[0]) :
            checked(long.Parse(lastPending[0], CultureInfo.InvariantCulture) + 1);
        var edit = new CatalogEdit(Guid.NewGuid(), registration.Id, expected, product, actor.Id);
        db.Execute("""
            INSERT INTO catalog_edit(id, registration_id, author, expected_revision, payload) VALUES (?, ?, ?, ?, ?)
            """, edit.Id.ToString("D"), row[0], actor.Id, expected.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(edit));
    }

    internal CatalogEdit[] ReadPendingCatalogEdits(string actorId)
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalogSync(db);
            return db.Query("""
                SELECT e.payload FROM catalog_edit e JOIN catalog_registration c ON c.id = e.registration_id
                WHERE e.author = ? AND e.reason IS NULL AND c.status = 'Shared' AND NOT EXISTS (
                    SELECT 1 FROM catalog_edit previous WHERE previous.registration_id = e.registration_id
                    AND previous.expected_revision < e.expected_revision AND (previous.author <> e.author OR previous.reason IS NOT NULL)
                ) ORDER BY e.rowid
                """, actorId).Select(row => JsonSerializer.Deserialize<CatalogEdit>(row[0])
                    ?? throw new InvalidDataException("La edición guardada está incompleta.")).ToArray();
        }
    }

    internal void RecordCatalogEditResult(CatalogEdit edit, CatalogEditResult result)
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalogSync(db);
            db.Transaction(() =>
            {
                var id = edit.RegistrationId.ToString("D");
                if (result.Revision is long revision)
                {
                    WriteCatalogRevision(db, id, revision);
                    db.Execute("DELETE FROM catalog_edit WHERE id = ?", edit.Id.ToString("D"));
                }
                else
                {
                    db.Execute("""
                        UPDATE catalog_edit SET reason = ? WHERE id = ? AND reason IS NULL
                        """, result.ReviewReason!, edit.Id.ToString("D"));
                    foreach (var row in db.Query("""
                        SELECT id, payload FROM catalog_edit WHERE registration_id = ? AND expected_revision > ? AND reason IS NULL
                        """, id, edit.ExpectedRevision.ToString(CultureInfo.InvariantCulture)))
                    {
                        var later = JsonSerializer.Deserialize<CatalogEdit>(row[1])
                            ?? throw new InvalidDataException("La edición guardada está incompleta.");
                        db.Execute("UPDATE catalog_edit SET payload = ? WHERE id = ?",
                            JsonSerializer.Serialize(later with { RequiresReview = true }), row[0]);
                    }
                }
                return true;
            });
        }
    }

    private static long ReadCatalogRevision(PlatformDatabase db, string id) =>
        long.Parse(db.Query("SELECT COALESCE(MAX(revision), 0) FROM catalog_revision WHERE registration_id = ?", id).Single()[0],
            CultureInfo.InvariantCulture);

    private static void WriteCatalogRevision(PlatformDatabase db, string id, long revision) => db.Execute("""
        INSERT INTO catalog_revision(registration_id, revision) VALUES (?, ?)
        ON CONFLICT(registration_id) DO UPDATE SET revision = MAX(catalog_revision.revision, excluded.revision)
        """, id, revision.ToString(CultureInfo.InvariantCulture));

    private static void SaveCatalogRegistration(PlatformDatabase db, CatalogRegistration registration, string status, string reason = "") =>
        db.Execute("""
            INSERT INTO catalog_registration(id, sku, author, payload, status, reason) VALUES (?, ?, ?, ?, ?, ?)
            ON CONFLICT(id) DO UPDATE SET status = excluded.status, reason = excluded.reason
            """, registration.Id.ToString("D"), registration.Product.Sku, registration.ActorId,
            JsonSerializer.Serialize(registration), status, reason);

    internal CatalogRegistration[] ReadPendingProducts(string actorId)
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalogSync(db);
            return db.Query("SELECT payload FROM catalog_registration WHERE status = 'Pending' AND author = ? ORDER BY rowid", actorId)
                .Select(row => JsonSerializer.Deserialize<CatalogRegistration>(row[0])
                    ?? throw new InvalidDataException("El alta de catálogo está incompleta.")).ToArray();
        }
    }

    internal CatalogSyncState ReadCatalogSyncState(string? actorId)
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalogSync(db);
            var rows = db.Query("SELECT sku, status, author, reason FROM catalog_registration");
            var edits = db.Query("""
                SELECT c.sku, e.author, e.reason IS NOT NULL, e.reason
                FROM catalog_edit e JOIN catalog_registration c ON c.id = e.registration_id
                """);
            var reviews = rows.Where(row => row[1] == "Review").Select(row => (Sku: row[0], Reason: row[3]))
                .Concat(edits.Where(row => row[2] == "1").Select(row => (Sku: row[0], Reason: row[3])));
            return new CatalogSyncState(
                rows.Count(row => row[1] == "Pending" && row[2] == actorId) + edits.Count(row => row[2] == "0" && row[1] == actorId),
                reviews.GroupBy(row => row.Sku, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().Reason, StringComparer.OrdinalIgnoreCase),
                rows.Where(row => row[1] != "Shared").Select(row => row[0]).ToHashSet(StringComparer.OrdinalIgnoreCase),
                rows.Where(row => row[1] != "Review").Select(row => row[0]).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
    }

    internal void MarkCatalogForReview(CatalogRegistration registration, string reason)
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalogSync(db);
            SaveCatalogRegistration(db, registration, "Review", reason);
        }
    }

    internal void ApplyPublishedCatalog(PublishedProduct[] products)
    {
        lock (_gate)
        {
            using var db = OpenWithSyncReceipts();
            EnsureCatalog(db);
            EnsureCatalogSync(db);
            EnsureInitialInventoryTables(db);
            db.Transaction(() =>
            {
                foreach (var published in products)
                    ApplyPublishedProduct(db, published);
                return true;
            });
        }
    }

    private static void ApplyPublishedProduct(PlatformDatabase db, PublishedProduct published)
    {
        var registration = published.Registration;
        var product = registration.Product;
        var id = registration.Id.ToString("D");
        var current = db.Query("SELECT payload, status FROM catalog_registration WHERE id = ?", id).SingleOrDefault();
        if (current is not null && JsonSerializer.Deserialize<CatalogRegistration>(current[0]) != registration)
            throw new InvalidDataException("El identificador del alta se recibió con otros datos.");

        if (current is { } known && known[1] == "Shared")
        {
            ApplyPublishedDetails(db, published);
            return;
        }
        var localProduct = db.Query("SELECT 1 FROM product WHERE sku = ?", product.Sku).Count != 0;
        if ((current is null || current[1] == "Review") && (localProduct ||
            db.Query("SELECT 1 FROM movement WHERE sku = ? LIMIT 1", product.Sku).Count != 0))
        {
            SaveCatalogRegistration(db, registration, "Review",
                "Este SKU ya tiene un registro local. Se conservaron ambos para revisión.");
            return;
        }

        if (!localProduct)
            WriteProduct(db, product, update: false);
        if (registration.Opening is { } opening)
        {
            if (published.OpeningReceipt is not { Result.Decision: SyncDecision.Applied, Result.Sequence: > 0 } receipt ||
                receipt.Id != opening.Id)
                throw new InvalidDataException("Falta el recibo del inventario inicial.");
            if (current is null)
                ImportPublishedOpening(db, product, opening, registration.ActorId);
            WriteSyncReceipt(db, receipt);
        }
        SaveCatalogRegistration(db, registration, "Shared");
        ApplyPublishedDetails(db, published);
    }

    private static void ApplyPublishedDetails(PlatformDatabase db, PublishedProduct published)
    {
        var registration = published.Registration;
        var details = published.Details ?? registration.Product;
        if (published.Revision < 0 || (published.Revision > 0 && published.Details is null))
            throw new InvalidDataException("La ficha del servidor tiene una revisión incompleta.");
        if (details.Sku != registration.Product.Sku || details.Unit != registration.Product.Unit)
            throw new InvalidDataException("La ficha recibida cambia el SKU o la unidad del producto.");
        var id = registration.Id.ToString("D");
        if (published.Revision < ReadCatalogRevision(db, id) ||
            db.Query("SELECT 1 FROM catalog_edit WHERE registration_id = ? LIMIT 1", id).Count != 0)
            return;
        WriteProduct(db, details, update: true);
        WriteCatalogRevision(db, id, published.Revision);
    }

    private static void ImportPublishedOpening(PlatformDatabase db, Product product, CatalogOpening opening, string actorId)
    {
        var origin = opening.Origin;
        var id = opening.Id.ToString("D");
        InsertMovement(db, product, id, MovementKind.Entry, opening.Units, held: false, opening.RecordedAt);
        db.Execute("""
            INSERT INTO initial_inventory_batch(id, file_name, created_at, user_id, user_name) VALUES (?, ?, ?, ?, ?)
            ON CONFLICT(id) DO NOTHING
            """, origin.BatchId, origin.FileName, opening.RecordedAt.ToString("O"), actorId, origin.UserName);
        db.Execute("""
            INSERT INTO initial_inventory_row(sku, batch_id, movement_id, file_line, source) VALUES (?, ?, ?, ?, ?)
            """, product.Sku, origin.BatchId, id, origin.Line.ToString(CultureInfo.InvariantCulture),
            Source(new InitialInventoryRow(origin.Line, product, opening.Units)));
    }
}
