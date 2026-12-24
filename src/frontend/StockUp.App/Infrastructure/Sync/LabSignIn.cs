namespace StockUp.App.Inventory;

internal interface ILabSessionStorage
{
    Task<LabSignInResponse?> ReadAsync();
    Task SaveAsync(LabSignInResponse authentication);
    void Remove();
}

internal sealed class LabSessionStorageException(string message, Exception cause) : Exception(message, cause);
