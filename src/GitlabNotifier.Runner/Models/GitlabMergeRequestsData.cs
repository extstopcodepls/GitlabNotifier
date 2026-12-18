namespace GitlabNotifier.Runner.Models;

public sealed class GitlabMergeRequestsData
{
    public DateTimeOffset ObservedAt { get; init; }

    public GitlabUser? CurrentUser { get; init; }

    public IReadOnlyDictionary<long, MergeRequestActivity> ActivityByMergeRequest { get; init; }
        = new Dictionary<long, MergeRequestActivity>();

    public IReadOnlyCollection<MergeRequestInfo> AssignedToUser { get; init; } = [];

    public IReadOnlyCollection<MergeRequestInfo> ReviewerForUser { get; init; } = [];

    public IReadOnlyCollection<ReviewRequestNoteScan> ReviewRequestNotes { get; init; } = [];
}

public sealed record MergeRequestActivity(DateTimeOffset? Since, IReadOnlyCollection<GitlabNote> Notes);

public sealed record ReviewRequestNoteScan(
    long MergeRequestId,
    GitlabUser CurrentUser,
    ReviewRequestNoteCursor? PreviousCursor,
    DateTimeOffset ObservedAt,
    long? LatestNoteId,
    IReadOnlyCollection<GitlabNote> Notes);

public sealed record ReviewRequestNoteCursor(long LastNoteId, bool IsReviewer, DateTimeOffset? PendingSince);
