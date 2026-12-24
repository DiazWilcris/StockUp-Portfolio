using System.Text.Json;

namespace StockUp.Infrastructure;

public sealed partial class LocalSyncLedger
{
    public ReconciliationCase[] ReadReconciliationCases()
    {
        using var database = OpenForReviews();
        return database.Transaction(() => ReviewOperations(database)
            .Select(operation => ReadCase(database, operation)).ToArray());
    }

    public AdjustmentRegisterItem[] ReadAdjustmentRegister()
    {
        using var database = OpenForReviews();
        return database.Transaction(() => ReviewOperations(database)
            .SelectMany(operation => AdjustmentRegisterItem.FromHistory(operation.Id, operation.Sku, ReadReviewHistory(database, operation.Id)))
            .OrderByDescending(item => item.Request.RecordedAt)
            .ThenBy(item => item.Request.Id)
            .ToArray());
    }

    private bool IsReviewDevice(string device) =>
        device == LabProtocol.Device || (includeAndroid && device == LabProtocol.AndroidDevice);

    private IEnumerable<SyncOperation> ReviewOperations(PlatformDatabase database) =>
        database.Query("SELECT payload FROM sync_receipt WHERE decision <> ? ORDER BY sequence", SyncDecision.Applied.ToString())
            .Select(row => ReadOperation(row[0])).Where(operation => IsReviewDevice(operation.Device));

    public ReconciliationCase RecordReview(Guid operationId, ReviewCommand command, ReviewIdentity actor)
    {
        var reason = command.Reason?.Trim();
        if (command.Id == Guid.Empty || command.ExpectedVersion < 0 ||
            command.Action is not (ReviewAction.KeepOpen or ReviewAction.CloseWithoutAdjustment or ReviewAction.RequestAdjustment))
            throw new ArgumentException("La acción de revisión no es válida.");
        if (reason is null || reason.Length is < 1 or > 500)
            throw new ArgumentException("Escribe el motivo de la revisión en hasta 500 caracteres.");

        using var database = OpenForReviews();
        return database.Transaction(() =>
        {
            var effective = EffectiveIdentity(database, actor);
            if (command.Action == ReviewAction.RequestAdjustment ? !effective.CanRequestAdjustment : !effective.CanResolve)
                throw new ReviewPermissionException("Este usuario no tiene permiso para registrar esta acción.");
            var operation = ReadReviewOperation(database, operationId);
            var review = ReadCase(database, operation);
            var request = JsonSerializer.Serialize(command);
            if (IsReviewReplay(database, operationId, command.Id, request, command.Action, actor))
                return review;
            if (review.Closed || command.ExpectedVersion != review.Version)
                throw new ReviewRejectedException("El caso cambió. Actualiza su historial antes de continuar.");
            if (review.AdjustmentRequested && command.Action != ReviewAction.KeepOpen)
                throw new ReviewRejectedException("El caso sigue abierto hasta que se tramite la solicitud de ajuste.");

            var count = ReadPhysicalCount(command, review, operation.Sku);
            if (command.Action == ReviewAction.CloseWithoutAdjustment && count != review.CurrentBalance)
                throw new ReviewRejectedException("Las existencias físicas difieren del saldo de la API. Deja abierto el caso o solicita un ajuste.");
            if (command.Action == ReviewAction.RequestAdjustment && count == review.CurrentBalance)
                throw new ReviewRejectedException("El recuento coincide con el saldo. Puedes conciliar sin ajuste.");

            var delta = command.Action == ReviewAction.RequestAdjustment ? count - review.CurrentBalance : null;
            var entry = new ReviewEvent(command.Id, review.Version + 1, command.Action, effective.Name,
                DateTimeOffset.UtcNow, reason, count, count is null ? null : review.CurrentUnit, review.CurrentBalance, delta,
                actor.Id, review.StockRevision);
            InsertReview(database, operationId, request, entry);
            return review with { History = [.. review.History, entry] };
        });
    }

