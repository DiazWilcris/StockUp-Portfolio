using System.Globalization;

namespace StockUp.App.Inventory;

internal enum Simulation { NoResponse, Accepted, Review }

internal sealed record Movement(string Id, DateTimeOffset RecordedAt, MovementKind Kind, long Units, bool Held,
    MovementUnit? Unit, string Note = "");
internal sealed record Receipt(string OperationId, Simulation Result, DateTimeOffset RecordedAt);
internal sealed record InventoryView(decimal Balance, IReadOnlyList<Movement> Movements, IReadOnlyList<Receipt> Receipts,
    ConfirmedStock? Confirmed = null, DateTimeOffset? ConfirmedAt = null)
{
    public Receipt? LastReceipt(string id) => Receipts.LastOrDefault(receipt => receipt.OperationId == id);
}

internal sealed partial class InventoryStore(string databasePath)
{
    private const int SchemaVersion = 1;
    internal static IReadOnlyList<Product> Products { get; } = Array.AsReadOnly(new Product[]
    {
        new("000125", "Café molido", new("bolsa", 1, 0), 350m, 5m),
        new("000126", "Arroz a granel", new("kg", 1, 2), 65m, 2m)
    });

    private readonly object _gate = new();

    internal InventoryView Read(Product product, bool reconcile = false)
    {
        lock (_gate)
        {
            using var db = reconcile ? OpenWithSyncReceipts() : Open();
            var movements = ReadMovements(db, product.Sku);
            var receipts = db.Query("""
                SELECT r.operation_id, r.result, r.created_at FROM simulation_receipt r
                JOIN movement m ON m.id = r.operation_id WHERE m.sku = ? ORDER BY r.sequence
                """, product.Sku).Select(row => new Receipt(row[0], Enum.Parse<Simulation>(row[1]), ParseDate(row[2]))).ToArray();
            var view = new InventoryView(ReadBalance(product, movements), movements, receipts);
            if (!reconcile)
                return view;
            var stock = ReconcileStock(db, product, movements);
            return view with { Balance = stock.Balance, Confirmed = stock.Confirmed, ConfirmedAt = stock.ObservedAt };
        }
    }

    internal Movement Save(Product product, MovementKind kind, string quantity, Guid operationId, string note = "",
        ReviewIdentity? actor = null, bool reconcile = false)
    {
        if (actor is { CanRecordMovements: false })
            throw new InvalidOperationException("Tu cuenta no tiene permiso para registrar entradas o salidas.");
        if (!Enum.IsDefined(kind) || operationId == Guid.Empty)
            throw new ArgumentException("La operación necesita un tipo y un identificador válidos.");
        if (product.Unit.Version <= 0 || product.Precision is < 0 or > 6 || string.IsNullOrWhiteSpace(product.Unit.Symbol))
            throw new ArgumentException("La unidad del producto necesita una versión y una precisión válidas.");
        var units = ParseQuantity(product, quantity);
        note = note.Trim();
        if (note.Length > 180)
            throw new ArgumentException("Usa hasta 180 caracteres para la observación.");
        var amount = Amount(product, units);
        var id = operationId.ToString("D");
        lock (_gate)
        {
            using var db = reconcile ? OpenWithSyncReceipts() : Open();
            return db.Transaction(() =>
            {
                if (actor is not null)
                    EnsureMovementAuthorizationTable(db);
                var existing = db.Query("""
                    SELECT id, created_at, kind, quantity, held, unit_version, unit_precision, unit_symbol, sku
                    FROM movement WHERE id = ?
                    """, id).SingleOrDefault();
                if (existing is not null)
                {
                    var original = ReadMovement(existing) with { Note = ReadNote(db, id) };
                    var savedAuthor = actor is null ? null : db.Query(
                        "SELECT user_id FROM movement_authorization WHERE operation_id = ?", id).SingleOrDefault()?[0];
                    if (existing[8] != product.Sku || original.Kind != kind || Amount(product, original) != amount ||
                        original.Note != note || (original.Unit is not null && original.Unit != product.Unit) ||
                        (actor is not null && savedAuthor != actor.Id))
                        throw new InvalidOperationException("El identificador ya pertenece a un movimiento distinto.");
                    return original;
                }

                if (!product.Active)
                    throw new InvalidOperationException("El producto está inactivo.");
                var movements = ReadMovements(db, product.Sku);
                var balance = reconcile ? ReconcileStock(db, product, movements).Balance : ReadBalance(product, movements);
                var held = kind == MovementKind.Exit && amount > balance;
                return InsertMovement(db, product, id, kind, units, held, DateTimeOffset.UtcNow, note, actor);
            });
        }
    }

