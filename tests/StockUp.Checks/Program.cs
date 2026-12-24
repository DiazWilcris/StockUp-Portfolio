using StockUp.App.Inventory;

if (args is [("--serve-sync-desktop" or "--serve-sync-pair") and var scenario, var session])
{
    await SyncDesktopDemo.ServeAsync(SyncLabSession.ParseId(session), paired: scenario == "--serve-sync-pair");
    return;
}

if (args is ["--sync-http"])
{
    await SyncHttpDemo.RunAsync();
    return;
}

if (args is ["--backup-restore"])
{
    await BackupRestoreDemo.RunAsync();
    return;
}

if (args is ["--restore-pair-fixture", var fixture])
{
    BackupRestoreDemo.RestorePairedFixture(SyncLabSession.ParseId(fixture));
    return;
}

if (args is ["--sync-demo"])
{
    await SyncDemo.RunAsync();
    return;
}

if (args is ["migration-crash", var action, var testDirectory])
{
    MigrationCrashScenario.Run(action, testDirectory);
    return;
}

var directory = Directory.CreateTempSubdirectory("StockUp-");
var path = Path.Combine(directory.FullName, "checks.db");
try
{
    var store = new InventoryStore(path);
    var coffee = InventoryStore.Products[0];
    var rice = InventoryStore.Products[1];
    Check(store.Read(coffee).Balance == 0m, "Saldo inicial ficticio de cero");
    var entry = store.Save(coffee, MovementKind.Entry, "10", Guid.NewGuid());
    var exitId = Guid.NewGuid();
    var exit = store.Save(coffee, MovementKind.Exit, "3", exitId);
    store.Save(coffee, MovementKind.Exit, "2", Guid.NewGuid());

    store = new InventoryStore(path);
    var view = store.Read(coffee);
    Check(view.Balance == 5m && view.Movements.Count == 3, "Reapertura conserva saldo de 5 y los tres movimientos");
    Check(view.Movements[0].Id == entry.Id && view.Movements[1].Id == exit.Id, "Identificadores persisten al reabrir");

    store.Save(coffee, MovementKind.Exit, "3", exitId);
    Check(store.Read(coffee).Movements.Count == 3, "Reintento idéntico no duplica movimientos");
    Reject<InvalidOperationException>(() => store.Save(coffee, MovementKind.Exit, "4", exitId));
    Check(store.Read(coffee).Balance == 5m, "ID repetido con datos distintos conserva el original");

    var held = store.Save(coffee, MovementKind.Exit, "6", Guid.NewGuid());
    Check(held.Held && store.Read(coffee).Balance == 5m && store.Read(coffee).Movements.Count == 4,
        "Salida superior al saldo queda registrada para revisión");
    Reject<InvalidOperationException>(() => store.Simulate(held.Id, Simulation.Accepted));
    store.Simulate(held.Id, Simulation.Review);
    Check(store.Read(coffee).LastReceipt(held.Id)?.Result == Simulation.Review, "Salida retenida admite revisión simulada");

    store.Simulate(entry.Id, Simulation.NoResponse);
    store.Simulate(entry.Id, Simulation.Accepted);
    store.Simulate(entry.Id, Simulation.Accepted);
    view = new InventoryStore(path).Read(coffee);
    Check(view.Receipts.Count == 3 && view.LastReceipt(entry.Id)?.Result == Simulation.Accepted
          && view.Balance == 5m && view.Movements.Count == 4, "Simulación persistente sin efecto duplicado en existencias");

    Reject<ArgumentException>(() => store.Save(coffee, MovementKind.Entry, "1,5", Guid.NewGuid()));
    Reject<ArgumentException>(() => store.Save(rice, MovementKind.Entry, "0", Guid.NewGuid()));
    Reject<ArgumentException>(() => store.Save(rice, MovementKind.Entry, "1,234", Guid.NewGuid()));
    Check(store.Read(coffee).Movements.Count == 4 && store.Read(rice).Movements.Count == 0,
        "Cantidad inválida no altera el historial");

    store.Save(rice, MovementKind.Entry, "1,25", Guid.NewGuid());
    store.Save(rice, MovementKind.Exit, "0.10", Guid.NewGuid());
    Check(store.Read(rice).Balance == 1.15m && store.Read(coffee).Balance == 5m,
        "Cantidades fraccionarias exactas y saldos separados por SKU");

    using (var db = new PlatformDatabase(path))
    {
        Reject<InvalidOperationException>(() => db.Transaction<bool>(() =>
        {
            db.Execute("""
                INSERT INTO movement(id, sku, kind, quantity, held, created_at)
                VALUES ('rollback-test', '000125', 'Entry', 50, 0, '2026-12-21T00:00:00Z')
                """);
            throw new InvalidOperationException("Fallo simulado antes de confirmar.");
        }));
    }
    Check(store.Read(coffee).Balance == 5m && store.Read(coffee).Movements.Count == 4,
        "SQLite revierte la escritura ante una interrupción de transacción");

    var duplicateAmount = new Guid("ceaf3e99-33cf-4b23-a1f2-ce1b87a1f455");
    store.Save(rice, MovementKind.Entry, "1,25", duplicateAmount);
    Check(store.Read(rice).Balance == 2.4m && store.Read(rice).Movements.Count == 3,
        "B08: las operaciones legítimas con la misma cantidad e ID distinto se conservan");

    using (var db = new PlatformDatabase(path))
    {
        db.Execute("UPDATE movement SET created_at = ? WHERE id = ?", "2000-01-01T00:00:00Z", duplicateAmount.ToString());
        db.Execute("CREATE TABLE disk_pressure(payload BLOB)");
        db.Execute("CREATE TRIGGER simulate_full BEFORE INSERT ON movement BEGIN INSERT INTO disk_pressure(payload) VALUES (randomblob(65536)); END");
    }
    Check(store.Read(rice).Movements.Last().Id == duplicateAmount.ToString(),
        "B10: un reloj atrasado no cambia el orden local del historial");

    using (var db = new PlatformDatabase(path))
    {
        var pageCount = db.Query("PRAGMA page_count").Single()[0];
        db.Query("PRAGMA max_page_count = " + pageCount);
        Reject<InvalidOperationException>(() => db.Transaction(() =>
        {
            db.Execute("INSERT INTO disk_pressure(payload) VALUES (randomblob(1048576))");
            return true;
        }));
        Check(db.Query("SELECT COUNT(*) FROM disk_pressure").Single()[0] == "0",
            "B07: falta de espacio simulada en SQLite sin escritura parcial");
    }

    var damaged = Path.Combine(directory.FullName, "damaged.db");
    File.Copy(path, damaged);
    using (var damagedFile = File.OpenWrite(damaged))
    {
        damagedFile.Write("Cabecera dañada para la prueba"u8);
    }
    var originalContents = File.ReadAllBytes(damaged);
    Reject<InvalidOperationException>(() => new InventoryStore(damaged).Read(coffee));
    Check(File.ReadAllBytes(damaged).SequenceEqual(originalContents) && store.Read(coffee).Movements.Count == 4,
        "R04: base dañada detectada sin reemplazar ni alterar la copia");

    var deviceCopy = Path.Combine(directory.FullName, "disposable.db");
    File.Copy(path, deviceCopy);
    Check(new InventoryStore(deviceCopy).Read(coffee).Movements.Count == 4,
        "R05: copia de ensayo contiene registros pendientes antes del borrado");
    File.Delete(deviceCopy);
    Check(new InventoryStore(deviceCopy).Read(coffee).Movements.Count == 0 && store.Read(coffee).Movements.Count == 4,
        "R05: borrar la copia local elimina el historial de esa copia y deja intacto el original");
    VerifyUnitMigration(Path.Combine(directory.FullName, "legacy.db"), coffee, rice);
    VerifyCatalog(Path.Combine(directory.FullName, "catalog.db"), coffee);
}
finally
{
    foreach (var file in directory.EnumerateFiles())
        file.Delete();
    directory.Delete();
}

