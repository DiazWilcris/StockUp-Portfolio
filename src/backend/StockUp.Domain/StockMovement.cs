namespace StockUp.Domain;

public enum SyncDecision { Applied, InsufficientStock, IncompatibleUnit, UnknownProduct, IdConflict, PermissionChanged }

public static class StockMovement
{
    public static (SyncDecision Decision, long? Balance) Evaluate(
        MovementKind kind, long quantity, MovementUnit? unit, MovementUnit? stockUnit, long? stockBalance)
    {
        if (stockBalance is not long balance)
            return (SyncDecision.UnknownProduct, null);
        if (unit != stockUnit)
            return (SyncDecision.IncompatibleUnit, balance);
        if (kind == MovementKind.Exit)
            return quantity > balance
                ? (SyncDecision.InsufficientStock, balance)
                : (SyncDecision.Applied, balance - quantity);
        return (SyncDecision.Applied, checked(balance + quantity));
    }
}
