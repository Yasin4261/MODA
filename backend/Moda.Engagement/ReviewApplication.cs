namespace Moda.Engagement;

record ReviewInput(int Rating, string? Comment, long? Version = null);
record ReviewDecision(string Decision, long Version, string ActorId);
record ReviewView(Guid Id, Guid ProductId, int Rating, string Comment, string Status, long Version, DateTimeOffset CreatedAt);
record PublicReview(Guid Id, int Rating, string Comment, DateTimeOffset CreatedAt);
record ReviewPage<T>(T[] Items, Guid? NextCursor);
record ReviewSummary(long Count, decimal Average, PublicReview[] Items, Guid? NextCursor);
enum ReviewWriteResult { Missing, Conflict, Saved }
record ReviewWrite(ReviewWriteResult Result, ReviewView? Review = null);

interface IReviewStore
{
    Task<ReviewView?> ByOrderItem(string customer, Guid item, CancellationToken ct);
    Task<ReviewWrite> Create(string customer, Guid item, Guid product, ReviewInput input, CancellationToken ct);
    Task<ReviewWrite> Edit(string customer, Guid id, ReviewInput input, CancellationToken ct);
    Task<bool> Delete(string customer, Guid id, CancellationToken ct);
    Task<ReviewSummary> Public(Guid product, Guid? cursor, CancellationToken ct);
    Task<ReviewPage<ReviewView>> Pending(Guid? cursor, CancellationToken ct);
    Task<ReviewWrite> Decide(Guid id, ReviewDecision decision, CancellationToken ct);
}

sealed class ReviewApplication(IReviewStore store)
{
    public static ReviewInput? Normalize(ReviewInput input)
    {
        var comment = input.Comment?.Trim();
        if (input.Rating is < 1 or > 5 || string.IsNullOrEmpty(comment) || comment.Length > 1000 ||
            comment.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return null;
        return input with { Comment = comment };
    }

    public Task<ReviewView?> ByOrderItem(string customer, Guid item, CancellationToken ct) => store.ByOrderItem(customer, item, ct);
    public Task<ReviewWrite> Create(string customer, Guid item, Guid product, ReviewInput input, CancellationToken ct) =>
        store.Create(customer, item, product, input, ct);
    public Task<ReviewWrite> Edit(string customer, Guid id, ReviewInput input, CancellationToken ct) => store.Edit(customer, id, input, ct);
    public Task<bool> Delete(string customer, Guid id, CancellationToken ct) => store.Delete(customer, id, ct);
    public Task<ReviewSummary> Public(Guid product, Guid? cursor, CancellationToken ct) => store.Public(product, cursor, ct);
    public Task<ReviewPage<ReviewView>> Pending(Guid? cursor, CancellationToken ct) => store.Pending(cursor, ct);
    public Task<ReviewWrite> Decide(Guid id, ReviewDecision decision, CancellationToken ct) => store.Decide(id, decision, ct);
}
