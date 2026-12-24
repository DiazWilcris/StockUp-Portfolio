using System.Security.Cryptography;
using System.Text.Json;

namespace StockUp.Infrastructure;

public sealed record LabReviewCredentials(string Reviewer, string Approver, string Observer, string? Administrator = null)
{
    public static IReadOnlyList<ReviewIdentity> DefaultUsers { get; } = Array.AsReadOnly(new[]
    {
        new ReviewIdentity("administrador-lab", "Administrador de prueba", true, true, true, true, InventoryRole.Administrador, true),
        new ReviewIdentity("revisor-lab", "Revisor autorizado de prueba", true, true, true, Role: InventoryRole.Operador, CanRecordMovements: true),
        new ReviewIdentity("aprobador-lab", "Aprobador autorizado de prueba", false, true, Role: InventoryRole.Encargado, CanRecordMovements: true),
        new ReviewIdentity("consulta-lab", "Usuario de consulta de prueba", false, false)
    });

    public static LabReviewCredentials Load(string directory)
    {
        var path = Path.Combine(directory, "identidades.json");
        var existing = File.Exists(path) ? JsonSerializer.Deserialize<LabReviewCredentials>(File.ReadAllText(path)) ??
            throw new InvalidDataException("No se encontraron las identidades ficticias.") : null;
        if (existing?.Administrator is not null)
            return existing;

        var credentials = (existing ?? new LabReviewCredentials(RandomNumberGenerator.GetHexString(64),
            RandomNumberGenerator.GetHexString(64), RandomNumberGenerator.GetHexString(64))) with
        {
            Administrator = RandomNumberGenerator.GetHexString(64)
        };
        var staging = path + ".tmp";
        File.WriteAllText(staging, JsonSerializer.Serialize(credentials));
        File.Move(staging, path, overwrite: existing is not null);
        return credentials;
    }

    public ReviewIdentity? Authenticate(string token)
    {
        var id = token == Administrator ? "administrador-lab" : token == Reviewer ? "revisor-lab" :
            token == Approver ? "aprobador-lab" : token == Observer ? "consulta-lab" : null;
        return DefaultUsers.FirstOrDefault(user => user.Id == id);
    }
}
