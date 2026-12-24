using System.Text.Json;
using Microsoft.AspNetCore.Components;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private Dictionary<Guid, ReconciliationCase> _reconciliationCases = [];
    private ReconciliationCase? _activeReview;
    private ReviewCommand? _reviewPending;
    private (ReviewAction Action, AdjustmentDecision Command)? _decisionPending;
    private ReviewIdentity? _reviewIdentity;
    private Guid? _reviewOperation;
    private string _reviewReason = "";
    private string _physicalCount = "";
    private string _decisionReason = "";
    private string? _reviewError;
    private string? _reviewMessage;
    private bool _reviewBusy;
    private bool _focusReview;
    private ElementReference _reviewFormHeading;

    private ReconciliationCase? ReviewCase(MovementRow row) => _reconciliationCases.GetValueOrDefault(Guid.Parse(row.Movement.Id));
    private bool ReviewLocked => _reviewBusy || _reviewPending is not null || _decisionPending is not null;

    private async Task OpenReviewAsync(MovementRow row)
    {
        if (ReviewLocked)
            return;
        _reviewOperation = Guid.Parse(row.Movement.Id);
        _activeReview = null;
        _reviewReason = _physicalCount = _decisionReason = "";
        _focusReview = true;
        await RefreshReviewAsync();
    }

    private async Task RefreshReviewAsync()
    {
        if (ReviewLocked || _reviewOperation is not { } id)
            return;
        _reviewBusy = true;
        _reviewError = _reviewMessage = null;
        try
        {
            _reviewIdentity = await SyncLab.RefreshReviewsAsync(Store);
            _reconciliationCases = Store.ReadReconciliationCases();
            var latest = _reconciliationCases.GetValueOrDefault(id);
            if (latest is null)
                _reviewError = "La API local no encontró el caso original.";
            if (_activeReview?.CurrentBalance != latest?.CurrentBalance || _activeReview?.CurrentUnit != latest?.CurrentUnit)
                _physicalCount = "";
            _activeReview = latest;
        }
        catch (ReviewRejectedException error)
        {
            _reviewIdentity = null;
            _reviewError = error.Message;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            _reviewError = "Conéctate a la API local y actualiza el caso para continuar.";
        }
        catch (Exception error)
        {
            _reviewError = StorageMessage(error, "No se pudo leer el historial de revisión.");
        }
        finally { _reviewBusy = false; }
    }

    private async Task RecordReviewAsync(ReviewAction action)
    {
        if (_reviewBusy || _decisionPending is not null ||
            (action == ReviewAction.RequestAdjustment ? _reviewIdentity?.CanRequestAdjustment != true : _reviewIdentity?.CanResolve != true) ||
            _activeReview is not { Closed: false } review)
            return;
        _reviewError = _reviewMessage = null;
        if (string.IsNullOrWhiteSpace(_reviewReason))
        {
            _reviewError = "Escribe el motivo o lo que falta por comprobar.";
            return;
        }
        _reviewPending ??= new ReviewCommand(Guid.NewGuid(), review.Version, action, _reviewReason.Trim(),
            string.IsNullOrWhiteSpace(_physicalCount) ? null : _physicalCount.Trim(), review.CurrentBalance, review.CurrentUnit);
        _reviewBusy = true;
        try
        {
            await SyncLab.SubmitReviewAsync(Store, review.OperationId, _reviewPending);
            _reviewMessage = ReviewTitle(_reviewPending.Action);
            _reviewPending = null;
            _reviewReason = _physicalCount = "";
            Load();
            _activeReview = _reconciliationCases.GetValueOrDefault(review.OperationId);
        }
        catch (ReviewRejectedException error)
        {
            _reviewPending = null;
            _reviewError = error.Message;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            _reviewError = "No se pudo confirmar la revisión. Reintenta el mismo registro al recuperar la conexión con la API.";
        }
        finally { _reviewBusy = false; }
    }

    private static bool CanDecideAdjustment(ReviewIdentity? identity, ReviewEvent request) => identity is { CanApprove: true } person &&
        request.ActorId is not null && request.ActorId != person.Id;

    private static bool CanCancelAdjustment(ReviewIdentity? identity, ReviewEvent request) =>
        identity is { } person && request.ActorId == person.Id;

    private async Task DecideAdjustmentAsync(ReviewAction action)
    {
        if (_reviewBusy || _reviewPending is not null ||
            _activeReview is not { PendingAdjustment: { } request } review ||
            !(action == ReviewAction.CancelAdjustment ? CanCancelAdjustment(_reviewIdentity, request) : CanDecideAdjustment(_reviewIdentity, request)))
            return;
        _reviewError = _reviewMessage = null;
        if (string.IsNullOrWhiteSpace(_decisionReason))
        {
            _reviewError = DecisionReasonRequired(action);
            return;
        }
        (ReviewAction Action, AdjustmentDecision Command) decision = _decisionPending ?? (action,
            new AdjustmentDecision(Guid.NewGuid(), request.Id, review.Version, _decisionReason.Trim()));
        _decisionPending = decision;
        _reviewBusy = true;
        try
        {
            await SyncLab.DecideAdjustmentAsync(Store, review.OperationId, decision.Command, decision.Action);
            _decisionPending = null;
            _decisionReason = "";
            _reviewMessage = ReviewTitle(decision.Action);
            Load();
            _activeReview = _reconciliationCases.GetValueOrDefault(review.OperationId);
        }
        catch (ReviewRejectedException error)
        {
            _decisionPending = null;
            _reviewError = error.Message;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            _reviewError = UnconfirmedDecision(decision.Action);
        }
        finally { _reviewBusy = false; }
    }

    private static string DecisionReasonRequired(ReviewAction action) => action switch
    {
        ReviewAction.CancelAdjustment => "Escribe el motivo para cancelar el ajuste.",
        ReviewAction.RejectAdjustment => "Escribe el motivo para rechazar el ajuste.",
        _ => "Escribe el motivo para aprobar el ajuste."
    };

    private static string UnconfirmedDecision(ReviewAction action) => action switch
    {
        ReviewAction.CancelAdjustment => "No se pudo confirmar la cancelación. Reintenta al recuperar la conexión con la API.",
        ReviewAction.RejectAdjustment => "No se pudo confirmar el rechazo. Reintenta la misma decisión al recuperar la conexión con la API.",
        _ => "No se pudo confirmar la aprobación. Reintenta la misma decisión al recuperar la conexión con la API."
    };

    private static string RetryDecisionLabel(ReviewAction action) => action switch
    {
        ReviewAction.CancelAdjustment => "Reintentar cancelación",
        ReviewAction.RejectAdjustment => "Reintentar rechazo",
        _ => "Reintentar aprobación"
    };

    private static string ReviewTitle(ReviewAction action) => action switch
    {
        ReviewAction.KeepOpen => "Revisión guardada. El conflicto sigue abierto.",
        ReviewAction.RequestAdjustment => "Ajuste solicitado. El conflicto queda abierto hasta su aprobación.",
        ReviewAction.ApproveAdjustment => "Ajuste aprobado y aplicado. Conflicto conciliado.",
        ReviewAction.RejectAdjustment => "Ajuste rechazado. El conflicto sigue abierto.",
        ReviewAction.CancelAdjustment => "Ajuste cancelado. El conflicto sigue abierto.",
        _ => "Conflicto conciliado sin ajuste."
    };

    private static decimal ReviewAmount(long quantity, MovementUnit unit) =>
        InventoryStore.Amount(new Product("", "", unit, 0, 0), quantity);
}
