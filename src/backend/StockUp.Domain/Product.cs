namespace StockUp.Domain;

public enum MovementKind { Entry, Exit }

public sealed record MovementUnit(string Symbol, int Version, int Precision);
public sealed record Product(string Sku, string Name, MovementUnit Unit, decimal Price, decimal Minimum,
    string Category = "Alimentos", bool Active = true)
{
    public int Precision => Unit.Precision;
}