static void Check(bool condition, string label)
{
    if (!condition)
        throw new InvalidOperationException(label);
    Console.WriteLine($"OK  {label}");
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Se esperaba un error de tipo {typeof(T).Name}.");
}

static void VerifyCatalog(string path, Product coffee)
{
    var store = new InventoryStore(path);
    Check(store.ReadCatalog().Count == 4 && store.Read(coffee).Balance == 5m,
        "El catálogo de demostración carga existencias a partir de movimientos");
    var created = store.SaveProduct(coffee with { Sku = "000042", Name = "Producto ficticio" }, null);
    Reject<ArgumentException>(() => store.SaveProduct(created, null));
    var id = Guid.NewGuid();
    store.Save(created, MovementKind.Entry, "2", id, "Ensayo local");
    store.Save(created, MovementKind.Entry, "2", id, "Ensayo local");
    Reject<InvalidOperationException>(() => store.Save(created, MovementKind.Entry, "2", id, "Otro texto"));
    Reject<ArgumentException>(() => store.SaveProduct(created with { Unit = InventoryStore.CatalogUnits[2] }, created.Sku));
    store.SaveProduct(created with { Active = false }, created.Sku);
    var reopened = new InventoryStore(path);
    var inactive = reopened.ReadCatalog().Single(product => product.Sku == "000042");
    Check(!inactive.Active && reopened.Read(inactive).Balance == 2m &&
          reopened.Read(inactive).Movements.Single().Note == "Ensayo local",
        "Alta, desactivación, SKU con ceros y observación persisten sin duplicar el movimiento");
}

