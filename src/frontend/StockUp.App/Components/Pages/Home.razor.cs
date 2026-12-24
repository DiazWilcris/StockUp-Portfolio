using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Microsoft.Maui.Networking;
using Microsoft.Maui.Storage;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    [Parameter] public string? SessionUser { get; set; }
    [Parameter] public EventCallback OnSignOut { get; set; }

    private bool SessionWriteInProgress => _sending || _catalogReviewBusy || _reviewBusy || _savingRegisterDecision || _usersBusy || _busy || ImportInitialBusy;
    private bool CanRecordStock => !SyncLab.Enabled || SyncLab.Identity?.CanRecordMovements == true;
    private bool CanEditStockProducts => !SyncLab.Enabled || SyncLab.Identity?.CanEditProducts == true;
    private bool CanChangePriceOrStatus => !SyncLab.Enabled || SyncLab.Identity?.IsAdministrator == true;

    private enum Page { Start, Catalog, Move, History, Detail, Editor, Sync, Adjustments, Audit, Users, InitialInventory }
    private enum StockFilter { All, Low, Empty, Available, Inactive, Attention }
    private enum StockState { Available, Low, Empty, Inactive }
    private sealed record CatalogRow(Product Product, InventoryView View);
    private sealed record MovementRow(Product Product, Movement Movement, decimal BalanceAfter, Receipt? Receipt);
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("es-DO");
    private const string DarkAppearancePreference = "stockup.dark-appearance";
    private static readonly (Page Page, string Label, string Icon)[] Navigation =
    [
        (Page.Start, "Inicio", "icon-home"), (Page.Catalog, "Productos", "icon-box"),
        (Page.Move, "Movimientos", "icon-swap")
    ];
    private static readonly (Page Page, string Label, string Icon)[] WorkspaceNavigation =
    [
        (Page.Sync, "Sincronización", "icon-sync"), (Page.History, "Historial", "icon-time"),
        (Page.Adjustments, "Ajustes", "icon-adjustments"), (Page.Audit, "Auditoría", "icon-audit"),
        (Page.Users, "Usuarios", "icon-users")
    ];

    private Page _page;
    private ElementReference _workspaceMenu;
    private ElementReference _heading;
    private ElementReference _overviewStockHeading;
    private ElementReference _overviewDetailHeading;
    private ElementReference _quantityInput;
    private ElementReference _exitReceipt;
    private bool _focusHeading;
    private bool _focusOverviewStock;
    private bool _focusExitReceipt;
    private NetworkAccess _network;
    private List<CatalogRow> _catalog = [];
    private List<MovementRow> _movements = [];
    private string? _loadError;
    private string? _message;
    private string? _error;
    private string _selectedSku = "";
    private string _search = "";
    private string _overviewSearch = "";
    private StockFilter _overviewFilter;
    private bool _darkAppearance;
    private bool _detailFromOverview;
    private string _category = "";
    private StockFilter _stockFilter;
    private string _historySku = "";
    private DateTime? _historyDate;
    private string _historyKind = "";
    private string _historyState = "";
    private MovementKind _kind;
    private string _quantity = "";
    private string? _quantityError;
    private string _note = "";
    private Movement? _savedExit;
    private SyncOperation? _pendingOnlineExit;
    private bool _busy;
    private Guid _operationId = Guid.NewGuid();
    private string? _editingSku;
    private string _editName = "";
    private string _editSku = "";
    private string _editCategory = "";
    private string _editPrice = "";
    private string _editMinimum = "";
    private string _editUnit = "unidad";
    private bool _automaticSku;
    private bool _editActive;

    private string Title => _page switch
    {
        Page.Start => "Resumen", Page.Catalog => "Productos", Page.History => "Historial",
        Page.Detail => "Detalle del producto", Page.Editor => _editingSku is null ? "Nuevo producto" : "Editar producto",
        Page.Sync => "Sincronización", Page.Adjustments => "Ajustes", Page.Audit => "Auditoría",
        Page.Users => "Usuarios y permisos", Page.InitialInventory => "Importar inventario inicial",
        _ => _kind == MovementKind.Entry ? "Registrar entrada" : "Registrar salida"
    };

    private string NetworkLabel => _network switch
    {
        NetworkAccess.Internet => "Internet disponible", NetworkAccess.None => "Sin conexión",
        NetworkAccess.Unknown => "Red desconocida", _ => "Conexión limitada"
    };

    private IEnumerable<MovementRow> Movements => _movements;
    private bool OverviewDetail => _page == Page.Detail && _detailFromOverview && SelectedRow is not null;
    private bool InOverview => _page == Page.Start || OverviewDetail;
    private bool IsExit => _page == Page.Move && _kind == MovementKind.Exit;
    private CatalogRow? SelectedRow => _catalog.Find(row => row.Product.Sku == _selectedSku);
    private bool EditorHasHistory => _catalog.Any(row => row.Product.Sku == _editingSku && row.View.Movements.Count != 0);
    private bool EditorHasSharedSku => _editingSku is not null && _catalogSync.Registered.Contains(_editingSku);
    private int ActiveCount => _catalog.Count(row => row.Product.Active);
    private int LowCount => _catalog.Count(row => StockStatus(row) == StockState.Low);
    private int EmptyCount => _catalog.Count(row => StockStatus(row) == StockState.Empty);
    private int PendingCount => _movements.Count(row => AwaitingSend(row) && !row.Movement.Held);
    private int HeldCount => _movements.Count(NeedsReview);

    private (int Entries, int Exits) LocalMovementTotals(DateTime day)
    {
        var entries = 0;
        var exits = 0;
        foreach (var row in _movements)
        {
            var receipt = SyncLab.Enabled ? HttpReceipt(row)?.Acknowledgement.Result : null;
            if ((receipt is null ? row.Movement.Held : receipt.Decision != SyncDecision.Applied) ||
                row.Movement.RecordedAt.LocalDateTime.Date != day ||
                InitialOrigin(row) is not null || (SyncLab.Enabled && IsLabOpening(row)))
                continue;
            if (row.Movement.Kind == MovementKind.Entry)
                entries++;
            else if (row.Movement.Kind == MovementKind.Exit)
                exits++;
        }
        return (entries, exits);
    }

    private int CatalogFilterCount => (_category.Length == 0 ? 0 : 1) + (_stockFilter == StockFilter.All ? 0 : 1);
    private bool HasFilters => _search.Length != 0 || CatalogFilterCount != 0;
    private int HistoryFilterCount => (_historySku.Length == 0 ? 0 : 1) + (_historyDate is null ? 0 : 1) +
        (_historyKind.Length == 0 ? 0 : 1) + (_historyState.Length == 0 ? 0 : 1) + (_historyImportBatch is null ? 0 : 1);
    private IEnumerable<string> Categories => _catalog.Select(row => row.Product.Category).Distinct().Order();
    private IEnumerable<(string Name, int Count)> ActiveCategories => _catalog.Where(row => row.Product.Active)
        .GroupBy(row => row.Product.Category)
        .Select(group => (Name: group.Key, Count: group.Count()))
        .OrderByDescending(category => category.Count).ThenBy(category => category.Name);
    private IEnumerable<CatalogRow> OverviewMatches => _catalog.Where(row =>
        MatchesStock(row, _overviewFilter) && MatchesSearch(row, _overviewSearch.Trim()));
    private IEnumerable<CatalogRow> CatalogMatches => _catalog.Where(row =>
        (_category.Length == 0 || row.Product.Category == _category) &&
        MatchesStock(row, _stockFilter) && MatchesSearch(row, _search.Trim()));
    private IEnumerable<MovementRow> HistoryMatches => _movements.Where(row =>
        (_historySku.Length == 0 || row.Product.Sku == _historySku) &&
        (_historyDate is null || row.Movement.RecordedAt.LocalDateTime.Date == _historyDate.Value.Date) &&
        (_historyKind.Length == 0 || (InitialOrigin(row) is not null ? _historyKind == "Initial" : row.Movement.Kind.ToString() == _historyKind)) &&
        (_historyImportBatch is null || InitialOrigin(row)?.BatchId == _historyImportBatch) &&
        (_historyState.Length == 0 || (_historyState == "held" ? NeedsReview(row) : AwaitingSend(row) && !row.Movement.Held)));

    protected override void OnInitialized()
    {
        _darkAppearance = SyncLab.Enabled || Preferences.Default.Get(DarkAppearancePreference, true);
        _network = Connectivity.Current.NetworkAccess;
        Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
        Load();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_focusHeading)
        {
            _focusHeading = false;
            var target = OverviewDetail && _loadError is null ? _overviewDetailHeading : _heading;
            await target.FocusAsync();
        }
        if (_focusOverviewStock)
        {
            _focusOverviewStock = false;
            if (_page == Page.Start && _loadError is null)
                await _overviewStockHeading.FocusAsync();
        }
        if (_focusExitReceipt)
        {
            _focusExitReceipt = false;
            if (IsExit && _savedExit is not null && _loadError is null)
                await _exitReceipt.FocusAsync();
        }
        if (_focusReview && !_reviewBusy)
        {
            _focusReview = false;
            if (_page == Page.Sync)
                await _reviewFormHeading.FocusAsync();
        }
        if (_focusAccountEditor)
        {
            _focusAccountEditor = false;
            if (_page == Page.Users && _accountAction is not null)
                await _accountEditorHeading.FocusAsync();
        }
    }

    private void Load()
    {
        _loadError = null;
        try
        {
            _catalog = Store.ReadCatalog().Select(product => new CatalogRow(product, Store.Read(product, reconcile: SyncLab.Enabled))).ToList();
            var rows = new List<MovementRow>();
            foreach (var row in _catalog)
            {
                decimal balance = 0;
                foreach (var movement in row.View.Movements)
                {
                    if (!movement.Held)
                        balance += SignedValue(row.Product, movement);
                    rows.Add(new MovementRow(row.Product, movement, balance, row.View.LastReceipt(movement.Id)));
                }
            }
            _movements = rows.OrderByDescending(row => row.Movement.RecordedAt).ToList();
            if (SyncLab.Enabled)
            {
                _syncReceipts = Store.ReadSyncReceipts();
                _movementAuthors = Store.ReadMovementAuthors();
                _reconciliationCases = Store.ReadReconciliationCases();
                _initialInventoryOrigins = Store.ReadInitialInventoryOrigins();
                _pendingOnlineExit = Store.ReadPendingOnlineExit();
                _catalogSync = Store.ReadCatalogSyncState(SyncLab.Identity?.Id);
                _catalogReviews = Store.ReadCatalogReviews();
                LoadConfirmedStock();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            _loadError = StorageMessage(ex, "No se pudo abrir el inventario local.");
        }
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs args)
    {
        _ = InvokeAsync(() => { _network = args.NetworkAccess; StateHasChanged(); });
    }

    public void Dispose() => Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;

    private bool ActivePage(Page page) => page == _page ||
        (page == Page.Start && OverviewDetail) ||
        (page == Page.Catalog && !OverviewDetail && _page is (Page.Detail or Page.Editor or Page.InitialInventory));

    private async Task SetWorkspaceMenuAsync(bool open)
    {
        try { await Browser.InvokeVoidAsync("stockUpWorkspaceMenu.setOpen", _workspaceMenu, open); }
        catch (JSDisconnectedException) { /* The WebView closed while the action was being delivered. */ }
    }

    private async Task OpenWorkspaceMenuAsync() => await SetWorkspaceMenuAsync(true);

    private async Task SignOutFromMenuAsync()
    {
        await SetWorkspaceMenuAsync(false);
        await OnSignOut.InvokeAsync();
    }

    private async Task OpenWorkspacePageAsync(Page page, bool fromMenu)
    {
        if (fromMenu)
            await SetWorkspaceMenuAsync(false);

        switch (page)
        {
            case Page.Adjustments: await OpenAdjustmentsAsync(); break;
            case Page.Audit: await OpenAuditAsync(); break;
            case Page.Users: await OpenUsersAsync(); break;
            default: Go(page); break;
        }
    }

    private void Go(Page page)
    {
        if ((page == Page.Move && !CanRecordStock) || (page == Page.Editor && !CanEditStockProducts) ||
            (page == Page.InitialInventory && !CanImportInitialInventory))
            return;
        if (page == Page.Move && SelectedRow?.Product.Active != true)
            _selectedSku = _catalog.FirstOrDefault(row => row.Product.Active)?.Product.Sku ?? "";
        _page = page;
        _error = null;
        _message = null;
        _focusHeading = true;
    }

    private static bool MatchesStock(CatalogRow row, StockFilter filter)
    {
        var status = StockStatus(row);
        return filter switch
        {
            StockFilter.Inactive => status == StockState.Inactive,
            StockFilter.Low => status == StockState.Low,
            StockFilter.Empty => status == StockState.Empty,
            StockFilter.Available => status == StockState.Available,
            StockFilter.Attention => status is StockState.Low or StockState.Empty,
            _ => status != StockState.Inactive
        };
    }

    private void ClearFilters()
    {
        _search = _category = "";
        _stockFilter = StockFilter.All;
    }

    private static bool MatchesSearch(CatalogRow row, string term) =>
        term.Length == 0 ||
        row.Product.Sku.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Culture.CompareInfo.IndexOf(row.Product.Name, term, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private void OpenOverviewCatalog()
    {
        ClearFilters();
        _search = _overviewSearch;
        _stockFilter = _overviewFilter;
        Go(Page.Catalog);
    }

    private void SetOverviewFilter(StockFilter filter)
    {
        _overviewFilter = filter;
        CloseFilteredOverviewDetail();
    }

    private void ShowStockAlerts()
    {
        _overviewSearch = "";
        SetOverviewFilter(StockFilter.Attention);
        _page = Page.Start;
        _focusOverviewStock = true;
    }

    private void CloseFilteredOverviewDetail()
    {
        if (OverviewDetail && !OverviewMatches.Take(5).Any(IsOverviewSelection))
            _page = Page.Start;
    }

    private bool IsOverviewSelection(CatalogRow row) => OverviewDetail && row.Product.Sku == _selectedSku;

    private static string CategoryBarWidth(int count, int total) =>
        $"width:{(100m * count / total).ToString("0.#", CultureInfo.InvariantCulture)}%";

    private void ToggleAppearance()
    {
        _darkAppearance = !_darkAppearance;
        if (!SyncLab.Enabled)
            Preferences.Default.Set(DarkAppearancePreference, _darkAppearance);
    }

    private static string Pressed(bool selected) => selected ? "true" : "false";

    private void OpenDetail(Product product, bool fromOverview = false)
    {
        _detailFromOverview = fromOverview;
        _selectedSku = product.Sku;
        Go(Page.Detail);
    }

    private void BackFromProduct()
    {
        _page = Page.Start;
        _focusOverviewStock = true;
    }

    private void HandleOverviewKeys(KeyboardEventArgs args)
    {
        if (args.Key == "Escape") BackFromProduct();
    }

    private void OpenEditor(Product? product = null)
    {
        if (!CanEditStockProducts)
            return;
        _editingSku = product?.Sku;
        _editName = product?.Name ?? "";
        _editSku = product?.Sku ?? "";
        _editCategory = product?.Category ?? "";
        _editPrice = product is null ? "" : Amount(product.Price);
        _editMinimum = product is null ? "0" : Amount(product.Minimum);
        _editUnit = product?.Unit.Symbol ?? "unidad";
        _editActive = product?.Active ?? true;
        _automaticSku = product is null;
        Go(Page.Editor);
    }

    private async Task SaveProduct()
    {
        if (_busy)
            return;
        _error = null;
        if (!TryNumber(_editPrice, out var price) || !TryNumber(_editMinimum, out var minimum))
        {
            _error = "Revisa el precio y el mínimo. Usa números con coma o punto decimal.";
            return;
        }

        _busy = true;
        try
        {
            var actor = SyncLab.Enabled ? await SyncLab.RefreshInventoryPermissionsAsync() : null;
            if (SyncLab.Enabled && actor is null)
                return;
            var unit = InventoryStore.CatalogUnits.Single(unit => unit.Symbol == _editUnit);
            var saved = Store.SaveProduct(new Product(_editSku, _editName, unit, price, minimum, _editCategory, _editActive),
                _editingSku, _automaticSku, actor, SyncLab.Enabled ? SyncLab.DeviceName : null);
            Load();
            OpenDetail(saved);
        }
        catch (ArgumentException ex) { _error = ex.Message; }
        catch (InvalidOperationException ex) { _error = ex.Message; }
        catch (Exception ex) { _error = StorageMessage(ex, "No se pudo guardar el producto."); }
        finally { _busy = false; }
    }

    private void ResetMovement()
    {
        _quantity = _note = "";
        _savedExit = null;
        _quantityError = null;
        _operationId = Guid.NewGuid();
        _message = _error = null;
    }

    private void ChangeKind(MovementKind kind)
    {
        _kind = kind;
        _savedExit = null;
        _quantityError = null;
        _error = _message = null;
    }

    private async Task FocusQuantity() => await _quantityInput.FocusAsync();

    private void OnQuantityEdited()
    {
        _quantityError = null;
        _savedExit = null;
    }

    private void OpenMovement(MovementKind kind, string? sku = null)
    {
        if (sku is not null)
            _selectedSku = sku;
        _kind = kind;
        ResetMovement();
        Go(Page.Move);
    }

    private void ChangeMoveProduct(ChangeEventArgs args)
    {
        _selectedSku = args.Value?.ToString() ?? "";
        ResetMovement();
    }

    private void OpenHistory(string? sku = null, string state = "")
    {
        ClearHistoryFilters();
        _historySku = sku ?? "";
        _historyState = state;
        Go(Page.History);
    }

    private void ClearHistoryFilters()
    {
        _historyImportBatch = null;
        _historySku = "";
        _historyKind = "";
        _historyDate = null;
        _historyState = "";
    }

    private void OpenPending() => OpenHistory(null, "pending");
    private void OpenHeld() => OpenHistory(null, "held");

    private decimal? Projected
    {
        get
        {
            if (SelectedRow is not { } row || string.IsNullOrWhiteSpace(_quantity)) return null;
            try
            {
                var value = InventoryStore.Amount(row.Product, InventoryStore.ParseQuantity(row.Product, _quantity));
                return row.View.Balance + (_kind == MovementKind.Entry ? value : -value);
            }
            catch (ArgumentException) { return null; }
        }
    }

    private async Task SaveMovement()
    {
        if (_busy) return;
        _error = _message = null;
        _busy = true;
        try
        {
            if (IsExit && _pendingOnlineExit is { } pending)
            {
                await ConfirmOnlineExitAsync(pending);
                return;
            }
            if (SelectedRow is not { } row) return;
            var (actor, connected) = SyncLab.Enabled
                ? await SyncLab.CheckInventoryAccessAsync()
                : (null, false);
            if (SyncLab.Enabled && actor is null)
                return;
            if (IsExit && connected && actor is not null)
            {
                _pendingOnlineExit = Store.StageOnlineExit(row.Product, _quantity, _note, _operationId, SyncLab.DeviceName, actor);
                await ConfirmOnlineExitAsync(_pendingOnlineExit);
                return;
            }
            var saved = Store.Save(row.Product, _kind, _quantity, _operationId, _note, actor, reconcile: SyncLab.Enabled);
            ResetMovement();
            Load();
            if (IsExit)
            {
                ShowSavedExit(saved);
            }
            else
            {
                _message = "Movimiento guardado en este equipo.";
            }
        }
        catch (ArgumentException ex) { _quantityError = ex.Message; }
        catch (ReviewRejectedException ex) { _error = ex.Message; }
        catch (InvalidOperationException ex) when (!CanRecordStock) { _error = ex.Message; }
        catch (Exception ex) { _error = StorageMessage(ex, "No se pudo guardar. Reintenta con la misma cantidad y tipo."); }
        finally { _busy = false; }
    }

    private async Task ConfirmOnlineExitAsync(SyncOperation operation)
    {
        if (SyncLab.Identity is not { } actor || actor.Id != operation.Authorization?.UserId)
        {
            _error = "La salida pendiente debe confirmarse con la cuenta que la registró.";
            return;
        }
        try
        {
            var result = await SyncLab.SubmitOnlineExitAsync(operation);
            var saved = Store.FinishOnlineExit(operation, result, actor);
            _pendingOnlineExit = null;
            _operationId = Guid.NewGuid();
            if (saved is not null)
            {
                _selectedSku = operation.Sku;
                ResetMovement();
                Load();
                ShowSavedExit(saved);
            }
            else
            {
                _error = result.Decision switch
                {
                    SyncDecision.InsufficientStock when result.Balance is long available && operation.Unit is { } unit =>
                        $"Salida bloqueada. El saldo confirmado es de {Quantity(ReviewAmount(available, unit), unit.Symbol)}.",
                    SyncDecision.UnknownProduct => "Salida bloqueada. El producto aún no tiene existencias confirmadas en la API.",
                    SyncDecision.IncompatibleUnit => "Salida bloqueada. Revisa la unidad y la precisión del producto.",
                    SyncDecision.PermissionChanged => "Salida bloqueada. Tu cuenta ya no tiene permiso para registrar movimientos.",
                    _ => "Salida bloqueada. La API detectó una operación con ese identificador."
                };
            }
        }
        catch (Exception error)
        {
            _error = StorageMessage(error, "No se pudo confirmar el resultado. Reintenta esta misma salida cuando la API esté disponible.");
        }
    }

    private void ShowSavedExit(Movement movement)
    {
        _savedExit = movement;
        _focusExitReceipt = true;
    }

    private void Simulate(string id, Simulation simulation)
    {
        _error = _message = null;
        try
        {
            Store.Simulate(id, simulation);
            Load();
            _message = "Respuesta simulada guardada.";
        }
        catch (Exception ex) { _error = StorageMessage(ex, "No se pudo guardar la respuesta simulada."); }
    }

    private static bool TryNumber(string value, out decimal amount) =>
        decimal.TryParse(value.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);
    private static StockState StockStatus(CatalogRow row) => StockStatus(row.Product, row.View.Balance);

    private static StockState StockStatus(Product product, decimal balance)
    {
        if (!product.Active) return StockState.Inactive;
        if (balance == 0) return StockState.Empty;
        return balance <= product.Minimum ? StockState.Low : StockState.Available;
    }

    private static string StockName(CatalogRow row) => StockStatus(row) switch
    {
        StockState.Inactive => "Inactivo", StockState.Empty => "Agotado", StockState.Low => "Stock bajo", _ => "Disponible"
    };

    private static string StockClass(CatalogRow row) => StockStatus(row) switch
    {
        StockState.Inactive => "neutral", StockState.Empty => "warning-held", StockState.Low => "warning", _ => "positive"
    };
    private static string Amount(decimal value) => value.ToString("0.######", Culture);
    private static string Quantity(decimal amount, string unit) => $"{Amount(amount)} {(amount == 1 ? unit : UnitName(unit))}";
    private static string Money(decimal value) => $"RD$ {value.ToString("N2", Culture)}";
    private static string UnitName(string symbol) => symbol switch { "bolsa" => "bolsas", "unidad" => "unidades", _ => symbol };
    private static string KindName(MovementKind kind) => kind == MovementKind.Entry ? "Entrada" : "Salida";
    private static decimal SignedValue(Product product, Movement movement) =>
        (movement.Kind == MovementKind.Entry ? 1 : -1) * InventoryStore.Amount(product, movement);
    private static string SignedAmount(MovementRow row) =>
        (row.Movement.Kind == MovementKind.Entry ? "+" : "−") +
        Quantity(InventoryStore.Amount(row.Product, row.Movement), row.Movement.Unit?.Symbol ?? row.Product.Unit.Symbol);
    private static string SimulationLabel(Simulation? result) => result switch
    {
        Simulation.NoResponse => "Sin respuesta", Simulation.Accepted => "Aceptación", Simulation.Review => "Requiere revisión", _ => "Sin simular"
    };

    private static string StorageMessage(Exception exception, string fallback)
    {
        System.Diagnostics.Debug.WriteLine(exception);
#if ANDROID
        if (exception is global::Android.Database.Sqlite.SQLiteDatabaseCorruptException)
            return "La base de inventario está dañada. StockUp conservó los archivos para revisión.";
#endif
        return fallback;
    }
}
