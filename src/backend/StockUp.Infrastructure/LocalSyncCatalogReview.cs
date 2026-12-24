using System.Text.Json;

namespace StockUp.Infrastructure;

public sealed partial class LocalSyncLedger
{
    public CatalogReviewCase[] ReadCatalogReviews()
    {
        using var db = Open();
        EnsureCatalogReviewTables(db);
        return db.Transaction(() =>
        {
            IndexCatalogConflicts(db);
            return db.Query("""
                SELECT r.case_id, c.payload, c.reason FROM sync_catalog_review r
                JOIN sync_catalog_conflict c ON c.id = r.proposal_id AND c.payload = r.payload
                ORDER BY r.case_id DESC
                """).Select(row => ReadCatalogReview(db, row)).ToArray();
        });
    }

    public CatalogReviewCase ResolveCatalogReview(long caseId, CatalogReviewCommand command, ReviewIdentity actor)
    {
        if (caseId < 1 || command.OperationId == Guid.Empty || command.ExpectedEvents < 0 ||
            command.ExpectedRevision is < 0 || !Enum.IsDefined(command.Action) ||
            command.Reason is not { Length: <= 240 } || string.IsNullOrWhiteSpace(command.Reason))
            throw new ArgumentException("Indica un motivo de hasta 240 caracteres para revisar el caso.");

        using var db = OpenForPermissions();
        EnsureCatalogReviewTables(db);
        return db.Transaction(() =>
        {
            var effective = EffectiveIdentity(db, actor);
            if (!effective.CanResolve)
                throw new ReviewPermissionException("La cuenta no tiene permiso para resolver conflictos.");
            var key = Number(caseId);
            var row = db.Query("""
                SELECT r.case_id, c.payload, c.reason FROM sync_catalog_review r
                JOIN sync_catalog_conflict c ON c.id = r.proposal_id AND c.payload = r.payload WHERE r.case_id = ?
                """, key).SingleOrDefault() ?? throw new KeyNotFoundException("El caso de catálogo no existe.");
            var item = ReadCatalogReview(db, row);
            var operationId = command.OperationId.ToString("D");
            var previous = db.Query("SELECT case_id, payload FROM sync_catalog_review_event WHERE operation_id = ?",
                operationId).SingleOrDefault();
            if (previous is not null)
            {
                var decision = JsonSerializer.Deserialize<CatalogReviewEvent>(previous[1]);
                if (previous[0] == key && decision?.ActorId == effective.Id && decision.Command == command)
                    return item;
                throw new ReviewRejectedException("El identificador de revisión ya se usó con otros datos.");
            }
            if (item.Closed || item.Events.Length != command.ExpectedEvents || item.ServerRevision != command.ExpectedRevision)
                throw new ReviewRejectedException("El caso o la ficha del servidor cambió. Actualiza la comparación.");
            if (command.Action == CatalogReviewAction.KeepServer && item.ServerProduct is null)
                throw new ReviewRejectedException("El caso no tiene una ficha del servidor que se pueda conservar.");
            if (command.Action == CatalogReviewAction.ApplyProposed)
                ApplyReviewedCatalogEdit(db, item, command, effective);
            var entry = new CatalogReviewEvent(command, effective.Id, effective.Name, DateTimeOffset.UtcNow, item.ServerProduct);
            db.Execute("""
                INSERT INTO sync_catalog_review_event(case_id, operation_id, payload) VALUES (?, ?, ?)
                """, key, operationId, JsonSerializer.Serialize(entry));
            return ReadCatalogReview(db, row);
        });
    }

    private static void ApplyReviewedCatalogEdit(PlatformDatabase db, CatalogReviewCase item, CatalogReviewCommand command,
        ReviewIdentity effective)
    {
        if (!item.CanUseProposed || item.ServerProduct is not { } current || item.ServerRevision is not long revision ||
            item.ServerRegistrationId is not Guid registrationId || revision == long.MaxValue)
            throw new ReviewRejectedException("La propuesta requiere revisión de identidad o unidad. Conserva el caso abierto.");
        if (!effective.IsAdministrator && (item.Proposed.Price != current.Price || item.Proposed.Active != current.Active))
            throw new ReviewPermissionException("Solo un administrador puede decidir cambios de precio o estado del producto.");
        var edit = new CatalogEdit(command.OperationId, registrationId, revision, item.Proposed, effective.Id);
        db.Execute("""
            INSERT INTO sync_catalog_edit(id, registration_id, revision, payload) VALUES (?, ?, ?, ?)
            """, command.OperationId.ToString("D"), registrationId.ToString("D"), Number(revision + 1), JsonSerializer.Serialize(edit));
    }

    private static CatalogReviewCase ReadCatalogReview(PlatformDatabase db, string[] row)
    {
        using var document = JsonDocument.Parse(row[1]);
        var edit = document.RootElement.TryGetProperty(nameof(CatalogEdit.RegistrationId), out _)
            ? JsonSerializer.Deserialize<CatalogEdit>(row[1]) : null;
        var proposal = edit is null ? JsonSerializer.Deserialize<CatalogRegistration>(row[1]) : null;
        var product = edit?.Product ?? proposal?.Product
            ?? throw new InvalidDataException("La propuesta guardada está incompleta.");
        var server = edit is null
            ? db.Query("SELECT payload FROM sync_catalog WHERE sku = ?", product.Sku).SingleOrDefault()
            : db.Query("SELECT payload FROM sync_catalog WHERE id = ?", edit.RegistrationId.ToString("D")).SingleOrDefault();
        var central = server is null ? null : JsonSerializer.Deserialize<CatalogRegistration>(server[0]);
        var (current, revision) = central is null
            ? ((Product?)null, (long?)null) : ReadCurrentProduct(db, central);
        var events = db.Query("SELECT payload FROM sync_catalog_review_event WHERE case_id = ? ORDER BY sequence", row[0])
            .Select(entry => JsonSerializer.Deserialize<CatalogReviewEvent>(entry[0])
                ?? throw new InvalidDataException("El historial del caso está incompleto.")).ToArray();
        return new CatalogReviewCase(Parse(row[0]), edit?.Id ?? proposal!.Id, edit?.RegistrationId,
            edit?.ActorId ?? proposal!.ActorId, product, proposal?.Opening is not null, row[2], central?.Id, current, revision, events);
    }

    private static void IndexCatalogConflicts(PlatformDatabase db) => db.Execute("""
        INSERT INTO sync_catalog_review(proposal_id, payload)
        SELECT c.id, c.payload FROM sync_catalog_conflict c WHERE NOT EXISTS (
            SELECT 1 FROM sync_catalog_review r WHERE r.proposal_id = c.id AND r.payload = c.payload)
        ORDER BY c.rowid
        """);

    private static void EnsureCatalogReviewTables(PlatformDatabase db)
    {
        EnsureCatalogRegistry(db);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS sync_catalog_review(
                case_id INTEGER PRIMARY KEY, proposal_id TEXT NOT NULL, payload TEXT NOT NULL, UNIQUE(proposal_id, payload)
            )
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS sync_catalog_review_event(
                sequence INTEGER PRIMARY KEY, case_id INTEGER NOT NULL REFERENCES sync_catalog_review(case_id),
                operation_id TEXT UNIQUE NOT NULL, payload TEXT NOT NULL
            )
            """);
    }
}