    private static Movement InsertMovement(PlatformDatabase db, Product product, string id, MovementKind kind, long units,
        bool held, DateTimeOffset recordedAt, string note = "", ReviewIdentity? actor = null)
    {
        db.Execute("""
            INSERT INTO movement(id, sku, kind, quantity, held, created_at, unit_version, unit_precision, unit_symbol)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
            """, id, product.Sku, kind.ToString(), units.ToString(CultureInfo.InvariantCulture),
            held ? "1" : "0", recordedAt.ToString("O"), product.Unit.Version.ToString(CultureInfo.InvariantCulture),
            product.Precision.ToString(CultureInfo.InvariantCulture), product.Unit.Symbol);
        if (note.Length != 0)
            db.Execute("INSERT INTO movement_note(operation_id, note) VALUES (?, ?)", id, note);
        if (actor is not null)
            db.Execute("INSERT INTO movement_authorization(operation_id, user_id, permission_version) VALUES (?, ?, ?)",
                id, actor.Id, actor.PermissionVersion.ToString(CultureInfo.InvariantCulture));
        return new Movement(id, recordedAt, kind, units, held, product.Unit, note);
    }

    internal void Simulate(string id, Simulation result)
    {
        if (!Enum.IsDefined(result))
            throw new ArgumentException("Elige una respuesta simulada válida.");
        lock (_gate)
        {
            using var db = Open();
            db.Transaction(() =>
            {
                var movement = db.Query("SELECT held FROM movement WHERE id = ?", id).SingleOrDefault()
                    ?? throw new InvalidOperationException("El movimiento ya no está disponible.");
                if (movement[0] == "1" && result == Simulation.Accepted)
                    throw new InvalidOperationException("Una salida retenida requiere revisión.");
                var previous = db.Query("""
                    SELECT result FROM simulation_receipt WHERE operation_id = ? ORDER BY sequence DESC LIMIT 1
                    """, id).SingleOrDefault();
                if (previous?[0] != result.ToString())
                {
                    db.Execute("""
                        INSERT INTO simulation_receipt(operation_id, result, created_at) VALUES (?, ?, ?)
                        """, id, result.ToString(), DateTimeOffset.UtcNow.ToString("O"));
                }
                return true;
            });
        }
    }

    internal static long ParseQuantity(Product product, string text, bool allowZero = false) =>
        InventoryQuantity.Parse(product, text, allowZero);

    internal static decimal Amount(Product product, long quantity) => InventoryQuantity.Amount(product, quantity);

    internal static decimal Amount(Product product, Movement movement) =>
        InventoryQuantity.Amount(movement.Units, movement.Unit?.Precision ?? LegacyScaleDigits(product.Sku));

    // These are the storage scales of the two fixed SKUs in versions 0.1–0.3.
    // Reading an old quantity never assigns unit metadata to that movement.
    private static int LegacyScaleDigits(string sku) => sku switch
    {
        "000125" => 0,
        "000126" => 2,
        _ => throw new InvalidOperationException("No se conoce el formato de almacenamiento anterior para este SKU.")
    };

    private static Movement[] ReadMovements(PlatformDatabase db, string sku) => db.Query("""
        SELECT m.id, m.created_at, m.kind, m.quantity, m.held, m.unit_version, m.unit_precision, m.unit_symbol, COALESCE(n.note, '')
        FROM movement m LEFT JOIN movement_note n ON n.operation_id = m.id
        WHERE m.sku = ? ORDER BY sequence
        """, sku).Select(row => ReadMovement(row) with { Note = row[8] }).ToArray();

    private static string ReadNote(PlatformDatabase db, string id) =>
        db.Query("SELECT note FROM movement_note WHERE operation_id = ?", id).SingleOrDefault()?[0] ?? "";

