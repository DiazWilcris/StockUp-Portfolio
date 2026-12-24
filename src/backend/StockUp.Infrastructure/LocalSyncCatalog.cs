using System.Text.Json;

namespace StockUp.Infrastructure;

public sealed partial class LocalSyncLedger
{
    public CatalogRegistrationResult RegisterProduct(CatalogRegistration registration, ReviewIdentity actor)
    {
        ValidateRegistration(registration);
        using var db = OpenForPermissions();
        EnsureCatalogRegistry(db);
        return db.Transaction(() =>
        {
            var effective = EffectiveIdentity(db, actor);
            if (effective.Id != registration.ActorId)
                throw new ReviewPermissionException("El alta pertenece a otra cuenta.");

            var id = registration.Id.ToString("D");
            var payload = JsonSerializer.Serialize(registration);
            var previous = db.Query("SELECT payload FROM sync_catalog WHERE id = ?", id).SingleOrDefault();
            if (previous is not null && JsonSerializer.Deserialize<CatalogRegistration>(previous[0]) == registration)
                return new CatalogRegistrationResult(ReadPublishedProduct(db, registration), null);
            var earlierReview = db.Query("SELECT reason FROM sync_catalog_conflict WHERE id = ? AND payload = ?",
                id, payload).SingleOrDefault();
            if (earlierReview is not null)
                return new CatalogRegistrationResult(null, earlierReview[0]);

            if (!effective.CanEditProducts || (registration.Opening is not null && !effective.IsAdministrator))
                return KeepCatalogConflict(db, id, payload, "El permiso actual no permite compartir este producto.");
            if (previous is not null ||
                db.Query("SELECT 1 FROM sync_balance WHERE sku = ? COLLATE NOCASE", registration.Product.Sku).Count > 0)
                return KeepCatalogConflict(db, id, payload, "El SKU ya está registrado en el servidor. Revisa ambos productos.");
            if (registration.Opening is { } opening &&
                db.Query("SELECT 1 FROM sync_receipt WHERE id = ?", opening.Id.ToString("D")).Count > 0)
                return KeepCatalogConflict(db, id, payload, "El identificador del inventario inicial ya está en uso.");

            var product = registration.Product;
            db.Execute("INSERT INTO sync_catalog(id, sku, payload) VALUES (?, ?, ?)", id, product.Sku, payload);
            db.Execute("""
                INSERT INTO sync_balance(sku, symbol, unit_version, precision, balance) VALUES (?, ?, ?, ?, 0)
                """, product.Sku, product.Unit.Symbol, Number(product.Unit.Version), Number(product.Unit.Precision));
            if (registration.Opening is { } initial)
            {
                var movement = new SyncOperation(initial.Id, registration.Device, product.Sku, MovementKind.Entry,
                    initial.Units, product.Unit, initial.RecordedAt, "Inventario inicial");
                WriteBalance(db, product.Sku, initial.Units);
                db.Execute("""
                    INSERT INTO sync_receipt(id, payload, decision, balance_after) VALUES (?, ?, ?, ?)
                    """, initial.Id.ToString("D"), JsonSerializer.Serialize(movement), SyncDecision.Applied.ToString(), Number(initial.Units));
            }
            return new CatalogRegistrationResult(ReadPublishedProduct(db, registration), null);
        });
    }

    public PublishedProduct[] ReadPublishedCatalog()
    {
        using var db = Open();
        EnsureCatalogRegistry(db);
        return db.Transaction(() => db.Query("SELECT payload FROM sync_catalog ORDER BY sku")
            .Select(row => ReadPublishedProduct(db, JsonSerializer.Deserialize<CatalogRegistration>(row[0])
                ?? throw new InvalidDataException("El alta de catálogo guardada está incompleta."))).ToArray());
    }

    public CatalogEditResult EditPublishedProduct(CatalogEdit edit, ReviewIdentity actor)
    {
        if (edit.Id == Guid.Empty || edit.RegistrationId == Guid.Empty || edit.ExpectedRevision is < 0 or long.MaxValue || edit.Product is null)
            throw new ArgumentException("La edición del producto no es válida.");
        ValidateCatalogProduct(edit.Product);
        using var db = OpenForPermissions();
        EnsureCatalogRegistry(db);
        return db.Transaction(() =>
        {
            var effective = EffectiveIdentity(db, actor);
            if (effective.Id != edit.ActorId)
                throw new ReviewPermissionException("La edición pertenece a otra cuenta.");
            var payload = JsonSerializer.Serialize(edit);
            var id = edit.Id.ToString("D");
            CatalogEditResult Review(string reason)
            {
                RecordCatalogConflict(db, id, payload, reason);
                return new CatalogEditResult(edit.Id, null, reason);
            }

            var previous = db.Query("SELECT payload, revision FROM sync_catalog_edit WHERE id = ?", id).SingleOrDefault();
            if (previous is not null)
                return JsonSerializer.Deserialize<CatalogEdit>(previous[0]) == edit
                    ? new CatalogEditResult(edit.Id, Parse(previous[1]), null)
                    : Review("El identificador de la edición ya tiene otros datos.");

            var earlierReview = db.Query("SELECT reason FROM sync_catalog_conflict WHERE id = ? AND payload = ?",
                id, payload).SingleOrDefault();
            if (earlierReview is not null)
                return new CatalogEditResult(edit.Id, null, earlierReview[0]);

            var registrationId = edit.RegistrationId.ToString("D");
            var registration = db.Query("SELECT payload FROM sync_catalog WHERE id = ?", registrationId).SingleOrDefault();
            if (registration is null)
                return Review("La API no encontró el alta original de este producto.");
            var original = JsonSerializer.Deserialize<CatalogRegistration>(registration[0])
                ?? throw new InvalidDataException("El alta de catálogo guardada está incompleta.");
            if (edit.Product.Sku != original.Product.Sku || edit.Product.Unit != original.Product.Unit)
                return Review("El SKU y la unidad del producto compartido deben coincidir con el alta original.");

            var (current, revision) = ReadCurrentProduct(db, original);
            if (!effective.CanEditProducts || (!effective.IsAdministrator &&
                (edit.Product.Price != current.Price || edit.Product.Active != current.Active)))
                return Review("El permiso actual no permite compartir esta edición.");
            if (edit.RequiresReview)
                return Review("La edición se preparó a partir de una ficha que entró en conflicto.");
            if (revision != edit.ExpectedRevision)
                return Review("La ficha se editó en otro equipo. Se conservaron ambos cambios para revisión.");

            var next = checked(revision + 1);
            db.Execute("""
                INSERT INTO sync_catalog_edit(id, registration_id, revision, payload) VALUES (?, ?, ?, ?)
                """, id, registrationId, Number(next), payload);
            return new CatalogEditResult(edit.Id, next, null);
        });
    }

