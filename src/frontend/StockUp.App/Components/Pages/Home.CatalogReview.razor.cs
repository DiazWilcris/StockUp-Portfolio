using System.Text.Json;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private CatalogReviewCase[] _catalogReviews = [];
    private long? _catalogCaseId;
    private CatalogReviewCommand? _catalogDecision;
    private string _catalogReason = "";
    private string? _catalogReviewError;
    private string? _catalogReviewMessage;
    private bool _catalogReviewBusy;

    private void SelectCatalogReview(long id)
    {
        if (_catalogReviewBusy || _catalogDecision is not null)
            return;
        _catalogCaseId = id;
        _catalogReason = "";
        _catalogReviewError = _catalogReviewMessage = null;
    }

    private async Task RefreshCatalogReviewAsync()
    {
        if (_sending || _catalogReviewBusy || _catalogDecision is not null)
            return;
        _catalogReviewBusy = true;
        _catalogReviewError = _catalogReviewMessage = null;
        try
        {
            await SyncLab.RefreshInventoryPermissionsAsync();
            await SyncLab.RefreshCatalogAsync(Store);
            Load();
        }
        catch (ReviewRejectedException error) { _catalogReviewError = error.Message; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            _catalogReviewError = "Conéctate a la API local para actualizar los casos.";
        }
        catch (Exception error) { _catalogReviewError = StorageMessage(error, "No se pudo actualizar la comparación."); }
        finally { _catalogReviewBusy = false; }
    }

    private async Task RecordCatalogReviewAsync(CatalogReviewCase item, CatalogReviewAction action)
    {
        if (_sending || _catalogReviewBusy || SyncLab.Identity?.CanResolve != true)
            return;
        if (_catalogDecision is null)
        {
            if (item.Closed || string.IsNullOrWhiteSpace(_catalogReason))
            {
                _catalogReviewError = "Indica el motivo para guardar la decisión.";
                return;
            }
            _catalogDecision = new CatalogReviewCommand(Guid.NewGuid(), item.Events.Length, item.ServerRevision,
                action, _catalogReason.Trim());
        }
        _catalogReviewBusy = true;
        _catalogReviewError = _catalogReviewMessage = null;
        try
        {
            await SyncLab.ResolveCatalogReviewAsync(Store, item.Id, _catalogDecision);
            _catalogReviewMessage = CatalogActionLabel(_catalogDecision.Action) + " · decisión registrada.";
            _catalogDecision = null;
            _catalogReason = "";
            Load();
        }
        catch (ReviewRejectedException error)
        {
            _catalogDecision = null;
            _catalogReviewError = error.Message;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            _catalogReviewError = "La respuesta quedó sin confirmar. Reintenta la misma decisión para consultar su resultado.";
        }
        finally { _catalogReviewBusy = false; }
    }

    private bool CanApplyCatalogProposal(CatalogReviewCase item) => item.CanUseProposed &&
        (SyncLab.Identity?.IsAdministrator == true ||
            item.ServerProduct is { } current && current.Price == item.Proposed.Price && current.Active == item.Proposed.Active);

    private static string CatalogActionLabel(CatalogReviewAction action) => action switch
    {
        CatalogReviewAction.KeepOpen => "Mantener abierto",
        CatalogReviewAction.KeepServer => "Conservar ficha del servidor",
        CatalogReviewAction.ApplyProposed => "Aplicar ficha propuesta",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
}
