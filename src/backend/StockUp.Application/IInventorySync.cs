using StockUp.Contracts;

namespace StockUp.Application;

// Operations exposed by the synchronization use cases. Persistence owns their transaction boundaries.
public interface IInventorySync
{
    SyncResult Receive(SyncOperation operation, ReviewIdentity? actor = null);
    OnlineExitResponse RegisterOnlineExit(SyncOperation operation, ReviewIdentity actor);
    StockReconciliation ReadConfirmedStock(StockPendingReference[] pending);

    PublishedProduct[] ReadPublishedCatalog();
    CatalogRegistrationResult RegisterProduct(CatalogRegistration registration, ReviewIdentity actor);
    CatalogEditResult EditPublishedProduct(CatalogEdit edit, ReviewIdentity actor);
    CatalogReviewCase[] ReadCatalogReviews();
    CatalogReviewCase ResolveCatalogReview(long caseId, CatalogReviewCommand command, ReviewIdentity actor);

    LabSignInResponse SignIn(LabSignInRequest request, ReviewIdentity? fixture);
    ReviewIdentity? AuthenticateSession(string? token);
    void SignOut(string? token);
    ReviewIdentity ReadEffectiveIdentity(ReviewIdentity actor);
    LabUsersInbox ReadUsers(ReviewIdentity actor);
    LabUserPermissions ChangeAccount(string? userId, LabAccountCommand command, LabAccountAction action, ReviewIdentity actor);
    LabUserPermissions ChangePermissions(string userId, ChangePermissionsCommand command, ReviewIdentity actor);
    PermissionAuditEvent[] ReadPermissionAudit(ReviewIdentity actor);
    LabAccountAuditEvent[] ReadAccountAudit(ReviewIdentity actor);

    ReconciliationCase[] ReadReconciliationCases();
    AdjustmentRegisterItem[] ReadAdjustmentRegister();
    ReconciliationCase RecordReview(Guid operationId, ReviewCommand command, ReviewIdentity actor);
    ReconciliationCase DecideAdjustment(Guid operationId, AdjustmentDecision command, ReviewAction action, ReviewIdentity actor);
}

public sealed class ReviewPermissionException(string message) : Exception(message);