    public ReconciliationCase DecideAdjustment(Guid operationId, AdjustmentDecision command, ReviewAction action, ReviewIdentity actor)
    {
        if (action is not (ReviewAction.ApproveAdjustment or ReviewAction.RejectAdjustment or ReviewAction.CancelAdjustment))
            throw new ArgumentException("La decisión de ajuste no es válida.");
        var cancel = action == ReviewAction.CancelAdjustment;
        var reason = command.Reason?.Trim();
        if (command.Id == Guid.Empty || command.RequestId == Guid.Empty || command.ExpectedVersion < 1 ||
            reason is null || reason.Length is < 1 or > 500)
            throw new ArgumentException(action switch
            {
                ReviewAction.CancelAdjustment => "Indica el motivo de la cancelación en hasta 500 caracteres.",
                ReviewAction.RejectAdjustment => "Indica el motivo del rechazo en hasta 500 caracteres.",
                _ => "Indica el motivo de la aprobación en hasta 500 caracteres."
            });

        using var database = OpenForReviews();
        return database.Transaction(() =>
        {
            var effective = EffectiveIdentity(database, actor);
            if (!cancel && !effective.CanApprove)
                throw new ReviewPermissionException("Este usuario no tiene permiso para decidir sobre ajustes.");
            var operation = ReadReviewOperation(database, operationId);
            var review = ReadCase(database, operation);
            var payload = JsonSerializer.Serialize(command);
            if (IsReviewReplay(database, operationId, command.Id, payload, action, actor))
                return review;
            if (review.PendingAdjustment is not { } request || request.Id != command.RequestId ||
                review.Version != command.ExpectedVersion)
                throw new ReviewRejectedException("La solicitud cambió o ya fue tramitada. Actualiza el caso.");
            if (request.ActorId is null)
                throw new ReviewRejectedException("La solicitud anterior queda pendiente porque carece de identidad verificable.");
            if (cancel && request.ActorId != actor.Id)
                throw new ReviewPermissionException("Solo el solicitante puede cancelar el ajuste.");
            if (!cancel && request.ActorId == actor.Id)
                throw new ReviewPermissionException("Solo otra persona autorizada puede decidir sobre la solicitud.");
            if (action != ReviewAction.ApproveAdjustment)
            {
                var decision = new ReviewEvent(command.Id, review.Version + 1, action, effective.Name,
                    DateTimeOffset.UtcNow, reason, null, null, null, null, actor.Id, AdjustmentRequestId: request.Id);
                InsertReview(database, operationId, payload, decision);
                return review with { History = [.. review.History, decision] };
            }
            if (request.StockRevision is null)
                throw new ReviewRejectedException("La solicitud anterior queda pendiente porque carece de una referencia de saldo verificable.");
            if (!review.HasCompatibleStock || review.CurrentUnit is not { } unit || request.Unit != unit ||
                review.CurrentBalance is not long before || request.BalanceAtReview != before ||
                review.StockRevision != request.StockRevision || request.PhysicalCount is not long after ||
                request.AdjustmentDelta is not long delta || after < 0 || delta == 0 || after - before != delta)
                throw new ReviewRejectedException("Las existencias o la unidad cambiaron desde la solicitud. El caso queda abierto para revisión.");

            var adjustmentId = Guid.NewGuid();
            var entry = new ReviewEvent(command.Id, review.Version + 1, ReviewAction.ApproveAdjustment, effective.Name,
                DateTimeOffset.UtcNow, reason, after, unit, before, delta, actor.Id, review.StockRevision,
                request.Id, adjustmentId, after);
            database.Execute("""
                INSERT INTO sync_adjustment(id, request_id, operation_id, sku, delta, unit_symbol,
                    unit_version, precision, balance_before, balance_after)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """, adjustmentId.ToString("D"), request.Id.ToString("D"), operationId.ToString("D"), operation.Sku,
                Number(delta), unit.Symbol, Number(unit.Version), Number(unit.Precision), Number(before), Number(after));
            WriteBalance(database, operation.Sku, after);
            InsertReview(database, operationId, payload, entry);
            return ReadCase(database, operation);
        });
    }

    private SyncOperation ReadReviewOperation(PlatformDatabase database, Guid operationId)
    {
        var original = database.Query("SELECT payload, decision FROM sync_receipt WHERE id = ?",
            operationId.ToString("D")).SingleOrDefault();
        if (original is null || original[1] == SyncDecision.Applied.ToString())
            throw new KeyNotFoundException();
        var operation = ReadOperation(original[0]);
        return IsReviewDevice(operation.Device) ? operation : throw new KeyNotFoundException();
    }

