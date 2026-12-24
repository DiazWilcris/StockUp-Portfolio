namespace StockUp.Contracts;

public enum CatalogReviewAction { KeepOpen, KeepServer, ApplyProposed }

public sealed record CatalogReviewCommand(Guid OperationId, int ExpectedEvents, long? ExpectedRevision,
    CatalogReviewAction Action, string Reason);

public sealed record CatalogReviewEvent(CatalogReviewCommand Command, string ActorId, string ActorName,
    DateTimeOffset RecordedAt, Product? ServerBefore);

public sealed record CatalogReviewCase(long Id, Guid ProposalId, Guid? EditedRegistrationId, string AuthorId,
    Product Proposed, bool HasOpening, string Reason, Guid? ServerRegistrationId, Product? ServerProduct,
    long? ServerRevision, CatalogReviewEvent[] Events)
{
    public bool Closed => Events.LastOrDefault()?.Command.Action is CatalogReviewAction.KeepServer or CatalogReviewAction.ApplyProposed;
    public bool CanUseProposed => EditedRegistrationId is not null && EditedRegistrationId == ServerRegistrationId &&
        ServerProduct is { } current && Proposed.Sku == current.Sku && Proposed.Unit == current.Unit;
}
