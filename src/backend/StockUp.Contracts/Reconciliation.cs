using System.Text.Json.Serialization;

namespace StockUp.Contracts;

public enum ReviewAction { KeepOpen, CloseWithoutAdjustment, RequestAdjustment, ApproveAdjustment, RejectAdjustment, CancelAdjustment }

public sealed record ReviewIdentity(string Id, string Name, bool CanResolve, bool CanApprove,
    bool CanRequestAdjustment = false, bool IsAdministrator = false, InventoryRole Role = InventoryRole.Consulta,
    bool CanRecordMovements = false, int PermissionVersion = 0)
{
    [JsonIgnore]
    internal string? SessionHash { get; init; }

    [JsonIgnore]
    public bool CanEditProducts => IsAdministrator || Role == InventoryRole.Encargado;
}
public enum InventoryRole { Consulta, Operador, Encargado, Administrador }
public sealed record ReviewInbox(ReviewIdentity Identity, ReconciliationCase[] Cases);

public sealed record ReviewCommand(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] int ExpectedVersion,
    [property: JsonRequired] ReviewAction Action,
    [property: JsonRequired] string Reason,
    [property: JsonRequired] string? PhysicalCount,
    [property: JsonRequired] long? ExpectedBalance,
    [property: JsonRequired] MovementUnit? ExpectedUnit);

public sealed record ReviewEvent(Guid Id, int Version, ReviewAction Action, string Actor, DateTimeOffset RecordedAt,
    string Reason, long? PhysicalCount, MovementUnit? Unit, long? BalanceAtReview, long? AdjustmentDelta,
    string? ActorId = null, long? StockRevision = null, Guid? AdjustmentRequestId = null,
    Guid? AdjustmentMovementId = null, long? BalanceAfter = null);

public sealed record AdjustmentDecision(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] Guid RequestId,
    [property: JsonRequired] int ExpectedVersion,
    [property: JsonRequired] string Reason);

public sealed record ReconciliationCase(Guid OperationId, bool HasCompatibleStock,
    MovementUnit? CurrentUnit, long? CurrentBalance, ReviewEvent[] History, long? StockRevision = null)
{
    [JsonIgnore]
    public int Version => History.Length;

    [JsonIgnore]
    public bool Closed => History.LastOrDefault()?.Action is ReviewAction.CloseWithoutAdjustment or ReviewAction.ApproveAdjustment;

    [JsonIgnore]
    public ReviewEvent? PendingAdjustment => !Closed &&
        History.LastOrDefault(item => item.Action is ReviewAction.RequestAdjustment or ReviewAction.RejectAdjustment or ReviewAction.CancelAdjustment)
            is { Action: ReviewAction.RequestAdjustment } request ? request : null;

    [JsonIgnore]
    public bool AdjustmentRequested => PendingAdjustment is not null;
}
