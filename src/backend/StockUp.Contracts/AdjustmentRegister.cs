using System.Text.Json.Serialization;

namespace StockUp.Contracts;

public enum AdjustmentStatus { Pending, Approved, Rejected, Cancelled }

public sealed record AdjustmentRegisterItem(Guid OperationId, string Sku, int CaseVersion, ReviewEvent[] History)
{
    [JsonIgnore]
    public ReviewEvent Request => History[0];

    [JsonIgnore]
    public AdjustmentStatus Status => History[^1].Action switch
    {
        ReviewAction.ApproveAdjustment => AdjustmentStatus.Approved,
        ReviewAction.RejectAdjustment => AdjustmentStatus.Rejected,
        ReviewAction.CancelAdjustment => AdjustmentStatus.Cancelled,
        _ => AdjustmentStatus.Pending
    };

    public static IEnumerable<AdjustmentRegisterItem> FromHistory(Guid operationId, string sku, ReviewEvent[] history)
    {
        var decisions = history.Where(entry => entry.AdjustmentRequestId.HasValue)
            .ToDictionary(entry => entry.AdjustmentRequestId!.Value);
        foreach (var request in history.Where(entry => entry.Action == ReviewAction.RequestAdjustment))
        {
            var decision = decisions.GetValueOrDefault(request.Id);
            var endVersion = decision?.Version ?? int.MaxValue;
            var notes = history.Where(entry => entry.Action == ReviewAction.KeepOpen &&
                entry.Version > request.Version && entry.Version < endVersion);
            var timeline = notes.Prepend(request);
            if (decision is not null)
                timeline = timeline.Append(decision);
            yield return new AdjustmentRegisterItem(operationId, sku, history.Length, timeline.ToArray());
        }
    }
}

public sealed record AdjustmentRegisterInbox(ReviewIdentity Identity, AdjustmentRegisterItem[] Items);
public sealed record AdjustmentRegisterSnapshot(DateTimeOffset RetrievedAt, ReviewIdentity Identity, AdjustmentRegisterItem[] Items);
