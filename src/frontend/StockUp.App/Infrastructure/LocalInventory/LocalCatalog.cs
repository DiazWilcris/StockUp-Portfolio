using System.Globalization;

namespace StockUp.App.Inventory;

internal sealed partial class InventoryStore
{
    internal static IReadOnlyList<MovementUnit> CatalogUnits => InventoryQuantity.CatalogUnits;

    private static readonly Product[] DemoCatalog =
    [
        Products[0],
        Products[1],
        new("000127", "Cable USB", CatalogUnits[0], 250m, 3m, "Accesorios"),
        new("000128", "Jabón de manos", CatalogUnits[0], 95m, 4m, "Cuidado personal")
    ];

    internal IReadOnlyList<Product> ReadCatalog()
    {
        lock (_gate)
        {
            using var db = Open();
            EnsureCatalog(db);
            return db.Query("""
                SELECT sku, name, unit_symbol, unit_version, precision, price, minimum, category, active
                FROM product ORDER BY active DESC, name COLLATE NOCASE
                """).Select(row => new Product(row[0], row[1],
                    new(row[2], int.Parse(row[3], CultureInfo.InvariantCulture), int.Parse(row[4], CultureInfo.InvariantCulture)),
                    decimal.Parse(row[5], CultureInfo.InvariantCulture), decimal.Parse(row[6], CultureInfo.InvariantCulture),
                    row[7], row[8] == "1")).ToArray();
        }
    }

