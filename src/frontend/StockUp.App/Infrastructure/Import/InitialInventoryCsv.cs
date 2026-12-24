using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace StockUp.App.Inventory;

internal sealed record InitialInventoryRow(long Line, Product Product, long Units);
internal sealed record InitialInventoryFile(InitialInventoryRow[] Rows, string[] Errors);

internal static class InitialInventoryCsv
{
    private static readonly string[] Columns = ["SKU", "Nombre", "Categoría", "Precio DOP", "Cantidad", "Unidad", "Mínimo"];

    internal static InitialInventoryFile Parse(string text)
    {
        using var parser = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF')));
        parser.SetDelimiters(text.Split('\n', 2)[0].Contains(';') ? ";" : ",");
        parser.HasFieldsEnclosedInQuotes = true;
        var rows = new List<InitialInventoryRow>();
        var errors = new List<string>();
        var firstSku = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            var header = parser.ReadFields();
            if (header is null || !header.SequenceEqual(Columns, StringComparer.OrdinalIgnoreCase))
                return new InitialInventoryFile([], ["Usa los siete encabezados de la plantilla en el orden indicado."]);

            while (!parser.EndOfData)
            {
                var line = parser.LineNumber;
                var fields = parser.ReadFields()!;
                try
                {
                    var row = ParseRow(line, fields);
                    if (!firstSku.TryAdd(row.Product.Sku, line))
                        throw new ArgumentException($"El SKU {row.Product.Sku} se repite desde la fila {firstSku[row.Product.Sku]}.");
                    rows.Add(row);
                }
                catch (ArgumentException error) { errors.Add($"Fila {line} · {error.Message}"); }
            }
        }
        catch (MalformedLineException error) { errors.Add($"Fila {error.LineNumber} · El CSV contiene un campo mal formado."); }
        if (rows.Count == 0 && errors.Count == 0)
            errors.Add("El archivo no contiene productos.");
        return new InitialInventoryFile(rows.ToArray(), errors.ToArray());
    }

    private static InitialInventoryRow ParseRow(long line, string[] columns)
    {
        if (columns.Length != Columns.Length)
            throw new ArgumentException("Se esperaban siete columnas.");

        var sku = columns[0].Trim().ToUpperInvariant();
        var name = columns[1].Trim();
        var category = columns[2].Trim();
        if (sku.Length is < 1 or > 24 || !sku.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            throw new ArgumentException("Indica un SKU válido de hasta 24 caracteres.");
        if (name.Length is < 1 or > 80 || category.Length is < 1 or > 45)
            throw new ArgumentException("Indica un nombre y una categoría válidos.");

        var unit = InventoryStore.CatalogUnits.FirstOrDefault(candidate =>
            string.Equals(candidate.Symbol, columns[5].Trim(), StringComparison.OrdinalIgnoreCase)) ??
            throw new ArgumentException("Usa una unidad disponible. Unidad, bolsa o kg.");
        var price = ReadAmount(columns[3], 2, "precio");
        var quantity = ReadAmount(columns[4], unit.Precision, "cantidad inicial");
        if (quantity == 0)
            throw new ArgumentException("La cantidad inicial debe ser mayor que cero.");
        var minimum = ReadAmount(columns[6], unit.Precision, "mínimo");
        var product = new Product(sku, name, unit, price, minimum, category);
        return new InitialInventoryRow(line, product,
            InventoryStore.ParseQuantity(product, quantity.ToString("G29", CultureInfo.InvariantCulture)));
    }

    private static decimal ReadAmount(string raw, int precision, string label)
    {
        var text = raw.Trim().Replace(',', '.');
        var parts = text.Split('.');
        if (text.Length > 16 || parts.Length > 2 || parts.Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit)) ||
            (parts.Length == 2 && parts[1].Length > precision) ||
            !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
            value > 1_000_000m)
            throw new ArgumentException($"Revisa el valor de {label}. Admite hasta {precision} decimales y un máximo de 1 000 000.");
        return value;
    }
}