    private static decimal ReadBalance(Product product, IReadOnlyList<Movement> movements)
    {
        if (movements.Any(m => m.Unit is { } unit && unit.Symbol != product.Unit.Symbol))
            throw new InvalidOperationException("El historial contiene una unidad distinta a la del producto.");
        return movements.Where(m => !m.Held)
            .Sum(m => m.Kind == MovementKind.Entry ? Amount(product, m) : -Amount(product, m));
    }

    private PlatformDatabase Open()
    {
        var db = new PlatformDatabase(databasePath);
        try
        {
            db.Execute("PRAGMA foreign_keys = ON");
            var version = ReadSchemaVersion(db);
            if (version == 0)
            {
                db.Transaction(() =>
                {
                    // Recheck after obtaining the write lock, in case another instance migrated first.
                    var lockedVersion = ReadSchemaVersion(db);
                    if (lockedVersion == 0)
                        MigrateUnitMetadata(db);
                    else if (lockedVersion != SchemaVersion)
                        throw new InvalidOperationException("La versión de la base local no es compatible.");
                    return true;
                });
            }
            else if (version != SchemaVersion)
                throw new InvalidOperationException("La versión de la base local no es compatible.");
            db.Execute("""
                CREATE TABLE IF NOT EXISTS movement_note (
                    operation_id TEXT PRIMARY KEY REFERENCES movement(id),
                    note TEXT NOT NULL
                )
                """);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static int ReadSchemaVersion(PlatformDatabase db) =>
        int.Parse(db.Query("PRAGMA user_version").Single()[0], CultureInfo.InvariantCulture);

    private static void MigrateUnitMetadata(PlatformDatabase db)
    {
        db.Execute("""
                CREATE TABLE IF NOT EXISTS movement (
                    sequence INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    sku TEXT NOT NULL,
                    kind TEXT NOT NULL CHECK(kind IN ('Entry', 'Exit')),
                    quantity INTEGER NOT NULL CHECK(quantity > 0),
                    held INTEGER NOT NULL CHECK(held IN (0, 1)),
                    created_at TEXT NOT NULL
                )
                """);
        db.Execute("""
                CREATE TABLE IF NOT EXISTS simulation_receipt (
                    sequence INTEGER PRIMARY KEY,
                    operation_id TEXT NOT NULL REFERENCES movement(id),
                    result TEXT NOT NULL CHECK(result IN ('NoResponse', 'Accepted', 'Review')),
                    created_at TEXT NOT NULL
                )
                """);
        db.Execute("""
            ALTER TABLE movement ADD COLUMN unit_version INTEGER
            CHECK(unit_version IS NULL OR (typeof(unit_version) = 'integer' AND unit_version > 0))
            """);
        ObserveMigrationStep("unit_version", db);
        db.Execute("""
            ALTER TABLE movement ADD COLUMN unit_precision INTEGER
            CHECK(unit_precision IS NULL OR (typeof(unit_precision) = 'integer' AND unit_precision BETWEEN 0 AND 6))
            """);
        db.Execute("""
            ALTER TABLE movement ADD COLUMN unit_symbol TEXT CHECK(
                (unit_version IS NULL AND unit_precision IS NULL AND unit_symbol IS NULL) OR
                (unit_version IS NOT NULL AND unit_precision IS NOT NULL AND unit_symbol IS NOT NULL AND length(unit_symbol) > 0)
            )
            """);
        db.Execute($"PRAGMA user_version = {SchemaVersion}");
        ObserveMigrationStep("user_version", db);
    }

    // Only the crash-test executables implement this hook. The app compiles without it.
    static partial void ObserveMigrationStep(string step, PlatformDatabase db);

    private static Movement ReadMovement(string[] row) => new(row[0], ParseDate(row[1]),
        Enum.Parse<MovementKind>(row[2]), long.Parse(row[3], CultureInfo.InvariantCulture), row[4] == "1",
        row[5].Length == 0 ? null : new MovementUnit(row[7], int.Parse(row[5], CultureInfo.InvariantCulture),
            int.Parse(row[6], CultureInfo.InvariantCulture)));

    private static DateTimeOffset ParseDate(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
}
