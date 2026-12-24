using System.Net.Http.Json;

namespace StockUp.App.Inventory;

internal static class LocalSyncClient
{

    internal static async Task SendPendingAsync(InventoryStore store, string device, Guid openingId, HttpClient client, string? userId = null)
    {
        foreach (var operation in store.ReadSyncQueue(device, openingId, userId))
        {
            using var response = await client.PostAsJsonAsync(LabProtocol.MovementsPath, operation);
            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<SyncAcknowledgement>();
            if (receipt is null || receipt.Id != operation.Id || receipt.Result is not { Sequence: > 0 } ||
                !Enum.IsDefined(receipt.Result.Decision))
                throw new InvalidDataException("El recibo no corresponde al movimiento pendiente.");
            store.RecordSyncReceipt(receipt);
        }
    }
}
