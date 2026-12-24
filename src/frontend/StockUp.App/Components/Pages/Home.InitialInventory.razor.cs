using System.Text;
using Microsoft.AspNetCore.Components.Forms;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private const long InitialCsvLimit = 1024 * 1024;
    private Dictionary<string, InitialInventoryOrigin> _initialInventoryOrigins = [];
    private InitialInventoryFile? _initialInventoryFile;
    private InitialInventoryCheck[] _initialInventoryChecks = [];
    private InitialInventoryReceipt? _initialInventoryReceipt;
    private string? _initialInventoryName;
    private string? _initialInventoryError;
    private string? _historyImportBatch;
    private int _initialFileKey;
    private bool _readingInitialInventory;
    private bool _savingInitialInventory;

    private bool CanImportInitialInventory => SyncLab.Enabled && SyncLab.Identity?.IsAdministrator == true;
    private bool ImportInitialBusy => _readingInitialInventory || _savingInitialInventory;
    private bool CanConfirmInitialInventory => _initialInventoryFile is { Errors.Length: 0 } &&
        _initialInventoryChecks.All(check => check.Status != InitialInventoryStatus.Review) &&
        _initialInventoryChecks.Any(check => check.Status == InitialInventoryStatus.New);

    private async Task ReadInitialInventoryAsync(InputFileChangeEventArgs args)
    {
        if (!CanImportInitialInventory || ImportInitialBusy)
            return;

        _initialInventoryFile = null;
        _initialInventoryReceipt = null;
        _initialInventoryChecks = [];
        _initialInventoryError = null;
        _initialInventoryName = args.File.Name;
        _readingInitialInventory = true;
        try
        {
            if (!Path.GetExtension(args.File.Name).Equals(".csv", StringComparison.OrdinalIgnoreCase) || args.File.Size > InitialCsvLimit)
            {
                _initialInventoryError = "Selecciona un archivo CSV de hasta 1 MB.";
                return;
            }

            using var stream = args.File.OpenReadStream(InitialCsvLimit);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            var file = InitialInventoryCsv.Parse(await reader.ReadToEndAsync());
            _initialInventoryChecks = Store.PreviewInitialInventory(file);
            _initialInventoryFile = file;
        }
        catch (DecoderFallbackException)
        {
            _initialInventoryError = "Guarda el archivo CSV con codificación UTF-8.";
        }
        catch (Exception ex)
        {
            _initialInventoryError = StorageMessage(ex, "No se pudo preparar la vista previa del archivo.");
        }
        finally
        {
            _readingInitialInventory = false;
            _initialFileKey++;
        }
    }

    private async Task ConfirmInitialInventoryAsync()
    {
        if (!CanImportInitialInventory || ImportInitialBusy || !CanConfirmInitialInventory ||
            _initialInventoryFile is not { } file || _initialInventoryName is not { } fileName)
            return;

        _savingInitialInventory = true;
        _initialInventoryError = null;
        try
        {
            var actor = await SyncLab.RefreshInventoryPermissionsAsync();
            if (actor is not { IsAdministrator: true })
            {
                _initialInventoryError = "Solo el administrador puede confirmar la importación.";
                return;
            }

            _initialInventoryReceipt = Store.ImportInitialInventory(file, fileName, actor, SyncLab.DeviceName);
            _initialInventoryChecks = _initialInventoryChecks.Select(check =>
                new InitialInventoryCheck(check.Row, InitialInventoryStatus.AlreadyImported, "Ya importado")).ToArray();
            Load();
        }
        catch (Exception ex)
        {
            _initialInventoryError = StorageMessage(ex, "No se pudo completar la importación. Revisa el historial antes de reintentar.");
        }
        finally
        {
            _savingInitialInventory = false;
        }
    }

    private InitialInventoryOrigin? InitialOrigin(MovementRow row) =>
        _initialInventoryOrigins.GetValueOrDefault(row.Movement.Id);

    private string MovementName(MovementRow row) => InitialOrigin(row) is null
        ? KindName(row.Movement.Kind)
        : "Inventario inicial";

    private void OpenInitialInventoryHistory(Guid batch)
    {
        OpenHistory();
        _historyKind = "Initial";
        _historyImportBatch = batch.ToString("D");
    }
}