    internal Product SaveProduct(Product product, string? previousSku, bool automaticSku = false, ReviewIdentity? actor = null,
        string? device = null)
    {
        if (actor is { CanEditProducts: false })
            throw new InvalidOperationException("Tu rol no permite crear ni editar productos.");
        var name = product.Name.Trim();
        var category = product.Category.Trim();
        var sku = product.Sku.Trim().ToUpperInvariant();
        if (name.Length is < 1 or > 80 || category.Length is < 1 or > 45)
            throw new ArgumentException("Indica un nombre y una categoría para el producto.");
        if (product.Price < 0 || product.Price > 1_000_000m || decimal.Round(product.Price, 2) != product.Price)
            throw new ArgumentException("Indica un precio en DOP con hasta dos decimales.");
        if (product.Minimum < 0 || product.Minimum > 1_000_000m ||
            decimal.Round(product.Minimum, product.Precision) != product.Minimum)
            throw new ArgumentException("El mínimo debe respetar la precisión de la unidad.");
        if (!CatalogUnits.Contains(product.Unit))
            throw new ArgumentException("Selecciona una unidad disponible.");
        if (previousSku is not null && sku != previousSku)
            throw new ArgumentException("El SKU de un producto existente se mantiene en este corte.");

        lock (_gate)
        {
            using var db = Open();
            EnsureCatalog(db);
            if (device is not null)
                EnsureCatalogSync(db);
            return db.Transaction(() =>
            {
                if (automaticSku && previousSku is null)
                {
                    do { sku = "SU-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(); }
                    while (db.Query("SELECT 1 FROM product WHERE sku = ?", sku).Count != 0);
                }
                if (sku.Length is < 1 or > 24 || !sku.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
                    throw new ArgumentException("Usa un SKU de hasta 24 letras, números, guiones o guiones bajos.");

                var stored = db.Query("""
                    SELECT unit_symbol, unit_version, precision, price, active, name, category, minimum FROM product WHERE sku = ?
                    """, sku).SingleOrDefault();
                if (previousSku is null && stored is not null)
                    throw new ArgumentException("Ya existe un producto con ese SKU.");
                if (previousSku is not null && stored is null)
                    throw new InvalidOperationException("El producto ya no está disponible.");
                if (actor is { IsAdministrator: false } &&
                    (stored is null ? !product.Active :
                        product.Price != decimal.Parse(stored[3], CultureInfo.InvariantCulture) || product.Active != (stored[4] == "1")))
                    throw new InvalidOperationException("Solo el administrador puede cambiar el precio o el estado de un producto existente.");
                if (stored is not null && !stored.Take(3).SequenceEqual(UnitFields(product.Unit)) &&
                    db.Query("SELECT 1 FROM movement WHERE sku = ? LIMIT 1", sku).Count != 0)
                    throw new ArgumentException("Este producto tiene movimientos. Crea otro para cambiar de unidad.");

                var saved = product with { Sku = sku, Name = name, Category = category };
                WriteProduct(db, saved, update: previousSku is not null);
                if (previousSku is null && device is not null && actor is not null)
                    StageProduct(db, saved, device, actor);
                else if (stored is not null && device is not null && actor is not null &&
                    (!stored.Take(3).SequenceEqual(UnitFields(saved.Unit)) ||
                        decimal.Parse(stored[3], CultureInfo.InvariantCulture) != saved.Price || (stored[4] == "1") != saved.Active ||
                        stored[5] != saved.Name || stored[6] != saved.Category ||
                        decimal.Parse(stored[7], CultureInfo.InvariantCulture) != saved.Minimum))
                    StageProductEdit(db, saved, actor);
                return saved;
            });
        }
    }

    private static void EnsureCatalog(PlatformDatabase db)
    {
        db.Transaction(() =>
        {
            db.Execute("""
                CREATE TABLE IF NOT EXISTS product (
                    sku TEXT PRIMARY KEY COLLATE NOCASE, name TEXT NOT NULL, unit_symbol TEXT NOT NULL,
                    unit_version INTEGER NOT NULL, precision INTEGER NOT NULL, price TEXT NOT NULL,
                    minimum TEXT NOT NULL, category TEXT NOT NULL, active INTEGER NOT NULL CHECK(active IN (0,1))
                )
                """);
            if (db.Query("SELECT 1 FROM product LIMIT 1").Count != 0)
                return true;

            var isFresh = db.Query("SELECT 1 FROM movement LIMIT 1").Count == 0;
            foreach (var product in DemoCatalog)
                WriteProduct(db, product, update: false);
            if (isFresh)
            {
                SeedMovement(db, DemoCatalog[0], MovementKind.Entry, 10, -3);
                SeedMovement(db, DemoCatalog[1], MovementKind.Entry, 300, -2);
                SeedMovement(db, DemoCatalog[3], MovementKind.Entry, 12, -1);
                SeedMovement(db, DemoCatalog[0], MovementKind.Exit, 5, 0);
            }
            return true;
        });
    }

    private static void SeedMovement(PlatformDatabase db, Product product, MovementKind kind, int units, int minutes)
    {
        string[] fields = UnitFields(product.Unit);
        db.Execute("""
            INSERT INTO movement(id, sku, kind, quantity, held, created_at, unit_symbol, unit_version, unit_precision)
            VALUES (?, ?, ?, ?, 0, ?, ?, ?, ?)
            """, Guid.NewGuid().ToString("D"), product.Sku, kind.ToString(), units.ToString(CultureInfo.InvariantCulture),
            DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("O"), fields[0], fields[1], fields[2]);
    }

    private static string[] UnitFields(MovementUnit unit) =>
        [unit.Symbol, unit.Version.ToString(CultureInfo.InvariantCulture), unit.Precision.ToString(CultureInfo.InvariantCulture)];

    private static void WriteProduct(PlatformDatabase db, Product product, bool update)
    {
        var fields = UnitFields(product.Unit);
        string[] values =
        [
            product.Name, fields[0], fields[1], fields[2], product.Price.ToString(CultureInfo.InvariantCulture),
            product.Minimum.ToString(CultureInfo.InvariantCulture), product.Category, product.Active ? "1" : "0", product.Sku
        ];
        if (update)
            db.Execute("""
                UPDATE product SET name=?, unit_symbol=?, unit_version=?, precision=?, price=?, minimum=?, category=?, active=?
                WHERE sku=?
                """, values);
        else
            db.Execute("""
                INSERT INTO product(name,unit_symbol,unit_version,precision,price,minimum,category,active,sku)
                VALUES (?,?,?,?,?,?,?,?,?)
                """, values);
    }
}
