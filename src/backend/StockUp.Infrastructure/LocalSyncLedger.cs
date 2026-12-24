using System.Globalization;
using System.Text.Json;

namespace StockUp.Infrastructure;

// The local lab uses SQLite for the central inventory, independently of the device stores.
public sealed partial class LocalSyncLedger(string path, bool includeAndroid = false) : IInventorySync
{
    public void Seed(string sku, MovementUnit unit, long balance)
    {
        if (string.IsNullOrWhiteSpace(sku) || balance < 0 || unit.Version <= 0 ||
            unit.Precision is < 0 or > 6 || string.IsNullOrWhiteSpace(unit.Symbol))
            throw new ArgumentException("El saldo o la unidad de referencia no es válido.");
        using var database = Open();
        database.Execute("""
            INSERT INTO sync_balance(sku, symbol, unit_version, precision, balance)
            VALUES (?, ?, ?, ?, ?) ON CONFLICT(sku) DO NOTHING
            """, sku, unit.Symbol, Number(unit.Version), Number(unit.Precision), Number(balance));
    }

    public SyncResult Receive(SyncOperation operation, ReviewIdentity? actor = null) =>
        Process(operation, actor, onlineExit: false);

    public OnlineExitResponse RegisterOnlineExit(SyncOperation operation, ReviewIdentity actor)
    {
        MovementSubmission.RequireAuthorizedExit(operation);
        var result = Process(operation, actor, onlineExit: true);
        return new OnlineExitResponse(result.Decision, result.BalanceAfter,
            result.Decision == SyncDecision.Applied ? new SyncAcknowledgement(operation.Id, result) : null);
    }

    private SyncResult Process(SyncOperation operation, ReviewIdentity? actor, bool onlineExit)
    {
        MovementSubmission.Validate(operation);

        var id = operation.Id.ToString("D");
        var payload = JsonSerializer.Serialize(operation);
        using var database = actor is null ? Open() : OpenForPermissions();
        return database.Transaction(() =>
        {
            var effective = actor is null ? null : EffectiveIdentity(database, actor);
            if (effective is not null && operation.Authorization is { } authorization && authorization.UserId != effective.Id)
                throw new ReviewPermissionException("El movimiento pendiente pertenece a otra cuenta.");
            var stored = database.Query("""
                SELECT payload, decision, sequence, balance_after FROM sync_receipt WHERE id = ?
                """, id).SingleOrDefault();
            if (stored is not null)
            {
                if (stored[0] == payload)
                    return ReadResult(stored);

                if (onlineExit)
                    return new SyncResult(SyncDecision.IdConflict, 0, null);
                database.Execute("""
                    INSERT INTO sync_id_conflict(operation_id, payload)
                    VALUES (?, ?) ON CONFLICT(operation_id, payload) DO NOTHING
                    """, id, payload);
                // The receipt sequence belongs to the original operation.
                return new SyncResult(SyncDecision.IdConflict, Parse(stored[2]), null);
            }

            if (effective is { CanRecordMovements: false } && operation.Authorization is null)
                throw new ReviewPermissionException("Tu cuenta no tiene permiso para registrar entradas o salidas.");
            var permissionChanged = effective is not null && operation.Authorization is { } recorded &&
                MovementRequiresPermissionReview(database, effective, recorded.PermissionVersion);
            var stock = database.Query("""
                SELECT symbol, unit_version, precision, balance FROM sync_balance WHERE sku = ?
                """, operation.Sku).SingleOrDefault();
            var (decision, balanceAfter) = permissionChanged
                ? (SyncDecision.PermissionChanged, (long?)null)
                : Evaluate(operation, stock);
            if (onlineExit && decision != SyncDecision.Applied)
                return new SyncResult(decision, 0, balanceAfter);
            if (decision == SyncDecision.Applied)
                WriteBalance(database, operation.Sku, balanceAfter!.Value);
            if (balanceAfter is long balance)
            {
                database.Execute("""
                    INSERT INTO sync_receipt(id, payload, decision, balance_after) VALUES (?, ?, ?, ?)
                    """, id, payload, decision.ToString(), Number(balance));
            }
            else
            {
                database.Execute("""
                    INSERT INTO sync_receipt(id, payload, decision, balance_after) VALUES (?, ?, ?, NULL)
                    """, id, payload, decision.ToString());
            }
            return ReadResult(database.Query("""
                SELECT payload, decision, sequence, balance_after FROM sync_receipt WHERE id = ?
                """, id).Single());
        });
    }

