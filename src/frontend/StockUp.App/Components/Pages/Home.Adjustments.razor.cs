using System.Text.Json;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private static readonly (AdjustmentStatus? Status, string Label)[] AdjustmentFilters =
    [
        (null, "Todos los estados"), (AdjustmentStatus.Pending, "Pendientes"), (AdjustmentStatus.Approved, "Aprobadas"),
        (AdjustmentStatus.Rejected, "Rechazadas"), (AdjustmentStatus.Cancelled, "Canceladas")
    ];

    private AdjustmentRegisterSnapshot? _adjustmentRegister;
    private AdjustmentStatus? _adjustmentFilter;
    private bool _adjustmentsLoading;
    private string? _adjustmentsError;
    private readonly Dictionary<Guid, string> _registerReasons = [];
    private (ReviewAction Action, AdjustmentDecision Command)? _registerDecision;
    private bool _savingRegisterDecision;
    private Guid? _registerErrorRequest;
    private string? _registerDecisionError;
    private string? _registerDecisionMessage;

    private async Task OpenAdjustmentsAsync()
    {
        Go(Page.Adjustments);
        await RefreshAdjustmentsAsync();
    }

    private async Task RefreshAdjustmentsAsync()
    {
        if (!SyncLab.Enabled || _adjustmentsLoading || _registerDecision is not null)
            return;

        _adjustmentsLoading = true;
        _adjustmentsError = null;
        try
        {
            _adjustmentRegister = await SyncLab.ReadAdjustmentsAsync();
        }
        catch (ReviewRejectedException error)
        {
            _adjustmentRegister = null;
            _adjustmentsError = error.Message;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            _adjustmentsError = _adjustmentRegister is null
                ? "No se pudieron consultar los ajustes en la API local."
                : "La API local no está disponible. Se muestra la última consulta de esta sesión.";
        }
        finally { _adjustmentsLoading = false; }
    }

    private async Task DecideFromRegisterAsync(AdjustmentRegisterItem item, ReviewAction action)
    {
        if (_savingRegisterDecision || _adjustmentsLoading || _adjustmentRegister is not { } snapshot ||
            item.Status != AdjustmentStatus.Pending ||
            (_registerDecision is { } pending && pending.Command.RequestId != item.Request.Id))
            return;

        var request = item.Request;
        if (!(action == ReviewAction.CancelAdjustment ? CanCancelAdjustment(snapshot.Identity, request) :
            CanDecideAdjustment(snapshot.Identity, request)))
            return;

        _registerErrorRequest = request.Id;
        _registerDecisionError = _registerDecisionMessage = null;
        var reason = _registerReasons.GetValueOrDefault(request.Id)?.Trim();
        if (string.IsNullOrWhiteSpace(reason))
        {
            _registerDecisionError = DecisionReasonRequired(action);
            return;
        }

        (ReviewAction Action, AdjustmentDecision Command) decision = _registerDecision ??
            (action, new AdjustmentDecision(Guid.NewGuid(), request.Id, item.CaseVersion, reason));
        _registerDecision = decision;
        _savingRegisterDecision = true;
        try
        {
            var review = await SyncLab.DecideAdjustmentAsync(Store, item.OperationId, decision.Command, decision.Action);
            var updated = snapshot.Items.Where(row => row.OperationId != item.OperationId)
                .Concat(AdjustmentRegisterItem.FromHistory(item.OperationId, item.Sku, review.History))
                .OrderByDescending(row => row.Request.RecordedAt)
                .ThenBy(row => row.Request.Id)
                .ToArray();
            _adjustmentRegister = snapshot with { Items = updated };
            _registerDecision = null;
            _registerReasons.Remove(request.Id);
            _registerDecisionMessage = decision.Action switch
            {
                ReviewAction.ApproveAdjustment => "Ajuste aplicado.",
                ReviewAction.RejectAdjustment => "Ajuste rechazado.",
                _ => "Solicitud cancelada."
            };
            Load();
            if (_reviewOperation == item.OperationId)
                _activeReview = _reconciliationCases.GetValueOrDefault(item.OperationId);
        }
        catch (ReviewRejectedException error)
        {
            _registerDecision = null;
            _registerDecisionError = error.Message;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            _registerDecisionError = UnconfirmedDecision(decision.Action);
        }
        finally { _savingRegisterDecision = false; }
    }

    private static string AdjustmentEventLabel(ReviewAction action) => action switch
    {
        ReviewAction.RequestAdjustment => "Solicitud",
        ReviewAction.ApproveAdjustment => "Ajuste aplicado",
        ReviewAction.RejectAdjustment => "Rechazo",
        ReviewAction.CancelAdjustment => "Cancelación",
        _ => "Revisión"
    };

    private static (string Label, string Style) AdjustmentBadge(AdjustmentStatus status) => status switch
    {
        AdjustmentStatus.Approved => ("Aprobada", "positive"),
        AdjustmentStatus.Rejected => ("Rechazada", "warning-held"),
        AdjustmentStatus.Cancelled => ("Cancelada", "neutral"),
        _ => ("Pendiente", "warning")
    };

    private static string AdjustmentQuantity(long delta, MovementUnit unit) =>
        (delta >= 0 ? "+" : "−") + Quantity(Math.Abs(ReviewAmount(delta, unit)), unit.Symbol);
}
