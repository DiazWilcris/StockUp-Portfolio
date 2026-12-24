namespace StockUp.Contracts;

public sealed record LabSignInRequest(string Login, string Credential);
public sealed record LabSignInResponse(string AccessToken, ReviewIdentity Identity, DateTimeOffset ExpiresAt);

public sealed class LabSessionClosedException(string message) : Exception(message);
public sealed class ReviewRejectedException(string message) : Exception(message);