    private static bool IsReviewReplay(PlatformDatabase database, Guid operationId, Guid id, string request, ReviewAction action,
        ReviewIdentity actor)
    {
        var existing = database.Query("SELECT operation_id, request, event FROM sync_review_event WHERE id = ?",
            id.ToString("D")).SingleOrDefault();
        if (existing is null)
            return false;
        if (existing[0] == operationId.ToString("D") && existing[1] == request &&
            ReadReviewEvent(existing[2]) is { } entry && entry.ActorId == actor.Id && entry.Action == action)
            return true;
        throw new ReviewRejectedException("Identificador de revisión ya usado con otros datos.");
    }

    private static void InsertReview(PlatformDatabase database, Guid operationId, string request, ReviewEvent entry) =>
        database.Execute("""
            INSERT INTO sync_review_event(id, operation_id, version, request, event)
            VALUES (?, ?, ?, ?, ?)
            """, entry.Id.ToString("D"), operationId.ToString("D"), Number(entry.Version), request,
            JsonSerializer.Serialize(entry));

    private static long? ReadPhysicalCount(ReviewCommand command, ReconciliationCase review, string sku)
    {
        if (command.Action == ReviewAction.KeepOpen && string.IsNullOrWhiteSpace(command.PhysicalCount))
            return null;
        if (!review.HasCompatibleStock || review.CurrentUnit is not { } unit)
            throw new ReviewRejectedException("El producto o la unidad aún requieren revisión. Guarda el caso abierto.");
        if (command.ExpectedBalance != review.CurrentBalance || command.ExpectedUnit != unit)
            throw new ReviewRejectedException("Cambió el saldo o la unidad de la API. Actualiza el caso y verifica el recuento.");
        try
        {
            return InventoryQuantity.Parse(new Product(sku, "", unit, 0, 0), command.PhysicalCount ?? "", allowZero: true);
        }
        catch (ArgumentException)
        {
            throw new ArgumentException($"Indica un recuento válido de 0 a 1 000 000 con hasta {unit.Precision} decimales.");
        }
    }

    private static ReconciliationCase ReadCase(PlatformDatabase database, SyncOperation operation)
    {
        var stock = database.Query("""
            SELECT s.symbol, s.unit_version, s.precision, s.balance, COALESCE(r.revision, 0)
            FROM sync_balance s LEFT JOIN sync_stock_revision r ON r.sku = s.sku
            WHERE s.sku = ?
            """,
            operation.Sku).SingleOrDefault();
        var unit = stock is null ? null : new MovementUnit(stock[0], (int)Parse(stock[1]), (int)Parse(stock[2]));
        return new ReconciliationCase(operation.Id, unit is not null && unit == operation.Unit,
            unit, stock is null ? null : Parse(stock[3]), ReadReviewHistory(database, operation.Id), stock is null ? null : Parse(stock[4]));
    }

    private static ReviewEvent[] ReadReviewHistory(PlatformDatabase database, Guid operationId) =>
        database.Query("SELECT event FROM sync_review_event WHERE operation_id = ? ORDER BY version", operationId.ToString("D"))
            .Select(row => ReadReviewEvent(row[0])).ToArray();

    private static ReviewEvent ReadReviewEvent(string payload) => JsonSerializer.Deserialize<ReviewEvent>(payload) ??
        throw new InvalidDataException("La revisión guardada está incompleta.");

    private static SyncOperation ReadOperation(string payload) => JsonSerializer.Deserialize<SyncOperation>(payload) ??
        throw new InvalidDataException("El movimiento original está incompleto.");

    private PlatformDatabase OpenForReviews()
    {
        var database = OpenForPermissions();
        try
        {
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_review_event(
                    id TEXT PRIMARY KEY, operation_id TEXT NOT NULL REFERENCES sync_receipt(id),
                    version INTEGER NOT NULL, request TEXT NOT NULL, event TEXT NOT NULL,
                    UNIQUE(operation_id, version)
                )
                """);
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_adjustment(
                    id TEXT PRIMARY KEY, request_id TEXT NOT NULL UNIQUE REFERENCES sync_review_event(id),
                    operation_id TEXT NOT NULL REFERENCES sync_receipt(id), sku TEXT NOT NULL REFERENCES sync_balance(sku),
                    delta INTEGER NOT NULL CHECK(delta <> 0), unit_symbol TEXT NOT NULL, unit_version INTEGER NOT NULL,
                    precision INTEGER NOT NULL, balance_before INTEGER NOT NULL CHECK(balance_before >= 0),
                    balance_after INTEGER NOT NULL CHECK(balance_after >= 0)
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
