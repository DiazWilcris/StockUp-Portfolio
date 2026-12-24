using System.Text.Json.Serialization;

namespace StockUp.Contracts;

public sealed record LabPermissions(
    [property: JsonRequired] bool CanResolve,
    [property: JsonRequired] bool CanRequestAdjustment,
    [property: JsonRequired] bool CanApprove, bool? CanRecordMovements = null);

public sealed record LabUserPermissions(string Id, string Name, string Role, int Version, LabPermissions Permissions,
    string Login, bool Active, int AccountVersion);
public sealed record LabUsersInbox(ReviewIdentity Identity, LabUserPermissions[] Users);
public sealed record ChangePermissionsCommand(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] int ExpectedVersion,
    [property: JsonRequired] LabPermissions Permissions);

public sealed record PermissionAuditEvent(Guid Id, DateTimeOffset RecordedAt, string ActorId, string ActorName,
    string UserId, string UserName, int Version, LabPermissions Before, LabPermissions After);

public enum LabAccountAction { Create, Edit, Deactivate, Reactivate }

public sealed record LabAccountCommand(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] int ExpectedVersion,
    string? Name = null, string? Login = null, string? Credential = null);

public sealed record LabAccountProfile(string Name, string Login, bool Active);

public sealed record LabAccountAuditEvent(Guid Id, DateTimeOffset RecordedAt, string ActorId, string ActorName,
    string UserId, LabAccountAction Action, int Version, LabAccountProfile? Before, LabAccountProfile After);

public sealed record LabAuditInbox(AdjustmentRegisterItem[] Adjustments, PermissionAuditEvent[] PermissionChanges,
    LabAccountAuditEvent[] AccountChanges);
