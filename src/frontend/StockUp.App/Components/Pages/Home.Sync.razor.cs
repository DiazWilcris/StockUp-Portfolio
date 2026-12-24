using System.Text.Json;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private Dictionary<Guid, LocalSyncReceipt> _syncReceipts = [];
    private Dictionary<string, string> _movementAuthors = [];
    private DateTimeOffset? _confirmedStockAt;
    private CatalogSyncState _catalogSync = new(0, new(StringComparer.OrdinalIgnoreCase),
        new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
    private bool _sending;
    private string? _syncError;
    private string? _syncMessage;
    private int ToSend => _movements.Count(AwaitingSend);
    private int Conflicts => _movements.Count(row => HttpReceipt(row) is not null && NeedsReview(row));
    private int Applied => _syncReceipts.Values.Count(receipt => receipt.Acknowledgement.Result.Decision == SyncDecision.Applied);
    private DateTimeOffset? LatestReceipt => _syncReceipts.Count == 0 ? null : _syncReceipts.Values.Max(receipt => receipt.ReceivedAt);
    private string StockConsultation => _confirmedStockAt?.ToLocalTime().ToString("g", Culture) ?? "Sin consultar";

    private void LoadConfirmedStock()
    {
        _confirmedStockAt = Store.ReadConfirmedStock()?.ObservedAt;
    }

    private string ConfirmedQuantity(CatalogRow row) => row.View.Confirmed is { } stock
        ? Quantity(ReviewAmount(stock.Balance, stock.Unit), stock.Unit.Symbol)
        : "Sin confirmar";
    private static string StockObservation(CatalogRow row) => row.View.ConfirmedAt?.ToLocalTime().ToString("g", Culture) ?? "Sin consultar";

    private static bool IsLabOpening(MovementRow row) => Guid.Parse(row.Movement.Id) == SyncLabSession.OpeningMovementId;
    private LocalSyncReceipt? HttpReceipt(MovementRow row) => _syncReceipts.GetValueOrDefault(Guid.Parse(row.Movement.Id));
    private bool AwaitingSend(MovementRow row) => !SyncLab.Enabled || !IsLabOpening(row) && HttpReceipt(row) is null &&
        !_catalogSync.Unpublished.Contains(row.Product.Sku) &&
        SyncLab.Identity is { } identity && _movementAuthors.GetValueOrDefault(row.Movement.Id) == identity.Id;
    private bool NeedsReview(MovementRow row) => HttpReceipt(row) is { } receipt
        ? receipt.Acknowledgement.Result.Decision != SyncDecision.Applied && ReviewCase(row)?.Closed != true
        : row.Movement.Held;

    private (string Label, string Style) MovementStatus(MovementRow row)
    {
        if (SyncLab.Enabled && IsLabOpening(row))
            return ("Inicial de prueba", "neutral");
        if (InitialOrigin(row) is not null)
            return HttpReceipt(row)?.Acknowledgement.Result.Decision == SyncDecision.Applied
                ? ("Aplicado", "positive")
                : ("Registro local", "neutral");
        if (ReviewCase(row)?.Closed == true)
            return ("Conciliado", "positive");
        if (HttpReceipt(row) is { } receipt)
            return receipt.Acknowledgement.Result.Decision == SyncDecision.Applied
                ? ("Aplicado", "positive")
                : ("En conflicto", "warning-held");
        if (SyncLab.Enabled && !AwaitingSend(row))
            return (_movementAuthors.ContainsKey(row.Movement.Id) ? "Pendiente en otra cuenta" : "Sin autor registrado", "neutral");
        return row.Movement.Held ? ("Retenido", "warning-held") : ("Pendiente", "warning");
    }

    private async Task SendLabMovementsAsync()
    {
        if (_sending || _catalogReviewBusy || _catalogDecision is not null || !SyncLab.Enabled)
            return;

        _sending = true;
        _syncError = _syncMessage = null;
        var sent = false;
        try
        {
            await SyncLab.SyncCatalogAsync(Store);
            Load();
            if (ToSend > 0)
                await SyncLab.SendAsync(Store);
            sent = true;
            await SyncLab.RefreshConfirmedStockAsync(Store);
            Load();
            _syncMessage = "Saldos confirmados actualizados.";
        }
        catch (InvalidDataException error) when (sent)
        {
            Load();
            _syncError = error.Message;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            Load();
            _syncError = sent
                ? "No se pudieron actualizar los saldos confirmados. Se conserva la última consulta disponible."
                : "Envío incompleto. Los movimientos sin recibo siguen en cola.";
        }
        catch (Exception error)
        {
            Load();
            _syncError = StorageMessage(error, sent
                ? "No se pudo guardar la actualización de saldos."
                : "No se pudo guardar el recibo. Los movimientos sin recibo siguen en cola.");
        }
        finally { _sending = false; }
    }

    private static string SyncReason(SyncDecision decision) => decision switch
    {
        SyncDecision.InsufficientStock => "La salida excede el saldo del servidor de prueba.",
        SyncDecision.IncompatibleUnit => "La unidad, versión o precisión no coincide con la del servidor de prueba.",
        SyncDecision.UnknownProduct => "El SKU no existe en el catálogo del servidor de prueba.",
        SyncDecision.IdConflict => "El identificador ya corresponde a un movimiento con otros datos.",
        SyncDecision.PermissionChanged => "Cambió el permiso para registrar movimientos. El original quedó para revisión y el saldo de la API se conserva.",
        _ => "El servidor de prueba aplicó el movimiento."
    };
}
