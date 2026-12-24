using System.Text.Json;

namespace StockUp.Infrastructure;

public sealed partial class LocalSyncLedger
{
    public ReviewIdentity ReadEffectiveIdentity(ReviewIdentity actor)
    {
        using var database = OpenForPermissions();
        return EffectiveIdentity(database, actor);
    }

    public LabUsersInbox ReadUsers(ReviewIdentity actor)
    {
        using var database = OpenForPermissions();
        return database.Transaction(() =>
        {
            RequireCurrentSession(database, actor);
            var caller = RequireActiveAccount(database, actor.Id);
            var users = caller.IsAdministrator ? database.Query("""
                SELECT id, name, login, active, administrator, version FROM lab_users
                ORDER BY active DESC, administrator DESC, name COLLATE NOCASE, id
                """).Select(ReadAccount).ToArray() : new[] { caller };
            return new LabUsersInbox(ToReviewIdentity(database, caller),
                users.Select(user => ReadUser(database, user)).ToArray());
        });
    }

    public LabUserPermissions ChangePermissions(string userId, ChangePermissionsCommand command, ReviewIdentity actor)
    {
        if (!actor.IsAdministrator)
            throw new ReviewPermissionException("Solo el administrador puede cambiar permisos.");
        if (command.Id == Guid.Empty || command.ExpectedVersion < 0 || command.Permissions is null)
            throw new ArgumentException("El cambio de permisos no es válido.");
        using var database = OpenForPermissions();
        return database.Transaction(() =>
        {
            RequireCurrentSession(database, actor);
            var administrator = RequireAdministrator(database, actor.Id);
            var user = FindAccount(database, userId) ?? throw new KeyNotFoundException();
            var current = ReadUser(database, user);
            var payload = JsonSerializer.Serialize(command);
            var prior = database.Query("SELECT user_id, actor_id, request FROM lab_permission_audit WHERE id = ?",
                command.Id.ToString("D")).SingleOrDefault();
            if (prior is not null)
            {
                if (prior[0] == userId && prior[1] == actor.Id && prior[2] == payload)
                    return current;
                throw new ReviewRejectedException("El identificador de cambio ya se usó con otros datos.");
            }
            if (command.ExpectedVersion != current.Version)
                throw new ReviewRejectedException("Los permisos cambiaron. Actualiza para consultar la versión vigente.");
            if (!current.Active)
                throw new ReviewRejectedException("La cuenta está desactivada.");
            var next = command.Permissions with { CanRecordMovements = command.Permissions.CanRecordMovements ?? current.Permissions.CanRecordMovements };
            if (current.Permissions == next)
                return current;

            var version = current.Version + 1;
            var entry = new PermissionAuditEvent(command.Id, DateTimeOffset.UtcNow, administrator.Id, administrator.Profile.Name,
                user.Id, user.Profile.Name, version, current.Permissions, next);
            database.Execute("""
                INSERT INTO lab_user_permissions(user_id, version, permissions) VALUES (?, ?, ?)
                ON CONFLICT(user_id) DO UPDATE SET version = excluded.version, permissions = excluded.permissions
                """, userId, Number(version), JsonSerializer.Serialize(next));
            database.Execute("""
                INSERT INTO lab_permission_audit(id, user_id, actor_id, request, event)
                VALUES (?, ?, ?, ?, ?)
                """, command.Id.ToString("D"), userId, actor.Id, payload, JsonSerializer.Serialize(entry));
            return current with { Version = version, Permissions = next };
        });
    }

    public PermissionAuditEvent[] ReadPermissionAudit(ReviewIdentity actor)
    {
        if (!actor.IsAdministrator)
            return [];
        using var database = OpenForPermissions();
        return database.Query("SELECT event FROM lab_permission_audit ORDER BY rowid DESC")
            .Select(row => JsonSerializer.Deserialize<PermissionAuditEvent>(row[0]) ??
                throw new InvalidDataException("El evento de permisos está incompleto.")).ToArray();
    }

    private static bool MovementRequiresPermissionReview(PlatformDatabase database, ReviewIdentity actor, int recordedVersion)
    {
        if (!actor.CanRecordMovements || recordedVersion > actor.PermissionVersion)
            return true;
        if (recordedVersion == actor.PermissionVersion)
            return false;

        return database.Query("SELECT event FROM lab_permission_audit WHERE user_id = ?", actor.Id)
            .Select(row => JsonSerializer.Deserialize<PermissionAuditEvent>(row[0]) ??
                throw new InvalidDataException("El evento de permisos está incompleto."))
            .Any(entry => entry.Version > recordedVersion && entry.After.CanRecordMovements == false);
    }

    private static ReviewIdentity EffectiveIdentity(PlatformDatabase database, ReviewIdentity actor)
    {
        RequireCurrentSession(database, actor);
        return ToReviewIdentity(database, RequireActiveAccount(database, actor.Id));
    }

    private static ReviewIdentity ToReviewIdentity(PlatformDatabase database, LabAccount account)
    {
        var user = ReadUser(database, account);
        var permissions = user.Permissions;
        var canRecord = permissions.CanRecordMovements == true;
        return new ReviewIdentity(account.Id, account.Profile.Name, permissions.CanResolve, permissions.CanApprove,
            permissions.CanRequestAdjustment && canRecord, account.IsAdministrator, RoleFor(account), canRecord, user.Version);
    }

    private static InventoryRole RoleFor(LabAccount account) => LabReviewCredentials.DefaultUsers
        .FirstOrDefault(user => user.Id == account.Id)?.Role ?? InventoryRole.Consulta;

    private static LabUserPermissions ReadUser(PlatformDatabase database, LabAccount account)
    {
        var stored = database.Query("SELECT version, permissions FROM lab_user_permissions WHERE user_id = ?",
            account.Id).SingleOrDefault();
        var defaults = LabReviewCredentials.DefaultUsers.FirstOrDefault(user => user.Id == account.Id);
        var permissions = stored is null ? new LabPermissions(defaults?.CanResolve == true, defaults?.CanRequestAdjustment == true,
            defaults?.CanApprove == true) :
            JsonSerializer.Deserialize<LabPermissions>(stored[1]) ?? throw new InvalidDataException("Los permisos guardados están incompletos.");
        return new LabUserPermissions(account.Id, account.Profile.Name, RoleFor(account).ToString(),
            stored is null ? 0 : checked((int)Parse(stored[0])),
            permissions with { CanRecordMovements = permissions.CanRecordMovements ?? (defaults?.CanRecordMovements == true) },
            account.Profile.Login, account.Profile.Active, account.Version);
    }

    private PlatformDatabase OpenForPermissions()
    {
        var database = Open();
        try
        {
            EnsureAccountTables(database);
            database.Execute("""
                CREATE TABLE IF NOT EXISTS lab_user_permissions(
                    user_id TEXT PRIMARY KEY, version INTEGER NOT NULL, permissions TEXT NOT NULL
                )
                """);
            database.Execute("""
                CREATE TABLE IF NOT EXISTS lab_permission_audit(
                    id TEXT PRIMARY KEY, user_id TEXT NOT NULL, actor_id TEXT NOT NULL, request TEXT NOT NULL, event TEXT NOT NULL
                )
                """);
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }
}
