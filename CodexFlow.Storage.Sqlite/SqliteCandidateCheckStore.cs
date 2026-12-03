using CodexFlow.Application.Jobs;
using CodexFlow.Domain.Jobs;

namespace CodexFlow.Storage.Sqlite;

public sealed class SqliteCandidateCheckStore(SqliteConnectionFactory connections) : ICandidateCheckStore
{
    public async Task<bool> CompareExchangeAsync(BackgroundJob expected, string resultJson, CancellationToken ct)
    {
        using var connection = connections.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BackgroundJobs SET ResultPayloadJson=$next
            WHERE JobId=$id AND SessionId=$session AND Attempt=$attempt AND Status=$status AND ResultPayloadJson=$old
                AND PayloadJson=$payload AND TaskId IS $task AND JobType=$kind
            """;
        command.Parameters.AddWithValue("$next", resultJson);
        command.Parameters.AddWithValue("$id", expected.JobId);
        command.Parameters.AddWithValue("$session", expected.SessionId!);
        command.Parameters.AddWithValue("$attempt", expected.Attempt);
        command.Parameters.AddWithValue("$status", (int)expected.Status);
        command.Parameters.AddWithValue("$old", expected.ResultPayloadJson!);
        command.Parameters.AddWithValue("$payload", expected.PayloadJson);
        command.Parameters.AddWithValue("$task", (object?)expected.TaskId ?? DBNull.Value);
        command.Parameters.AddWithValue("$kind", expected.JobType);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<string>> ReadWorkingIdsAsync(CancellationToken ct)
    {
        using var connection = connections.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT JobId FROM BackgroundJobs
            WHERE CASE WHEN json_valid(ResultPayloadJson) THEN json_extract(ResultPayloadJson,'$.candidateCheck.status') END='working'
            """;
        using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<string>();
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        return ids;
    }
}
