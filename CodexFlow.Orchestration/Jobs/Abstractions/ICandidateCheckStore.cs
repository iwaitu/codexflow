using CodexFlow.Domain.Jobs;

namespace CodexFlow.Application.Jobs;

public interface ICandidateCheckStore
{
    Task<bool> CompareExchangeAsync(BackgroundJob expected, string resultJson, CancellationToken ct);
    Task<IReadOnlyList<string>> ReadWorkingIdsAsync(CancellationToken ct);
}
