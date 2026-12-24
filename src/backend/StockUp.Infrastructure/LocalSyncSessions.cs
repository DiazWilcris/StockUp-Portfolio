using System.Security.Cryptography;

namespace StockUp.Infrastructure;

public sealed partial class LocalSyncLedger
{
    public LabSignInResponse SignIn(LabSignInRequest request, ReviewIdentity? fixture)
    {
        var identifier = request.Login?.Trim();
        var credential = request.Credential ?? "";
        if (string.IsNullOrWhiteSpace(identifier) || (fixture is null && !IsIssuedCredential(credential)))
            throw new LabSessionClosedException("El identificador o la credencial no son válidos.");

        using var database = OpenForPermissions();
        return database.Transaction(() =>
        {
            var id = fixture?.Id ?? database.Query("SELECT id FROM lab_users WHERE credential_hash = ?", Hash(credential))
                .SingleOrDefault()?[0];
            var account = id is null ? null : FindAccount(database, id);
            if (account is null || !string.Equals(identifier, account.Profile.Login, StringComparison.OrdinalIgnoreCase))
                throw new LabSessionClosedException("El identificador o la credencial no son válidos.");
            if (!account.Profile.Active)
                throw new LabSessionClosedException("Esta cuenta está desactivada.");

            var token = RandomNumberGenerator.GetHexString(64);
            var now = DateTimeOffset.UtcNow;
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(now.AddHours(8).ToUnixTimeSeconds());
            database.Execute("DELETE FROM lab_sessions WHERE expires_at <= ?", Number(now.ToUnixTimeSeconds()));
            database.Execute("INSERT INTO lab_sessions(token_hash, user_id, expires_at) VALUES (?, ?, ?)",
                Hash(token), account.Id, Number(expiresAt.ToUnixTimeSeconds()));
            return new LabSignInResponse(token, ToReviewIdentity(database, account), expiresAt);
        });
    }

    public ReviewIdentity? AuthenticateSession(string? token)
    {
        if (!HasTokenFormat(token))
            return null;
        using var database = OpenForPermissions();
        var hash = Hash(token!);
        var id = SessionUser(database, hash);
        var account = id is null ? null : FindAccount(database, id);
        return account is { Profile.Active: true } ? ToReviewIdentity(database, account) with { SessionHash = hash } : null;
    }

    public void SignOut(string? token)
    {
        if (!HasTokenFormat(token))
            return;
        using var database = OpenForPermissions();
        database.Execute("DELETE FROM lab_sessions WHERE token_hash = ?", Hash(token!));
    }

    private static void RequireCurrentSession(PlatformDatabase database, ReviewIdentity actor)
    {
        if (actor.SessionHash is { } hash && SessionUser(database, hash) != actor.Id)
            throw new LabSessionClosedException("La sesión terminó. Vuelve a iniciar sesión.");
    }

    private static string? SessionUser(PlatformDatabase database, string hash) =>
        database.Query("SELECT user_id FROM lab_sessions WHERE token_hash = ? AND expires_at > ?",
            hash, Number(DateTimeOffset.UtcNow.ToUnixTimeSeconds())).SingleOrDefault()?[0];

    private static bool HasTokenFormat(string? token) => token is { Length: 64 } && token.All(char.IsAsciiHexDigit);
}
