using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using StockUp.App.Inventory;

namespace StockUp.App.Components.Pages;

public partial class Home
{
    private LabUsersInbox? _users;
    private string _selectedUserId = "";
    private LabPermissions _permissionDraft = new(false, false, false);
    private (string UserId, ChangePermissionsCommand Command)? _permissionChange;
    private LabAccountAction? _accountAction;
    private (string? UserId, LabAccountAction Action, LabAccountCommand Command)? _accountChange;
    private string _accountName = "";
    private string _accountLogin = "";
    private string? _issuedCredential;
    private bool _showIssuedCredential;
    private bool _usersBusy;
    private bool _focusAccountEditor;
    private ElementReference _accountEditorHeading;
    private string? _usersError;
    private string? _usersMessage;

    private LabUserPermissions? SelectedLabUser => _users?.Users.FirstOrDefault(user => user.Id == _selectedUserId);
    private bool CanEditPermissions => _users?.Identity.IsAdministrator == true;
    private bool PermissionsLocked => AccountLocked || _accountAction is not null;
    private bool AccountLocked => _usersBusy || _permissionChange is not null || _accountChange is not null;

    private async Task OpenUsersAsync()
    {
        Go(Page.Users);
        await RefreshUsersAsync();
    }

    private async Task RefreshUsersAsync()
    {
        if (!SyncLab.Enabled || PermissionsLocked)
            return;
        _usersBusy = true;
        _usersError = _usersMessage = null;
        try
        {
            var data = await SyncLab.ReadUsersAsync();
            _users = data;
            SelectLabUser(data.Users.Any(user => user.Id == _selectedUserId) ? _selectedUserId : data.Identity.Id);
        }
        catch (ReviewRejectedException error)
        {
            _users = null;
            _usersError = error.Message;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            _usersError = "No se pudieron consultar los permisos en la API local.";
        }
        finally { _usersBusy = false; }
    }

    private void BeginAccountAction(LabAccountAction action)
    {
        if (!CanEditPermissions || AccountLocked)
            return;
        _usersMessage = _usersError = null;
        _issuedCredential = null;
        _showIssuedCredential = false;
        _accountAction = action;
        _focusAccountEditor = true;
        _accountName = action == LabAccountAction.Create ? "" : SelectedLabUser?.Name ?? "";
        _accountLogin = action == LabAccountAction.Create ? "" : SelectedLabUser?.Login ?? "";
    }

    private async Task SaveAccountAsync()
    {
        if (_usersBusy || !CanEditPermissions || _users is not { } snapshot || _accountAction is not { } action)
            return;
        var selected = SelectedLabUser;
        if (action != LabAccountAction.Create && (selected is null || selected.Active == (action == LabAccountAction.Reactivate)))
            return;
        var create = action == LabAccountAction.Create;
        var hasProfile = action is LabAccountAction.Create or LabAccountAction.Edit;
        (string? UserId, LabAccountAction Action, LabAccountCommand Command) pending = _accountChange ??
            (create ? null : selected!.Id, action, new LabAccountCommand(Guid.NewGuid(), create ? 0 : selected!.AccountVersion,
                hasProfile ? _accountName.Trim() : null, hasProfile ? _accountLogin.Trim() : null,
                create ? "stockup-lab-" + RandomNumberGenerator.GetHexString(64) : null));
        _accountChange = pending;
        _usersBusy = true;
        _usersError = _usersMessage = null;
        try
        {
            var updated = await SyncLab.ChangeAccountAsync(pending.UserId, pending.Action, pending.Command);
            _users = snapshot with { Users = snapshot.Users.Where(user => user.Id != updated.Id).Append(updated)
                .OrderByDescending(user => user.Active).ThenBy(user => user.Name, StringComparer.Create(Culture, true)).ToArray() };
            SelectLabUser(updated.Id);
            _issuedCredential = updated.Active ? pending.Command.Credential : null;
            _accountChange = null;
            _accountAction = null;
            _usersMessage = pending.Action switch
            {
                LabAccountAction.Create => "Usuario creado.",
                LabAccountAction.Deactivate => "Usuario desactivado. Su historial se conserva.",
                LabAccountAction.Reactivate => "Usuario reactivado con sus permisos anteriores.",
                _ => "Usuario actualizado."
            };
        }
        catch (ReviewRejectedException error)
        {
            _accountChange = null;
            _usersError = error.Message;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            _usersError = "No se pudo confirmar la operación. Reintenta cuando vuelva la API local.";
        }
        finally { _usersBusy = false; }
    }

    private void SelectLabUser(string? id)
    {
        if (_selectedUserId != id)
        {
            _issuedCredential = null;
            _showIssuedCredential = false;
        }
        _selectedUserId = id ?? "";
        if (SelectedLabUser is { } user)
            _permissionDraft = user.Permissions;
    }

    private async Task SavePermissionsAsync()
    {
        if (_usersBusy || !CanEditPermissions || _users is not { } snapshot || SelectedLabUser is not { Active: true } selected)
            return;
        (string UserId, ChangePermissionsCommand Command) pending = _permissionChange ??
            (selected.Id, new ChangePermissionsCommand(Guid.NewGuid(), selected.Version, _permissionDraft));
        _permissionChange = pending;
        _usersBusy = true;
        _usersError = _usersMessage = null;
        try
        {
            var updated = await SyncLab.ChangePermissionsAsync(pending.UserId, pending.Command);
            _users = snapshot with { Users = snapshot.Users.Select(user => user.Id == updated.Id ? updated : user).ToArray() };
            SelectLabUser(updated.Id);
            _permissionChange = null;
            _usersMessage = "Permisos guardados.";
        }
        catch (ReviewRejectedException error)
        {
            _permissionChange = null;
            _usersError = error.Message;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            _usersError = "No se pudo confirmar el cambio. Reintenta cuando vuelva la API local.";
        }
        finally { _usersBusy = false; }
    }
}