    public long? Balance(string sku)
    {
        using var database = Open();
        var row = database.Query("SELECT balance FROM sync_balance WHERE sku = ?", sku).SingleOrDefault();
        return row is null ? null : Parse(row[0]);
    }

    public StockReconciliation ReadConfirmedStock(StockPendingReference[] pending)
    {
        using var database = Open();
        return database.Transaction(() =>
        {
            var items = database.Query("""
                SELECT s.sku, s.symbol, s.unit_version, s.precision, s.balance, COALESCE(r.revision, 0)
                FROM sync_balance s LEFT JOIN sync_stock_revision r ON r.sku = s.sku
                ORDER BY s.sku
                """).Select(row => new ConfirmedStock(row[0],
                    new MovementUnit(row[1], checked((int)Parse(row[2])), checked((int)Parse(row[3]))),
                    Parse(row[4]), Parse(row[5]))).ToArray();
            var sequence = Parse(database.Query("SELECT COALESCE(MAX(sequence), 0) FROM sync_receipt").Single()[0]);
            var receipts = new List<SyncAcknowledgement>();
            foreach (var reference in pending)
            {
                var id = reference.Id.ToString("D");
                var row = database.Query("""
                    SELECT payload, decision, sequence, balance_after FROM sync_receipt WHERE id = ?
                    """, id).SingleOrDefault();
                if (row is null)
                    continue;
                if (StockPendingReference.FingerprintOf(row[0]) == reference.Fingerprint)
                    receipts.Add(new SyncAcknowledgement(reference.Id, ReadResult(row)));
                else if (database.Query("SELECT payload FROM sync_id_conflict WHERE operation_id = ?", id)
                    .Any(conflict => StockPendingReference.FingerprintOf(conflict[0]) == reference.Fingerprint))
                    receipts.Add(new SyncAcknowledgement(reference.Id, new SyncResult(SyncDecision.IdConflict, Parse(row[2]), null)));
            }
            return new StockReconciliation(new ConfirmedStockSnapshot(DateTimeOffset.UtcNow, items, sequence), receipts.ToArray());
        });
    }

    private static void WriteBalance(PlatformDatabase database, string sku, long balance)
    {
        database.Execute("UPDATE sync_balance SET balance = ? WHERE sku = ?", Number(balance), sku);
        database.Execute("""
            INSERT INTO sync_stock_revision(sku, revision) VALUES (?, 1)
            ON CONFLICT(sku) DO UPDATE SET revision = revision + 1
            """, sku);
    }

    private static (SyncDecision Decision, long? Balance) Evaluate(SyncOperation operation, string[]? stock)
    {
        var stockUnit = stock is null ? null : new MovementUnit(stock[0], (int)Parse(stock[1]), (int)Parse(stock[2]));
        return StockMovement.Evaluate(operation.Kind, operation.Quantity, operation.Unit, stockUnit,
            stock is null ? null : Parse(stock[3]));
    }

    private PlatformDatabase Open()
    {
        var database = new PlatformDatabase(path);
        try
        {
            database.Execute("PRAGMA foreign_keys = ON");
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_balance(
                    sku TEXT PRIMARY KEY, symbol TEXT NOT NULL, unit_version INTEGER NOT NULL,
                    precision INTEGER NOT NULL, balance INTEGER NOT NULL CHECK(balance >= 0)
                )
                """);
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_receipt(
                    sequence INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, payload TEXT NOT NULL,
                    decision TEXT NOT NULL, balance_after INTEGER
                )
                """);
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_stock_revision(
                    sku TEXT PRIMARY KEY REFERENCES sync_balance(sku), revision INTEGER NOT NULL
                )
                """);
            database.Execute("""
                CREATE TABLE IF NOT EXISTS sync_id_conflict(
                    operation_id TEXT NOT NULL REFERENCES sync_receipt(id), payload TEXT NOT NULL,
                    PRIMARY KEY(operation_id, payload)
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

    private static SyncResult ReadResult(string[] row) => new(
        Enum.Parse<SyncDecision>(row[1]), Parse(row[2]), row[3].Length == 0 ? null : Parse(row[3]));

    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);
    private static long Parse(string value) => long.Parse(value, CultureInfo.InvariantCulture);
}
