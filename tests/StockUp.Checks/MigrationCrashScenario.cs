using System.Text.Json;

namespace StockUp.App.Inventory;

internal static class MigrationCrashScenario
{
    private const string SelectMovements = """
        SELECT sequence, id, sku, kind, quantity, held, created_at FROM movement ORDER BY sequence
        """;
    private const string SelectReceipts = """
        SELECT sequence, operation_id, result, created_at FROM simulation_receipt ORDER BY sequence
        """;

    internal static void Run(string action, string directory)
    {
        Directory.CreateDirectory(directory);
        if (action == "prepare")
        {
            Prepare(directory);
            return;
        }
        if (action == "corrupt")
        {
            VerifyCorruptCopy(directory);
            return;
        }
        var options = action.Split('-');
        Require(options.Length == 2 && options[1] is "intermedia" or "precommit", "Acción de ensayo inválida.");
        var variant = options[1];
        var original = Path.Combine(directory, "original-v03.db");
        var copy = Path.Combine(directory, variant + ".db");
        var expected = File.ReadAllText(Path.Combine(directory, "referencia.json"));
        switch (options[0])
        {
            case "interrumpir":
                Require(!File.Exists(Path.Combine(directory, variant + "-interrumpir.json")), "La copia ya se interrumpió.");
                InventoryStore.PauseMigrationAt(variant == "intermedia" ? "unit_version" : "user_version",
                    Path.Combine(directory, variant + "-interrumpir.json"));
                _ = new InventoryStore(copy).Read(InventoryStore.Products[0]);
                throw new InvalidOperationException("La migración terminó sin alcanzar el punto de corte.");
            case "comprobar":
                Inspect(copy, original, expected, directory, variant);
                return;
            case "recuperar":
                Recover(copy, original, expected, directory, variant);
                return;
            default:
                throw new ArgumentException("Acción desconocida.");
        }
    }

    private static void Prepare(string directory)
    {
        var original = Path.Combine(directory, "original-v03.db");
        Require(!File.Exists(original), "El ensayo debe empezar en un directorio nuevo.");
        using (var db = new PlatformDatabase(original))
        {
            db.Execute("PRAGMA foreign_keys = ON");
            db.Execute("""
                CREATE TABLE movement (
                    sequence INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, sku TEXT NOT NULL,
                    kind TEXT NOT NULL CHECK(kind IN ('Entry', 'Exit')), quantity INTEGER NOT NULL CHECK(quantity > 0),
                    held INTEGER NOT NULL CHECK(held IN (0, 1)), created_at TEXT NOT NULL
                )
                """);
            db.Execute("""
                CREATE TABLE simulation_receipt (
                    sequence INTEGER PRIMARY KEY,
                    operation_id TEXT NOT NULL REFERENCES movement(id),
                    result TEXT NOT NULL CHECK(result IN ('NoResponse', 'Accepted', 'Review')),
                    created_at TEXT NOT NULL
                )
                """);

            const string insert = "INSERT INTO movement(id, sku, kind, quantity, held, created_at) VALUES (?, ?, ?, ?, ?, ?)";
            const string riceEntry = "10000000-0000-4000-8000-000000000001";
            const string riceExit = "10000000-0000-4000-8000-000000000002";
            const string heldExit = "10000000-0000-4000-8000-000000000003";
            const string coffeeEntry = "10000000-0000-4000-8000-000000000004";
            db.Execute(insert, riceEntry, "000126", "Entry", "1025", "0", "2026-01-01T10:00:00+00:00");
            db.Execute(insert, riceExit, "000126", "Exit", "315", "0", "2026-01-01T10:01:00+00:00");
            db.Execute(insert, heldExit, "000126", "Exit", "811", "1", "2026-01-01T10:02:00+00:00");
            db.Execute(insert, coffeeEntry, "000125", "Entry", "5", "0", "2026-01-01T10:03:00+00:00");
            const string receipt = "INSERT INTO simulation_receipt(operation_id, result, created_at) VALUES (?, ?, ?)";
            db.Execute(receipt, heldExit, "Review", "2026-01-01T10:04:00+00:00");
            db.Execute(receipt, riceEntry, "NoResponse", "2026-01-01T10:05:00+00:00");
            File.WriteAllText(Path.Combine(directory, "referencia.json"), Snapshot(db));
            WriteResult(directory, "prepare", new { Movements = 4, Receipts = 2, Schema = 0 });
        }
        File.Copy(original, Path.Combine(directory, "intermedia.db"));
        File.Copy(original, Path.Combine(directory, "precommit.db"));
    }

    private static void Inspect(string copy, string original, string expected, string directory, string variant)
    {
        Require(File.Exists(Path.Combine(directory, variant + "-interrumpir.json")), "Falta la prueba del punto de corte.");
        var journalPresent = File.Exists(copy + "-journal") || File.Exists(copy + "-wal");
        using (var db = new PlatformDatabase(copy))
        {
            Require(Integrity(db) == "ok", "Falló la integridad después de interrumpir la migración.");
            Require(Version(db) == "0", "La versión de esquema avanzó pese a la interrupción.");
            Require(!db.Query("PRAGMA table_info(movement)").Any(row => row[1].StartsWith("unit_", StringComparison.Ordinal)),
                "Quedaron columnas parcialmente migradas.");
            Require(Snapshot(db) == expected, "La copia cambió los movimientos o respuestas originales.");
        }
        VerifyOriginal(original, expected);
        WriteResult(directory, variant + "-comprobar", new
        {
            JournalBeforeOpen = journalPresent,
            SchemaAfterCrash = 0,
            Integrity = "ok",
            OriginalUnchanged = true,
            ExactRows = true
        });
    }

