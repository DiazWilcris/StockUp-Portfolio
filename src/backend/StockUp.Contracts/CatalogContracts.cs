namespace StockUp.Contracts;

public sealed record CatalogOpening(Guid Id, long Units, DateTimeOffset RecordedAt, InitialInventoryOrigin Origin);
public sealed record CatalogRegistration(Guid Id, Product Product, string Device, string ActorId, CatalogOpening? Opening);
public sealed record PublishedProduct(CatalogRegistration Registration, SyncAcknowledgement? OpeningReceipt,
    long Revision = 0, Product? Details = null);
public sealed record CatalogRegistrationResult(PublishedProduct? Product, string? ReviewReason);
public sealed record CatalogEdit(Guid Id, Guid RegistrationId, long ExpectedRevision, Product Product, string ActorId,
    bool RequiresReview = false);
public sealed record CatalogEditResult(Guid Id, long? Revision, string? ReviewReason);
public sealed record CatalogSyncState(int Pending, Dictionary<string, string> Reviews, HashSet<string> Unpublished,
    HashSet<string> Registered);
