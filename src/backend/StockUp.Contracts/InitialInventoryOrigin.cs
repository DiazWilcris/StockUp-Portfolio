namespace StockUp.Contracts;

public sealed record InitialInventoryOrigin(string BatchId, string FileName, string UserName, long Line);
