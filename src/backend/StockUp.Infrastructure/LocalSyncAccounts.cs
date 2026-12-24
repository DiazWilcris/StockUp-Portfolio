using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StockUp.Infrastructure;

public sealed partial class LocalSyncLedger
{
    private sealed record LabAccount(string Id, LabAccountProfile Profile, bool IsAdministrator, int Version);

    public LabUserPermissions ChangeAccount(string? userId, LabAccountCommand command, LabAccountAction action, ReviewIdentity actor)
    {
        if (!actor.IsAdministrator)
            throw new ReviewPermissionException("Solo el administrador puede gestionar usuarios.");
        if (command.Id == Guid.Empty || command.ExpectedVersion < 0 || !Enum.IsDefined(action))
            throw new ArgumentException("La operación de usuario no es válida.");
        var profile = action is LabAccountAction.Create or LabAccountAction.Edit ? ReadProfile(command) : null;
        if (action == LabAccountAction.Create && !IsIssuedCredential(command.Credential))
            throw new ArgumentException("Falta una credencial válida para la sesión de prueba.");

        using var database = OpenForPermissions();
        return database.Transaction(() =>
        {
            RequireCurrentSession(database, actor);
            var administrator = RequireAdministrator(database, actor.Id);
            var commandId = command.Id.ToString("D");
            var fingerprint = Hash(JsonSerializer.Serialize(command));
            var prior = database.Query("SELECT user_id, actor_id, action, fingerprint FROM lab_account_audit WHERE id = ?",
                commandId).SingleOrDefault();
            if (prior is not null)
            {
                if (prior[1] == actor.Id && prior[2] == action.ToString() && prior[3] == fingerprint &&
                    (userId is null || userId == prior[0]))
                    return ReadUser(database, FindAccount(database, prior[0]) ?? throw new KeyNotFoundException());
                throw new ReviewRejectedException("El identificador de operación ya se usó con otros datos.");
            }

            var current = userId is null ? null : FindAccount(database, userId) ?? throw new KeyNotFoundException();
            if (current?.Version is int version && version != command.ExpectedVersion)
                throw new ReviewRejectedException("La cuenta cambió. Actualiza antes de continuar.");
            if (action == LabAccountAction.Reactivate && current is { Profile.Active: true })
                throw new ReviewRejectedException("La cuenta ya está activa.");
            if (action != LabAccountAction.Reactivate && current is { Profile.Active: false })
                throw new ReviewRejectedException("La cuenta ya está desactivada.");
            if (action == LabAccountAction.Deactivate && current is { IsAdministrator: true })
                throw new ReviewRejectedException("El administrador de la sesión debe permanecer activo.");

            var after = profile ?? (current!.Profile with { Active = action == LabAccountAction.Reactivate });
            if (current is not null && current.Profile == after)
                return ReadUser(database, current);
            if (profile is not null && database.Query("SELECT id FROM lab_users WHERE login = ? AND id <> ?",
                    after.Login, userId ?? "").Count != 0)
                throw new ReviewRejectedException("Ese identificador de acceso ya está en uso.");

            var account = new LabAccount(userId ?? Guid.NewGuid().ToString("D"), after, current?.IsAdministrator ?? false,
                (current?.Version ?? 0) + 1);
            if (action == LabAccountAction.Create)
            {
                database.Execute("""
                    INSERT INTO lab_users(id, name, login, active, administrator, version, credential_hash)
                    VALUES (?, ?, ?, 1, 0, ?, ?)
                    """, account.Id, after.Name, after.Login, Number(account.Version), Hash(command.Credential!));
            }
            else if (profile is null)
            {
                database.Execute("UPDATE lab_users SET active = ?, version = ? WHERE id = ?",
                    after.Active ? "1" : "0", Number(account.Version), account.Id);
                if (!after.Active)
                    database.Execute("DELETE FROM lab_sessions WHERE user_id = ?", account.Id);
            }
            else
            {
                database.Execute("UPDATE lab_users SET name = ?, login = ?, version = ? WHERE id = ?",
                    after.Name, after.Login, Number(account.Version), account.Id);
            }

            var entry = new LabAccountAuditEvent(command.Id, DateTimeOffset.UtcNow, administrator.Id, administrator.Profile.Name,
                account.Id, action, account.Version, current?.Profile, after);
            database.Execute("""
                INSERT INTO lab_account_audit(id, user_id, actor_id, action, fingerprint, event)
                VALUES (?, ?, ?, ?, ?, ?)
                """, commandId, account.Id, administrator.Id, action.ToString(), fingerprint, JsonSerializer.Serialize(entry));
            return ReadUser(database, account);
        });
    }