static void VerifyUnitMigration(string path, Product coffee, Product rice)
{
    var oldEntry = Guid.NewGuid();
    var oldExit = Guid.NewGuid();
    var oldCoffee = Guid.NewGuid();
    const string date = "2026-12-21T00:00:00.0000000+00:00";
    const string originalRows = "SELECT sequence, id, sku, kind, quantity, held, created_at FROM movement ORDER BY sequence";
    const string originalReceipts = "SELECT sequence, operation_id, result, created_at FROM simulation_receipt ORDER BY sequence";
    string[] originalMovementData;
    string[] originalReceiptData;
    using (var database = new PlatformDatabase(path))
    {
        database.Execute("""
            CREATE TABLE movement (
                sequence INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, sku TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('Entry', 'Exit')), quantity INTEGER NOT NULL CHECK(quantity > 0),
                held INTEGER NOT NULL CHECK(held IN (0,1)), created_at TEXT NOT NULL
            )
            """);
        database.Execute("""
            CREATE TABLE simulation_receipt (
                sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL REFERENCES movement(id),
                result TEXT NOT NULL CHECK(result IN ('NoResponse', 'Accepted', 'Review')), created_at TEXT NOT NULL
            )
            """);
        const string insert = "INSERT INTO movement(id,sku,kind,quantity,held,created_at) VALUES(?,?,?,?,?,?)";
        database.Execute(insert, oldEntry.ToString(), rice.Sku, "Entry", "710", "0", date);
        database.Execute(insert, oldExit.ToString(), rice.Sku, "Exit", "900", "1", date);
        database.Execute(insert, oldCoffee.ToString(), coffee.Sku, "Entry", "5", "0", date);
        database.Execute("INSERT INTO simulation_receipt(operation_id,result,created_at) VALUES(?,?,?)",
            oldExit.ToString(), "Review", date);
        originalMovementData = database.Query(originalRows).Select(row => string.Join('|', row)).ToArray();
        originalReceiptData = database.Query(originalReceipts).Select(row => string.Join('|', row)).ToArray();
    }

    var store = new InventoryStore(path);
    Check(store.Read(rice).Balance == 7.10m && store.Read(coffee).Balance == 5m,
        "La migración conserva el significado de las cantidades anteriores enteras y fraccionarias");
    Check(store.Read(rice).Movements.All(movement => movement.Unit is null) &&
          store.Read(coffee).Movements.All(movement => movement.Unit is null),
        "La migración deja sin registrar la metadata de unidad de movimientos anteriores");
    using (var database = new PlatformDatabase(path))
    {
        Check(database.Query(originalRows).Select(row => string.Join('|', row)).SequenceEqual(originalMovementData) &&
              database.Query(originalReceipts).Select(row => string.Join('|', row)).SequenceEqual(originalReceiptData),
            "La migración conserva los campos originales de movimientos y respuestas");
        Check(database.Query("""
            SELECT COUNT(*) FROM movement WHERE unit_symbol IS NULL AND unit_version IS NULL AND unit_precision IS NULL
            """).Single()[0] == "3", "SQLite mantiene NULL para símbolo, versión y precisión históricos");
        Check(database.Query("PRAGMA user_version").Single()[0] == "1", "SQLite registra la migración del esquema");
    }

    var coffeeEntry = store.Save(coffee, MovementKind.Entry, "2", Guid.NewGuid());
    var riceEntry = store.Save(rice, MovementKind.Entry, "1,25", Guid.NewGuid());
    var riceHeld = store.Save(rice, MovementKind.Exit, "9,50", Guid.NewGuid());
    Check(coffeeEntry.Unit is { Version: 1, Precision: 0, Symbol: "bolsa" } &&
          riceEntry.Unit is { Version: 1, Precision: 2, Symbol: "kg" } && riceHeld.Held && riceHeld.Unit == rice.Unit,
        "Las altas nuevas guardan unidad, versión y precisión incluso cuando quedan retenidas");

    var riceRevised = rice with { Unit = new MovementUnit("kg", 2, 1) };
    var revisedEntry = store.Save(riceRevised, MovementKind.Entry, "0,2", Guid.NewGuid());
    var reopened = new InventoryStore(path).Read(riceRevised);
    Check(revisedEntry.Unit == riceRevised.Unit && reopened.Balance == 8.55m &&
          reopened.Movements.Single(movement => movement.Id == riceEntry.Id).Unit == rice.Unit &&
          reopened.Movements.Single(movement => movement.Id == oldEntry.ToString()).Unit is null,
        "La reapertura conserva las escalas históricas incluso si cambia la precisión vigente");
    var legacyRetry = store.Save(rice, MovementKind.Entry, "7,10", oldEntry);
    Check(legacyRetry.Unit is null && store.Read(rice).Balance == reopened.Balance,
        "Reintentar un movimiento antiguo conserva la versión desconocida y un solo efecto");
    var currentRetry = store.Save(rice, MovementKind.Entry, "1,25", Guid.Parse(riceEntry.Id));
    Reject<InvalidOperationException>(() => store.Save(riceRevised, MovementKind.Entry, "0,2", Guid.Parse(riceEntry.Id)));
    Check(currentRetry == riceEntry && store.Read(rice).Movements.Count == reopened.Movements.Count,
        "El reintento conserva la metadata original y rechaza un contenido distinto con el mismo ID");
}
