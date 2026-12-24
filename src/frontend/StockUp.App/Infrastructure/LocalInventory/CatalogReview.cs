using System.Text.Json;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    internal CatalogReviewCase[] ReadCatalogReviews()
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalogSync(db);
            return db.Query("SELECT payload FROM catalog_review_cache ORDER BY id DESC")
                .Select(row => JsonSerializer.Deserialize<CatalogReviewCase>(row[0])
                    ?? throw new InvalidDataException("El caso de catálogo guardado está incompleto.")).ToArray();
        }
    }

    internal void ApplyCatalogSnapshot(CatalogReviewCase[] cases, PublishedProduct[] products)
    {
        lock (_gate)
        {
            using var db = OpenWithSyncReceipts();
            EnsureCatalog(db);
            EnsureCatalogSync(db);
            EnsureInitialInventoryTables(db);
            db.Transaction(() =>
            {
                db.Execute("DELETE FROM catalog_review_cache");
                foreach (var item in cases)
                {
                    db.Execute("INSERT INTO catalog_review_cache(id, payload) VALUES (?, ?)",
                        item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), JsonSerializer.Serialize(item));
                    if (!item.Closed)
                        continue;
                    if (item.EditedRegistrationId is not null)
                    {
                        var id = item.ProposalId.ToString("D");
                        db.Execute("""
                            INSERT INTO catalog_edit_archive(id, payload) SELECT id, payload FROM catalog_edit WHERE id = ?
                            ON CONFLICT(id) DO NOTHING
                            """, id);
                        db.Execute("DELETE FROM catalog_edit WHERE id = ?", id);
                    }
                    else if (item.ServerRegistrationId is { } serverId && serverId != item.ProposalId && !item.HasOpening)
                    {
                        ArchiveDraftWithoutMovements(db, item, serverId);
                    }
                }
                foreach (var published in products)
                    ApplyPublishedProduct(db, published);
                return true;
            });
        }
    }

    private static void ArchiveDraftWithoutMovements(PlatformDatabase db, CatalogReviewCase item, Guid serverId)
    {
        var id = item.ProposalId.ToString("D");
        var sku = item.Proposed.Sku;
        if (db.Query("""
            SELECT 1 FROM catalog_registration WHERE id = ? AND sku = ? AND status = 'Review'
            AND NOT EXISTS (SELECT 1 FROM catalog_registration WHERE sku = ? AND status = 'Shared')
            AND NOT EXISTS (SELECT 1 FROM movement WHERE sku = ?)
            AND NOT EXISTS (SELECT 1 FROM catalog_edit WHERE registration_id = ?)
            """, id, sku, sku, sku, id).Count == 0)
            return;
        db.Execute("""
            INSERT INTO catalog_registration_archive(id, payload) SELECT id, payload FROM catalog_registration WHERE id = ?
            ON CONFLICT(id) DO NOTHING
            """, id);
        db.Execute("DELETE FROM catalog_registration WHERE id = ?", id);
        db.Execute("DELETE FROM product WHERE sku = ?", sku);
        // A previously blocked download must be imported as new, including its own opening.
        db.Execute("DELETE FROM catalog_registration WHERE id = ? AND status = 'Review'", serverId.ToString("D"));
    }
}
