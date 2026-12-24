using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StockUp.Contracts;

public sealed record MovementAuthorization(string UserId, int PermissionVersion);

public sealed record SyncOperation(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string Device,
    [property: JsonRequired] string Sku,
    [property: JsonRequired] MovementKind Kind,
    [property: JsonRequired] long Quantity,
    [property: JsonRequired] MovementUnit? Unit,
    [property: JsonRequired] DateTimeOffset RecordedAt,
    [property: JsonRequired] string Note,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MovementAuthorization? Authorization = null);

public sealed record SyncResult(
    [property: JsonRequired] SyncDecision Decision,
    [property: JsonRequired] long Sequence,
    [property: JsonRequired] long? BalanceAfter);

public sealed record SyncAcknowledgement(Guid Id, SyncResult Result);
public sealed record LocalSyncReceipt(SyncAcknowledgement Acknowledgement, DateTimeOffset ReceivedAt);
public sealed record OnlineExitResponse(
    [property: JsonRequired] SyncDecision Decision,
    [property: JsonRequired] long? Balance,
    [property: JsonRequired] SyncAcknowledgement? Receipt);

public sealed record ConfirmedStock(
    [property: JsonRequired] string Sku,
    [property: JsonRequired] MovementUnit Unit,
    [property: JsonRequired] long Balance,
    [property: JsonRequired] long Revision);

public sealed record ConfirmedStockSnapshot(
    [property: JsonRequired] DateTimeOffset ObservedAt,
    [property: JsonRequired] ConfirmedStock[] Items,
    long? ReceiptSequence = null);

public sealed record StockPendingReference(Guid Id, string Fingerprint)
{
    public static string FingerprintOf(string payload) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));

    public static StockPendingReference From(SyncOperation operation) =>
        new(operation.Id, FingerprintOf(JsonSerializer.Serialize(operation)));
}

public sealed record StockReconciliationRequest([property: JsonRequired] StockPendingReference[] Pending);

public sealed record StockReconciliation(
    [property: JsonRequired] ConfirmedStockSnapshot Snapshot,
    [property: JsonRequired] SyncAcknowledgement[] Receipts);