    private static void Recover(string copy, string original, string expected, string directory, string variant)
    {
        Require(File.Exists(Path.Combine(directory, variant + "-comprobar.json")), "Falta verificar la reversión.");
        var store = new InventoryStore(copy);
        var coffee = store.Read(InventoryStore.Products[0]);
        var rice = store.Read(InventoryStore.Products[1]);
        Require(coffee.Balance == 5m && rice.Balance == 7.10m, "Cambió el saldo de la copia recuperada.");
        Require(coffee.Movements.Count == 1 && rice.Movements.Count == 3 &&
            rice.Movements.Count(movement => movement.Held) == 1, "Cambió el historial recuperado.");
        Require(coffee.Movements.Concat(rice.Movements).All(movement => movement.Unit is null),
            "La recuperación asignó metadata a movimientos anteriores.");
        using (var db = new PlatformDatabase(copy))
        {
            Require(Integrity(db) == "ok" && Version(db) == "1", "La migración repetida no terminó correctamente.");
            Require(Snapshot(db) == expected, "Cambió el contenido de los movimientos o respuestas.");
            var metadata = db.Query("SELECT unit_symbol, unit_version, unit_precision FROM movement ORDER BY sequence");
            Require(metadata.Count == 4 && metadata.All(row => row.All(string.IsNullOrEmpty)), "Hay metadata histórica inventada.");
        }
        VerifyOriginal(original, expected);
        WriteResult(directory, variant + "-recuperar", new
        {
            Schema = 1,
            Integrity = "ok",
            OriginalUnchanged = true,
            ExactRows = true,
            Movements = 4,
            Held = 1,
            Receipts = 2,
            Coffee = coffee.Balance,
            Rice = rice.Balance,
            LegacyMetadataUnknown = true
        });
    }

    private static void VerifyCorruptCopy(string directory)
    {
        var original = Path.Combine(directory, "original-v03.db");
        var copy = Path.Combine(directory, "corrupt-copy.db");
        var expected = File.ReadAllText(Path.Combine(directory, "referencia.json"));
        File.Copy(original, copy);
        using (var file = File.OpenWrite(copy))
        {
            file.Write("DATOS_DE_PRUEBA_DANADOS"u8);
            file.Flush(flushToDisk: true);
        }

        var damaged = File.ReadAllBytes(copy);
        var originalBytes = File.ReadAllBytes(original);
        var attempts = new List<object>();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            Exception? failure = null;
            try
            {
                _ = new InventoryStore(copy).Read(InventoryStore.Products[0]);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            var after = File.Exists(copy) ? File.ReadAllBytes(copy) : null;
            var preserved = after is not null && damaged.AsSpan().SequenceEqual(after);
            attempts.Add(new
            {
                Attempt = attempt,
                Error = failure?.GetType().FullName,
                CorruptionReported = IsExpectedCorruption(failure),
                BytesPreserved = preserved,
                BeforeSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(damaged)),
                AfterSha256 = after is null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(after))
            });
            WriteResult(directory, "corrupt", new { Attempts = attempts, ReferencePreserved = false });
            Require(IsExpectedCorruption(failure), "La copia dañada no informó un error de corrupción.");
            Require(preserved, "La apertura modificó o sustituyó la copia dañada.");
        }

        VerifyOriginal(original, expected);
        Require(originalBytes.AsSpan().SequenceEqual(File.ReadAllBytes(original)), "Cambió el archivo de referencia.");
        WriteResult(directory, "corrupt", new { Attempts = attempts, ReferencePreserved = true });
    }

    private static bool IsExpectedCorruption(Exception? exception)
    {
#if ANDROID
        return exception is global::Android.Database.Sqlite.SQLiteDatabaseCorruptException;
#else
        return exception is InvalidOperationException { Message: string message } &&
            (message.StartsWith("SQLite 11:", StringComparison.Ordinal) || message.StartsWith("SQLite 26:", StringComparison.Ordinal));
#endif
    }

    private static void VerifyOriginal(string original, string expected)
    {
        using var db = new PlatformDatabase(original);
        Require(Version(db) == "0" && Integrity(db) == "ok" && Snapshot(db) == expected,
            "Cambió la base de referencia.");
    }

    private static string Integrity(PlatformDatabase db) => db.Query("PRAGMA quick_check").Single()[0];
    private static string Version(PlatformDatabase db) => db.Query("PRAGMA user_version").Single()[0];
    private static string Snapshot(PlatformDatabase db) =>
        JsonSerializer.Serialize(new { Movements = db.Query(SelectMovements), Receipts = db.Query(SelectReceipts) });

    internal static void WriteResult(string directory, string stage, object result)
    {
        var json = JsonSerializer.Serialize(result);
        using var file = File.Create(Path.Combine(directory, stage + ".json"));
        file.Write(System.Text.Encoding.UTF8.GetBytes(json));
        file.Flush(flushToDisk: true);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

internal sealed partial class InventoryStore
{
    private static string? _pausedStep;
    private static string? _pauseEvidencePath;

    internal static void PauseMigrationAt(string step, string path)
    {
        _pausedStep = step;
        _pauseEvidencePath = path;
    }

    static partial void ObserveMigrationStep(string step, PlatformDatabase db)
    {
        if (step != _pausedStep || _pauseEvidencePath is not { } evidencePath)
            return;

        MigrationCrashScenario.WriteResult(Path.GetDirectoryName(evidencePath)!,
            Path.GetFileNameWithoutExtension(evidencePath), new
            {
                Step = step,
                Process = Environment.ProcessId,
                VersionInTransaction = db.Query("PRAGMA user_version").Single()[0],
                ColumnsInTransaction = db.Query("PRAGMA table_info(movement)").Select(row => row[1]).ToArray()
            });
        // An external process kills the host while the transaction is still open.
        Thread.Sleep(Timeout.Infinite);
    }
}
