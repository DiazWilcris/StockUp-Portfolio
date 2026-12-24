using System.Text.Json;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private static readonly (string Action, string Label, string Style)[] AuditActions =
    [
        (nameof(ReviewAction.RequestAdjustment), "Solicitud", "warning"),
        (nameof(ReviewAction.ApproveAdjustment), "Aprobación", "positive"),
        (nameof(ReviewAction.RejectAdjustment), "Rechazo", "warning-held"),
        (nameof(ReviewAction.CancelAdjustment), "Cancelación", "neutral"),
        ("PermissionChange", "Cambio de permisos", "neutral"),
        ("UserCreate", "Alta de usuario", "positive"),
        ("UserEdit", "Edición de usuario", "neutral"),
        ("UserDeactivate", "Desactivación de usuario", "warning-held"),
        ("UserReactivate", "Reactivación de usuario", "positive")
    ];

    private sealed record AuditRow(Guid Id, DateTimeOffset RecordedAt, int Version, string Actor, string? ActorId,
        string Action, string Description, string Subject, string Reference)
    {
        // Older records keep their recorded name separate from authenticated user identities.
        public string ActorKey => ActorId is { } id ? $"id:{id}" : $"nombre:{Actor}";
    }

    private AuditRow[] _auditRows = [];
    private DateTimeOffset? _auditRetrievedAt;
    private string _auditActor = "";
    private string _auditAction = "";
    private bool _auditLoading;
    private string? _auditError;
    private int AuditFilterCount => (_auditActor.Length == 0 ? 0 : 1) + (_auditAction.Length == 0 ? 0 : 1);

    private async Task OpenAuditAsync()
    {
        Go(Page.Audit);
        await RefreshAuditAsync();
    }

    private async Task RefreshAuditAsync()
    {
        if (!SyncLab.Enabled || _auditLoading)
            return;

        _auditLoading = true;
        _auditError = null;
        try
        {
            var snapshot = await SyncLab.ReadAuditAsync();
            _auditRows = snapshot.Adjustments.SelectMany(item => item.History
                    .Where(entry => AuditActions.Any(action => action.Action == entry.Action.ToString()))
                    .Select(entry => new AuditRow(entry.Id, entry.RecordedAt, entry.Version, entry.Actor, entry.ActorId,
                        entry.Action.ToString(), entry.Reason,
                        _catalog.Find(row => row.Product.Sku == item.Sku)?.Product.Name ?? $"SKU {item.Sku}", item.Request.Id.ToString("D"))))
                .Concat(snapshot.PermissionChanges.Select(entry => new AuditRow(entry.Id, entry.RecordedAt, entry.Version,
                    entry.ActorName, entry.ActorId, "PermissionChange", DescribePermissionChange(entry),
                    entry.UserName, $"Versión {entry.Version}")))
                .Concat(snapshot.AccountChanges.Select(entry => new AuditRow(entry.Id, entry.RecordedAt, entry.Version,
                    entry.ActorName, entry.ActorId, $"User{entry.Action}", DescribeAccountChange(entry),
                    entry.After.Name, $"{entry.After.Login} · Versión {entry.Version}")))
                .OrderByDescending(row => row.RecordedAt)
                .ThenByDescending(row => row.Version)
                .ThenBy(row => row.Id)
                .ToArray();
            _auditRetrievedAt = DateTimeOffset.UtcNow;
            if (_auditActor.Length > 0 && !_auditRows.Any(row => row.ActorKey == _auditActor))
                _auditActor = "";
        }
        catch (ReviewRejectedException error)
        {
            _auditRows = [];
            _auditRetrievedAt = null;
            _auditError = error.Message;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            _auditError = _auditRetrievedAt is null
                ? "No se pudo consultar la auditoría en la API local."
                : "La API local no está disponible. Se muestra la última consulta de esta sesión.";
        }
        finally { _auditLoading = false; }
    }

    private void ClearAuditFilters()
    {
        _auditActor = "";
        _auditAction = "";
    }

    private static string DescribePermissionChange(PermissionAuditEvent entry)
    {
        string State(bool enabled) => enabled ? "permitido" : "denegado";
        var changes = new List<string>();
        if (entry.Before.CanResolve != entry.After.CanResolve)
            changes.Add($"Resolver conflictos pasó de {State(entry.Before.CanResolve)} a {State(entry.After.CanResolve)}.");
        if (entry.Before.CanRequestAdjustment != entry.After.CanRequestAdjustment)
            changes.Add($"Solicitar ajustes pasó de {State(entry.Before.CanRequestAdjustment)} a {State(entry.After.CanRequestAdjustment)}.");
        if (entry.Before.CanApprove != entry.After.CanApprove)
            changes.Add($"Aprobar y rechazar ajustes pasó de {State(entry.Before.CanApprove)} a {State(entry.After.CanApprove)}.");
        if (entry.Before.CanRecordMovements != entry.After.CanRecordMovements && entry.After.CanRecordMovements is bool canRecord)
            changes.Add($"Registrar entradas y salidas pasó de {State(entry.Before.CanRecordMovements.GetValueOrDefault())} a {State(canRecord)}.");
        return string.Join(" ", changes);
    }

    private static string DescribeAccountChange(LabAccountAuditEvent entry)
    {
        if (entry.Action == LabAccountAction.Create)
            return $"Se creó la cuenta activa {entry.After.Login}.";
        if (entry.Action == LabAccountAction.Deactivate)
            return $"Se desactivó la cuenta {entry.After.Login}.";
        if (entry.Action == LabAccountAction.Reactivate)
            return $"Se reactivó la cuenta {entry.After.Login} con sus permisos guardados.";
        if (entry.Before is not { } before)
            return "Se actualizó el perfil de la cuenta.";
        var changes = new List<string>();
        if (before.Name != entry.After.Name)
            changes.Add($"El nombre cambió de «{before.Name}» a «{entry.After.Name}».");
        if (before.Login != entry.After.Login)
            changes.Add($"El identificador cambió de «{before.Login}» a «{entry.After.Login}».");
        return string.Join(" ", changes);
    }
}
