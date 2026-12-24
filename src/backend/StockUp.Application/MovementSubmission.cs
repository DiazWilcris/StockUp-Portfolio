using StockUp.Contracts;
using StockUp.Domain;

namespace StockUp.Application;

public static class MovementSubmission
{
    public static void Validate(SyncOperation operation)
    {
        if (operation.Id == Guid.Empty || string.IsNullOrWhiteSpace(operation.Device) ||
            string.IsNullOrWhiteSpace(operation.Sku) || operation.Quantity <= 0 || !Enum.IsDefined(operation.Kind) ||
            operation.Authorization is { PermissionVersion: < 0 })
            throw new ArgumentException("La operación está incompleta o contiene una cantidad inválida.");
    }

    public static void RequireAuthorizedExit(SyncOperation operation)
    {
        if (operation.Kind != MovementKind.Exit || operation.Authorization is null)
            throw new ArgumentException("Se requiere una salida autenticada.");
    }
}