    public LabAccountAuditEvent[] ReadAccountAudit(ReviewIdentity actor)
    {
        if (!actor.IsAdministrator)
            return [];
        using var database = OpenForPermissions();
        return database.Query("SELECT event FROM lab_account_audit ORDER BY rowid DESC")
            .Select(row => JsonSerializer.Deserialize<LabAccountAuditEvent>(row[0]) ??
                throw new InvalidDataException("El evento de usuario está incompleto.")).ToArray();
    }

    private static LabAccountProfile ReadProfile(LabAccountCommand command)
    {
        var name = command.Name?.Trim() ?? "";
        var login = command.Login?.Trim().ToLowerInvariant() ?? "";
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Escribe un nombre de hasta 80 caracteres.");
        if (login.Length is < 3 or > 32 || login.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException("Usa de 3 a 32 letras, números, guiones o guiones bajos para el identificador de acceso.");
        return new LabAccountProfile(name, login, Active: true);
    }

    private static bool IsIssuedCredential(string? credential) => credential is { Length: 76 } &&
        credential.StartsWith("stockup-lab-", StringComparison.Ordinal) && credential.Skip(12).All(char.IsAsciiHexDigit);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static LabAccount? FindAccount(PlatformDatabase database, string userId) =>
        database.Query("SELECT id, name, login, active, administrator, version FROM lab_users WHERE id = ?", userId)
            .Select(ReadAccount).SingleOrDefault();

    private static LabAccount ReadAccount(string[] row) =>
        new(row[0], new LabAccountProfile(row[1], row[2], row[3] == "1"), row[4] == "1", checked((int)Parse(row[5])));

    private static LabAccount RequireActiveAccount(PlatformDatabase database, string id) =>
        FindAccount(database, id) is { Profile.Active: true } account ? account :
            throw new ReviewPermissionException("Esta cuenta de prueba está desactivada o no está disponible.");

    private static LabAccount RequireAdministrator(PlatformDatabase database, string id) =>
        RequireActiveAccount(database, id) is { IsAdministrator: true } account ? account :
            throw new ReviewPermissionException("Solo el administrador puede gestionar usuarios y permisos.");

    private static void EnsureAccountTables(PlatformDatabase database)
    {
        database.Execute("""
            CREATE TABLE IF NOT EXISTS lab_users(
                id TEXT PRIMARY KEY, name TEXT NOT NULL, login TEXT NOT NULL UNIQUE COLLATE NOCASE,
                active INTEGER NOT NULL CHECK(active IN (0, 1)), administrator INTEGER NOT NULL CHECK(administrator IN (0, 1)),
                version INTEGER NOT NULL, credential_hash TEXT UNIQUE
            )
            """);
        database.Execute("""
            CREATE TABLE IF NOT EXISTS lab_account_audit(
                id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES lab_users(id), actor_id TEXT NOT NULL,
                action TEXT NOT NULL, fingerprint TEXT NOT NULL, event TEXT NOT NULL
            )
            """);
        database.Execute("""
            CREATE TABLE IF NOT EXISTS lab_sessions(
                token_hash TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES lab_users(id), expires_at INTEGER NOT NULL
            )
            """);
        foreach (var user in LabReviewCredentials.DefaultUsers)
        {
            database.Execute("""
                INSERT INTO lab_users(id, name, login, active, administrator, version)
                VALUES (?, ?, ?, 1, ?, 0) ON CONFLICT(id) DO NOTHING
                """, user.Id, user.Name, user.Id, user.IsAdministrator ? "1" : "0");
        }
    }
}