    private static PublishedProduct ReadPublishedProduct(PlatformDatabase db, CatalogRegistration registration)
    {
        var (current, revision) = ReadCurrentProduct(db, registration);
        if (registration.Opening is not { } opening)
            return new PublishedProduct(registration, null, revision, revision == 0 ? null : current);
        var row = db.Query("SELECT payload, decision, sequence, balance_after FROM sync_receipt WHERE id = ?",
            opening.Id.ToString("D")).Single();
        return new PublishedProduct(registration, new SyncAcknowledgement(opening.Id, ReadResult(row)),
            revision, revision == 0 ? null : current);
    }

    private static (Product Product, long Revision) ReadCurrentProduct(PlatformDatabase db, CatalogRegistration registration)
    {
        var last = db.Query("""
            SELECT payload, revision FROM sync_catalog_edit WHERE registration_id = ? ORDER BY revision DESC LIMIT 1
            """, registration.Id.ToString("D")).SingleOrDefault();
        if (last is null)
            return (registration.Product, 0);
        var edit = JsonSerializer.Deserialize<CatalogEdit>(last[0])
            ?? throw new InvalidDataException("La última edición del producto no se pudo leer.");
        return (edit.Product, Parse(last[1]));
    }

    private static CatalogRegistrationResult KeepCatalogConflict(PlatformDatabase db, string id, string payload, string reason)
    {
        RecordCatalogConflict(db, id, payload, reason);
        return new CatalogRegistrationResult(null, reason);
    }

    private static void RecordCatalogConflict(PlatformDatabase db, string id, string payload, string reason) =>
        db.Execute("""
            INSERT INTO sync_catalog_conflict(id, payload, reason) VALUES (?, ?, ?) ON CONFLICT(id, payload) DO NOTHING
            """, id, payload, reason);

    private static void ValidateRegistration(CatalogRegistration registration)
    {
        if (registration.Id == Guid.Empty || string.IsNullOrWhiteSpace(registration.ActorId) ||
            registration.Device is not (LabProtocol.Device or LabProtocol.AndroidDevice) ||
            registration.Product is not { Active: true } product)
            throw new ArgumentException("Los datos del producto no son válidos.");
        ValidateCatalogProduct(product);

        if (registration.Opening is { } opening &&
            (opening.Id == Guid.Empty || opening.RecordedAt == default || opening.Units <= 0 ||
             InventoryQuantity.Amount(product, opening.Units) > 1_000_000m ||
             opening.Origin is not { FileName.Length: > 0 and <= 255, UserName.Length: > 0 and <= 80, Line: > 0 } origin ||
             !Guid.TryParseExact(origin.BatchId, "D", out var batch) || batch == Guid.Empty || origin.FileName != Path.GetFileName(origin.FileName)))
            throw new ArgumentException("El inventario inicial del producto no es válido.");
    }

    private static void ValidateCatalogProduct(Product product)
    {
        if (product is not { Sku.Length: >= 1 and <= 24, Name.Length: >= 1 and <= 80, Category.Length: >= 1 and <= 45 } ||
            !product.Sku.All(ch => char.IsAsciiDigit(ch) || ch is >= 'A' and <= 'Z' or '-' or '_') ||
            string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Category) ||
            !InventoryQuantity.CatalogUnits.Contains(product.Unit) ||
            product.Price is < 0 or > 1_000_000m || decimal.Round(product.Price, 2) != product.Price ||
            product.Minimum is < 0 or > 1_000_000m || decimal.Round(product.Minimum, product.Precision) != product.Minimum)
            throw new ArgumentException("Los datos del producto no son válidos.");
    }

    private static void EnsureCatalogRegistry(PlatformDatabase db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS sync_catalog(
                id TEXT PRIMARY KEY, sku TEXT NOT NULL COLLATE NOCASE UNIQUE, payload TEXT NOT NULL
            )
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS sync_catalog_conflict(
                id TEXT NOT NULL, payload TEXT NOT NULL, reason TEXT NOT NULL, PRIMARY KEY(id, payload)
            )
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS sync_catalog_edit(
                id TEXT PRIMARY KEY, registration_id TEXT NOT NULL REFERENCES sync_catalog(id),
                revision INTEGER NOT NULL, payload TEXT NOT NULL, UNIQUE(registration_id, revision)
            )
            """);
    }
}
