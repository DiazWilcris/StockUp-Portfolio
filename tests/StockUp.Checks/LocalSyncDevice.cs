using StockUp.App.Inventory;

// Fixture adapter for the transport regression test.
internal sealed class LocalSyncDevice(string path, string device, Guid openingId)
{
    private readonly InventoryStore _store = new(path);

    internal SyncOperation[] Pending() => _store.ReadSyncQueue(device, openingId);

    internal Task SendPendingAsync(HttpClient client) => LocalSyncClient.SendPendingAsync(_store, device, openingId, client);

    internal SyncAcknowledgement[] ReadAcknowledgements() =>
        _store.ReadSyncReceipts().Values.Select(receipt => receipt.Acknowledgement).ToArray();
}
