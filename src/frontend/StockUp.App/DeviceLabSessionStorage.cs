using System.Text.Json;
using StockUp.App.Inventory;

namespace StockUp.App;

internal sealed class DeviceLabSessionStorage(Guid id) : ILabSessionStorage
{
    private readonly string _key = $"stockup-lab-session-{id:N}";

    public async Task<LabSignInResponse?> ReadAsync()
    {
        try
        {
            var saved = await SecureStorage.Default.GetAsync(_key);
            return saved is null ? null : JsonSerializer.Deserialize<LabSignInResponse>(saved);
        }
        catch (JsonException)
        {
            Remove();
            return null;
        }
        catch (Exception error)
        {
            throw new LabSessionStorageException("No se pudo abrir la sesión guardada en este dispositivo.", error);
        }
    }

    public async Task SaveAsync(LabSignInResponse authentication)
    {
        try
        {
            await SecureStorage.Default.SetAsync(_key, JsonSerializer.Serialize(authentication));
        }
        catch (Exception error)
        {
            throw new LabSessionStorageException("No se pudo guardar la sesión en este dispositivo.", error);
        }
    }

    public void Remove()
    {
        try
        {
            SecureStorage.Default.Remove(_key);
        }
        catch (Exception error)
        {
            throw new LabSessionStorageException("No se pudo borrar la sesión guardada en este dispositivo.", error);
        }
    }
}
