// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Application.Jobs;
using CodexFlow.Domain.Chat;
using CodexFlow.Domain.Jobs;
using Microsoft.Data.Sqlite;

namespace CodexFlow.Storage.Sqlite;

public sealed class SqliteWorkerJobStore(SqliteConnectionFactory connections) : IWorkerJobStore
{
    public async Task<WorkerContinuationState?> FindContinuationAsync(string jobId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = connections.Open();
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SqliteJobStore.BackgroundJobColumns} FROM BackgroundJobs WHERE JobId = $job";
        Add(command, "$job", jobId);
        BackgroundJob job;
        await using (var jobReader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await jobReader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            job = SqliteJobStore.ReadJob(jobReader);
        }

        command.CommandText = """
            SELECT ResumeToken FROM JobCheckpoints WHERE JobId = $job AND ResumeToken IS NOT NULL
            ORDER BY SequenceNumber DESC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var token = reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(token))
            {
                return new WorkerContinuationState(job, token);
            }
        }

        return new WorkerContinuationState(job, null);
    }

    public async Task<IReadOnlyList<BackgroundJob>> ReadSessionJobsAsync(string sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = connections.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SqliteJobStore.BackgroundJobColumns}
            FROM BackgroundJobs WHERE SessionId = $session ORDER BY CreatedAtUtc
            """;
        Add(command, "$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var jobs = new List<BackgroundJob>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            jobs.Add(SqliteJobStore.ReadJob(reader));
        }

        return jobs;
    }

    public async Task<bool> TryUpdateWorktreePayloadAsync(
        BackgroundJob expected, string payloadJson, DateTime updatedAtUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = connections.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BackgroundJobs SET PayloadJson = $payload, UpdatedAtUtc = $now
            WHERE JobId = $job AND Status = $status AND ClaimToken IS $token AND Attempt = $attempt
                  AND PayloadJson = $expected
            """;
        Add(command, "$payload", payloadJson);
        Add(command, "$now", updatedAtUtc);
        Add(command, "$job", expected.JobId);
        Add(command, "$status", (int)expected.Status);
        Add(command, "$token", expected.ClaimToken);
        Add(command, "$attempt", expected.Attempt);
        Add(command, "$expected", expected.PayloadJson);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<bool> TryUpdateVerificationPayloadAsync(
        BackgroundJob expected, string payloadJson, string? errorMessage, DateTime updatedAtUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = connections.Open();
        return await UpdateVerificationAsync(connection, null, expected, payloadJson, errorMessage, updatedAtUtc, ct)
            .ConfigureAwait(false);
    }

    public async Task<ArtifactVerificationWriteResult> TryRecordArtifactVerificationAsync(
        BackgroundJob expected, string payloadJson, OutboxEvent entry, IvilsonChatMessage? notification,
        string userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = connections.Open();
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (!await UpdateVerificationAsync(connection, transaction, expected, payloadJson, expected.ErrorMessage, entry.OccurredAtUtc, ct)
            .ConfigureAwait(false))
            return default;

        var notificationSaved = notification is not null && await SaveNotificationAsync(
            connection, transaction, expected.SessionId, userId, notification, ct).ConfigureAwait(false);
        entry.Seq = await SqliteOutboxStore.InsertAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(true, notificationSaved);
    }

    private static async Task<bool> UpdateVerificationAsync(
        SqliteConnection connection, SqliteTransaction? transaction, BackgroundJob expected,
        string payloadJson, string? errorMessage, DateTime updatedAtUtc, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE BackgroundJobs SET ResultPayloadJson = $payload, ErrorMessage = $error, UpdatedAtUtc = $now
            WHERE JobId = $job AND SessionId IS $session AND Attempt = $attempt
                AND Status = $completed AND ResultPayloadJson IS $expected
            """;
        Add(command, "$payload", payloadJson);
        Add(command, "$error", errorMessage);
        Add(command, "$now", updatedAtUtc);
        Add(command, "$job", expected.JobId);
        Add(command, "$session", expected.SessionId);
        Add(command, "$attempt", expected.Attempt);
        Add(command, "$completed", (int)BackgroundJobStatus.Completed);
        Add(command, "$expected", expected.ResultPayloadJson);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private static async Task<bool> SaveNotificationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string? sessionId,
        string userId, IvilsonChatMessage notification, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ChatMessages (Id, ConversationId, UserContent, AiContent, Created, TokenUsed, MessageType, NotificationMeta)
            SELECT $id, Id, '', $content, $created, 0, $type, $meta FROM Conversations
            WHERE Id = $conversation AND SessionId = $session AND UserId = $user AND IsArchived = 0
                AND ThreadType IN ($chat, $master)
            """;
        Add(command, "$id", notification.Id);
        Add(command, "$content", notification.AiContent);
        Add(command, "$created", notification.Created);
        Add(command, "$type", notification.MessageType);
        Add(command, "$meta", notification.NotificationMeta);
        Add(command, "$conversation", notification.ConversationId);
        Add(command, "$session", sessionId);
        Add(command, "$user", userId);
        Add(command, "$chat", (int)ConversationThreadType.Chat);
        Add(command, "$master", (int)ConversationThreadType.Master);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
            return false;

        command.Parameters.Clear();
        command.CommandText = "UPDATE Conversations SET UpdateAt = $created WHERE Id = $conversation AND UpdateAt < $created";
        Add(command, "$created", notification.Created);
        Add(command, "$conversation", notification.ConversationId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    private static void Add(SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
