using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace StockUp.App.Inventory;

// Lab databases use their own session workspace on each device.
internal sealed class SyncLabSession(Guid id, string? privateFiles = null, int? usbPort = null,
    ILabSessionStorage? sessionStorage = null, bool useDemoAdministrator = false)
{
    internal const string EnvironmentKey = "STOCKUP_SYNC_LAB";
    internal const string DemoSignInEnvironmentKey = "STOCKUP_DEMO_AUTOMATIC_SIGN_IN";
    internal static readonly Guid OpeningMovementId = new("5dea9419-9334-4d37-92af-bd414a9fbca3");

    internal bool Enabled => id != Guid.Empty;
    internal string Token => id.ToString("N");
    internal string DirectoryPath => Path.Combine(privateFiles ?? Path.GetTempPath(), "StockUp-SyncLab-" + Token);
    internal string DatabasePath => Path.Combine(DirectoryPath, "dispositivo.db");
    internal string PortPath => Path.Combine(DirectoryPath, "puerto.txt");
    internal string DeviceName => usbPort is null ? LabProtocol.Device : LabProtocol.AndroidDevice;
    private readonly SemaphoreSlim _authenticationGate = new(1);
    private int _pendingDemoSignIn = useDemoAdministrator ? 1 : 0;
    private volatile LabSignInResponse? _authentication;
    internal ReviewIdentity? Identity => _authentication?.Identity;
    internal event Action? SessionClosed;

    internal static Guid ParseId(string value) =>
        Guid.TryParseExact(value, "N", out var sessionId) && sessionId != Guid.Empty
            ? sessionId
            : throw new ArgumentException("La sesión local requiere un identificador de prueba válido.");

    internal async Task InitializeSessionAsync()
    {
        var startDemoSession = Interlocked.Exchange(ref _pendingDemoSignIn, 0) == 1;
        await RestoreSessionAsync();
        if (!Enabled || !startDemoSession || Identity is not null)
            return;

        using var file = File.OpenRead(Path.Combine(DirectoryPath, "identidades.json"));
        using var accounts = await JsonDocument.ParseAsync(file);
        if (accounts.RootElement.ValueKind != JsonValueKind.Object ||
            !accounts.RootElement.TryGetProperty("Administrator", out var property) ||
            property.ValueKind != JsonValueKind.String || property.GetString() is not { Length: 64 } credential)
            throw new ReviewRejectedException("Falta la credencial ficticia de esta sesión.");

        await SignInAsync("administrador-lab", credential);
    }

    private async Task RestoreSessionAsync()
    {
        if (sessionStorage is null)
            return;

        var saved = await sessionStorage.ReadAsync();
        if (saved is null)
            return;
        if (!IsCurrent(saved))
        {
            sessionStorage.Remove();
            return;
        }

        _authentication = saved;
        try
        {
            await CheckInventoryAccessAsync();
        }
        catch (Exception error) when (error is ReviewRejectedException or HttpRequestException or JsonException or InvalidDataException)
        {
            // Red interrumpida se trata en CheckInventoryAccessAsync; una respuesta inválida no autoriza el arranque.
            await InvalidateSessionAsync(saved.AccessToken);
        }
    }

    internal async Task SignInAsync(string login, string credential)
    {
        using var client = await CreateTransportAsync();
        using var response = await client.PostAsJsonAsync($"{LabProtocol.AuthPath}/sign-in", new LabSignInRequest(login, credential));
        await EnsureReviewResponseAsync(response);
        var authentication = await response.Content.ReadFromJsonAsync<LabSignInResponse>();
        if (!IsCurrent(authentication))
            throw new ReviewRejectedException("La API local no confirmó una sesión vigente.");

        await _authenticationGate.WaitAsync();
        try
        {
            if (sessionStorage is not null)
                await sessionStorage.SaveAsync(authentication);
            _authentication = authentication;
        }
        finally { _authenticationGate.Release(); }
    }

    internal async Task EndSessionAsync()
    {
        LabSignInResponse? active;
        await _authenticationGate.WaitAsync();
        try
        {
            active = _authentication;
            _authentication = null;
            sessionStorage?.Remove();
        }
        finally { _authenticationGate.Release(); }
        if (active is null)
            return;
        using var client = await CreateTransportAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", active.AccessToken);
        using var response = await client.PostAsync($"{LabProtocol.AuthPath}/sign-out", null);
        response.EnsureSuccessStatusCode();
    }

    internal async Task SendAsync(InventoryStore store)
    {
        var actor = await RefreshInventoryPermissionsAsync() ?? throw new ReviewRejectedException("Inicia sesión para continuar.");
        using var client = await CreateClientAsync();
        await LocalSyncClient.SendPendingAsync(store, DeviceName, OpeningMovementId, client, actor.Id);
    }

    internal async Task SyncCatalogAsync(InventoryStore store)
    {
        var actor = Identity ?? throw new ReviewRejectedException("Inicia sesión para sincronizar el catálogo.");
        using var client = await CreateClientAsync();
        foreach (var registration in store.ReadPendingProducts(actor.Id))
        {
            using var response = await client.PostAsJsonAsync(LabProtocol.CatalogPath, registration);
            await EnsureReviewResponseAsync(response);
            var result = await response.Content.ReadFromJsonAsync<CatalogRegistrationResult>();
            if (result?.Product is { } product && product.Registration == registration)
                store.ApplyPublishedCatalog([product]);
            else if (result?.Product is null && result?.ReviewReason is { Length: > 0 } reason)
                store.MarkCatalogForReview(registration, reason);
            else
                throw new InvalidDataException("La API devolvió un alta de catálogo inválida.");
        }

        var blocked = new HashSet<Guid>();
        foreach (var edit in store.ReadPendingCatalogEdits(actor.Id))
        {
            if (blocked.Contains(edit.RegistrationId))
                continue;
            using var response = await client.PostAsJsonAsync(LabProtocol.CatalogEditsPath, edit);
            await EnsureReviewResponseAsync(response);
            var result = await response.Content.ReadFromJsonAsync<CatalogEditResult>();
            if (result is null || result.Id != edit.Id ||
                (result.Revision is long revision ? revision != edit.ExpectedRevision + 1 || result.ReviewReason is not null :
                    string.IsNullOrWhiteSpace(result.ReviewReason)))
                throw new InvalidDataException("La API devolvió un resultado de edición inválido.");
            store.RecordCatalogEditResult(edit, result);
            if (result.ReviewReason is not null)
                blocked.Add(edit.RegistrationId);
        }

        await RefreshCatalogAsync(store, client);
    }

    private static async Task RefreshCatalogAsync(InventoryStore store, HttpClient client)
    {
        var cases = await client.GetFromJsonAsync<CatalogReviewCase[]>(LabProtocol.CatalogReviewsPath)
            ?? throw new InvalidDataException("La API no devolvió los casos de catálogo.");
        var catalog = await client.GetFromJsonAsync<PublishedProduct[]>(LabProtocol.CatalogPath)
            ?? throw new InvalidDataException("La API no devolvió el catálogo.");
        store.ApplyCatalogSnapshot(cases, catalog);
    }

    internal async Task ResolveCatalogReviewAsync(InventoryStore store, long id, CatalogReviewCommand command)
    {
        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync($"{LabProtocol.CatalogReviewsPath}/{id}", command);
        await EnsureReviewResponseAsync(response);
        var result = await response.Content.ReadFromJsonAsync<CatalogReviewCase>();
        if (result?.Id != id || !result.Events.Any(item => item.Command == command))
            throw new JsonException("La API local no confirmó esta revisión.");
        await RefreshCatalogAsync(store, client);
    }

    internal async Task RefreshCatalogAsync(InventoryStore store)
    {
        using var client = await CreateClientAsync();
        await RefreshCatalogAsync(store, client);
    }

    internal async Task<ReviewIdentity?> RefreshInventoryPermissionsAsync() =>
        (await CheckInventoryAccessAsync()).Identity;

    internal async Task<(ReviewIdentity? Identity, bool Connected)> CheckInventoryAccessAsync()
    {
        var previous = await RequireAuthenticationAsync();
        try
        {
            using var client = await CreateTransportAsync(previous.AccessToken);
            using var response = await client.GetAsync($"{LabProtocol.AuthPath}/session");
            await EnsureReviewResponseAsync(response);
            var identity = await response.Content.ReadFromJsonAsync<ReviewIdentity>() ??
                throw new InvalidDataException("La API no devolvió los permisos de la cuenta.");
            await _authenticationGate.WaitAsync();
            try
            {
                var active = _authentication;
                if (active?.AccessToken != previous.AccessToken)
                    return (null, false);
                if (identity.PermissionVersion >= active.Identity.PermissionVersion && identity != active.Identity)
                {
                    active = active with { Identity = identity };
                    _authentication = active;
                    if (sessionStorage is not null)
                    {
                        // No conservar permisos anteriores si falla la escritura de esta revisión.
                        sessionStorage.Remove();
                        await sessionStorage.SaveAsync(active);
                    }
                }
                return (active.Identity, true);
            }
            finally { _authenticationGate.Release(); }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException ||
            error is HttpRequestException requestError &&
            (requestError.StatusCode is not { } statusCode || (int)statusCode >= 500))
        {
            var active = _authentication;
            if (active?.AccessToken != previous.AccessToken)
                return (null, false);
            if (IsCurrent(active))
                return (active.Identity, false);
            await InvalidateSessionAsync(previous.AccessToken);
            return (null, false);
        }
    }

    internal async Task RefreshConfirmedStockAsync(InventoryStore store)
    {
        var pending = store.ReadSyncQueue(DeviceName, OpeningMovementId)
            .Where(operation => operation.Authorization is not null).Select(StockPendingReference.From).ToArray();
        // Keep each request below the lab API's body limit, then commit one coherent consultation.
        var batches = pending.Chunk(50).DefaultIfEmpty(Array.Empty<StockPendingReference>());
        using var client = await CreateClientAsync();
        ConfirmedStockSnapshot? snapshot = null;
        var receipts = new List<SyncAcknowledgement>();
        foreach (var batch in batches)
        {
            using var response = await client.PostAsJsonAsync(LabProtocol.ConfirmedStockPath, new StockReconciliationRequest(batch));
            await EnsureReviewResponseAsync(response);
            var result = await response.Content.ReadFromJsonAsync<StockReconciliation>();
            var requestedIds = batch.Select(reference => reference.Id).ToHashSet();
            if (result?.Snapshot?.ReceiptSequence is not >= 0 || result.Receipts is null ||
                result.Receipts.Any(receipt => receipt?.Result is not { Sequence: > 0 } decision ||
                    !requestedIds.Contains(receipt.Id) || decision.Sequence > result.Snapshot.ReceiptSequence ||
                    !Enum.IsDefined(decision.Decision)) ||
                result.Receipts.Select(receipt => receipt.Id).Distinct().Count() != result.Receipts.Length)
                throw new InvalidDataException("La API no devolvió una conciliación válida.");
            if (snapshot is not null && snapshot.ReceiptSequence != result.Snapshot.ReceiptSequence)
                throw new InvalidDataException("El servidor recibió movimientos durante la consulta de saldos. Vuelve a sincronizar.");
            snapshot = result.Snapshot;
            receipts.AddRange(result.Receipts);
        }
        store.SaveConfirmedStock(snapshot!, receipts.ToArray());
    }

    internal async Task<OnlineExitResponse> SubmitOnlineExitAsync(SyncOperation operation)
    {
        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync(LabProtocol.OnlineExitsPath, operation);
        await EnsureReviewResponseAsync(response);
        var result = await response.Content.ReadFromJsonAsync<OnlineExitResponse>();
        if (result is null || !Enum.IsDefined(result.Decision) ||
            (result.Decision == SyncDecision.Applied
                ? result.Receipt is not { Result.Sequence: > 0 } receipt || receipt.Id != operation.Id ||
                    receipt.Result.Decision != SyncDecision.Applied || result.Balance is not >= 0 || receipt.Result.BalanceAfter != result.Balance
                : result.Receipt is not null))
            throw new InvalidDataException("La API no devolvió un resultado válido para esta salida.");
        return result;
    }

    internal async Task<ReviewIdentity> RefreshReviewsAsync(InventoryStore store)
    {
        using var client = await CreateClientAsync();
        using var response = await client.GetAsync(LabProtocol.ReviewsPath);
        await EnsureReviewResponseAsync(response);
        var inbox = await response.Content.ReadFromJsonAsync<ReviewInbox>() ??
            throw new InvalidDataException("La API local no devolvió los casos.");
        CacheReceivedCases(store, inbox.Cases);
        return inbox.Identity;
    }

    internal async Task<AdjustmentRegisterSnapshot> ReadAdjustmentsAsync()
    {
        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"{LabProtocol.ReviewsPath}/adjustments");
        await EnsureReviewResponseAsync(response);
        var inbox = await response.Content.ReadFromJsonAsync<AdjustmentRegisterInbox>() ??
            throw new InvalidDataException("La API local no devolvió las solicitudes de ajuste.");
        return new AdjustmentRegisterSnapshot(DateTimeOffset.UtcNow, inbox.Identity, inbox.Items);
    }

    internal Task<LabAuditInbox> ReadAuditAsync() => ReadLabResourceAsync<LabAuditInbox>("audit");

    internal Task<LabUsersInbox> ReadUsersAsync() => ReadLabResourceAsync<LabUsersInbox>("users");

    internal async Task<LabUserPermissions> ChangeAccountAsync(string? userId, LabAccountAction action, LabAccountCommand command)
    {
        var path = action switch
        {
            LabAccountAction.Create => "users",
            LabAccountAction.Edit => $"users/{Uri.EscapeDataString(userId!)}/profile",
            LabAccountAction.Deactivate => $"users/{Uri.EscapeDataString(userId!)}/deactivate",
            LabAccountAction.Reactivate => $"users/{Uri.EscapeDataString(userId!)}/reactivate",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync($"{LabProtocol.ReviewsPath}/{path}", command);
        await EnsureReviewResponseAsync(response);
        var user = await response.Content.ReadFromJsonAsync<LabUserPermissions>();
        return user is not null && (userId is null || user.Id == userId) ? user :
            throw new InvalidDataException("La API no confirmó la operación de usuario.");
    }

    internal async Task<LabUserPermissions> ChangePermissionsAsync(string userId, ChangePermissionsCommand command)
    {
        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync($"{LabProtocol.ReviewsPath}/users/{Uri.EscapeDataString(userId)}/permissions", command);
        await EnsureReviewResponseAsync(response);
        var user = await response.Content.ReadFromJsonAsync<LabUserPermissions>();
        return user is not null && user.Id == userId ? user :
            throw new InvalidDataException("La API no confirmó los permisos del usuario seleccionado.");
    }

    private async Task<T> ReadLabResourceAsync<T>(string resource) where T : class
    {
        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"{LabProtocol.ReviewsPath}/{resource}");
        await EnsureReviewResponseAsync(response);
        return await response.Content.ReadFromJsonAsync<T>() ??
            throw new InvalidDataException("La API local no devolvió los datos solicitados.");
    }

    internal Task SubmitReviewAsync(InventoryStore store, Guid operationId, ReviewCommand command) =>
        SubmitReviewCommandAsync(store, operationId, command.Id, $"{LabProtocol.ReviewsPath}/{operationId:D}", command);

    internal Task<ReconciliationCase> DecideAdjustmentAsync(InventoryStore store, Guid operationId, AdjustmentDecision command, ReviewAction action)
    {
        var endpoint = action switch
        {
            ReviewAction.ApproveAdjustment => "approvals",
            ReviewAction.RejectAdjustment => "rejections",
            ReviewAction.CancelAdjustment => "cancellations",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return SubmitReviewCommandAsync(store, operationId, command.Id, $"{LabProtocol.ReviewsPath}/{operationId:D}/{endpoint}", command);
    }

    private async Task<ReconciliationCase> SubmitReviewCommandAsync<T>(InventoryStore store, Guid operationId, Guid commandId, string path, T command)
    {
        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync(path, command);
        await EnsureReviewResponseAsync(response);
        var review = await response.Content.ReadFromJsonAsync<ReconciliationCase>();
        if (review is null || review.OperationId != operationId || !review.History.Any(item => item.Id == commandId))
            throw new JsonException("La API local no confirmó esta revisión.");
        CacheReceivedCases(store, new[] { review });
        return review;
    }

    private static void CacheReceivedCases(InventoryStore store, IEnumerable<ReconciliationCase> cases)
    {
        // A case reviewed in the register may not have a movement on this device.
        var received = store.ReadSyncReceipts();
        store.CacheReconciliationCases(cases.Where(review =>
            received.TryGetValue(review.OperationId, out var receipt) &&
            receipt.Acknowledgement.Result.Decision is not (SyncDecision.Applied or SyncDecision.IdConflict)));
    }

    private static async Task EnsureReviewResponseAsync(HttpResponseMessage response)
    {
        if ((response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            && response.Content.Headers.ContentType?.MediaType == "application/json")
            throw new ReviewRejectedException(await response.Content.ReadFromJsonAsync<string>() ??
                "La API local rechazó la revisión.");
        response.EnsureSuccessStatusCode();
    }

    private async Task<HttpClient> CreateClientAsync()
    {
        var active = await RequireAuthenticationAsync();
        return await CreateTransportAsync(active.AccessToken);
    }

    private static bool IsCurrent([NotNullWhen(true)] LabSignInResponse? authentication) =>
        authentication is { AccessToken.Length: 64, Identity.Id.Length: > 0 } &&
        authentication.ExpiresAt > DateTimeOffset.UtcNow;

    private async Task<LabSignInResponse> RequireAuthenticationAsync()
    {
        var active = _authentication;
        if (IsCurrent(active))
            return active;
        if (active is not null)
            await InvalidateSessionAsync(active.AccessToken);
        throw new ReviewRejectedException("Inicia sesión para continuar.");
    }

    private async Task<HttpClient> CreateTransportAsync(string? accessToken = null)
    {
        var port = usbPort.GetValueOrDefault();
        if (!Enabled || (usbPort is null && (!File.Exists(PortPath) ||
            !int.TryParse(await File.ReadAllTextAsync(PortPath), NumberStyles.None, CultureInfo.InvariantCulture, out port))) ||
            port is < 1 or > 65535)
            throw new IOException("La API local de prueba no está disponible.");

        var transport = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        var handler = accessToken is null ? (HttpMessageHandler)transport :
            new SessionMonitor(transport, () => InvalidateSessionAsync(accessToken));
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.Add(LabProtocol.SessionHeader, Token);
        if (accessToken is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private async Task InvalidateSessionAsync(string token)
    {
        await _authenticationGate.WaitAsync();
        try
        {
            if (_authentication?.AccessToken != token)
                return;
            _authentication = null;
            try { sessionStorage?.Remove(); }
            finally { SessionClosed?.Invoke(); }
        }
        finally { _authenticationGate.Release(); }
    }

    private sealed class SessionMonitor(HttpMessageHandler transport, Func<Task> closeSession) : DelegatingHandler(transport)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            try
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    await closeSession();
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }
}
