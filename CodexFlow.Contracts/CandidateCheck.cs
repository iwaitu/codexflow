namespace CodexFlow.Contracts;

public sealed record CandidateCheckRequest(string SessionId, string JobId, int ExpectedAttempt, string ExpectedCommit)
{
    // A retry is explicit and may replace only the terminal operation the caller actually saw.
    public string? ExpectedOperationId { get; init; }
}

public sealed record CandidateCheckStage(string Name, int? ExitCode, bool Passed, string OutputSha256);

public sealed record CandidateCheckReceipt(
    string OperationId, int Attempt, string Commit, string Status, string Stage,
    CandidateCheckStage[] Stages, int? TestCount, string? Reason, DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, string? ImageId = null);
