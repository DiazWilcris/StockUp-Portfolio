using System.Globalization;

namespace StockUp.Domain;

public static class InventoryQuantity
{
    public static IReadOnlyList<MovementUnit> CatalogUnits { get; } = Array.AsReadOnly(new[]
    {
        new MovementUnit("unidad", 1, 0), new MovementUnit("bolsa", 1, 0), new MovementUnit("kg", 1, 2)
    });

    public static long Parse(Product product, string text, bool allowZero = false)
    {
        text = text.Trim();
        var parts = text.Replace(',', '.').Split('.');
        if (text.Length > 16 || parts.Length > 2 || parts.Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit)) ||
            (parts.Length == 2 && parts[1].Length > product.Precision) ||
            !decimal.TryParse(string.Join(".", parts), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            (!allowZero && amount == 0) || amount > 1_000_000m)
        {
            throw new ArgumentException(product.Precision == 0
                ? "Indica una cantidad entera de 1 a 1 000 000."
                : $"Indica una cantidad positiva de hasta 1 000 000 con un máximo de {product.Precision} decimales.");
        }
        return checked((long)(amount * Scale(product.Precision)));
    }

    public static decimal Amount(Product product, long quantity) => Amount(quantity, product.Precision);

    public static decimal Amount(long quantity, int precision) => quantity / Scale(precision);

    private static decimal Scale(int precision)
    {
        decimal scale = 1;
        for (var digit = 0; digit < precision; digit++)
            scale *= 10;
        return scale;
    }
}
