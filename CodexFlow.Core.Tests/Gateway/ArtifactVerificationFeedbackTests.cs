// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Application.Jobs;
using CodexFlow.Contracts;
using CodexFlow.Domain.Chat;
using CodexFlow.Domain.Jobs;
using CodexFlow.Orchestration.Jobs;
using CodexFlow.Services.ArtifactAudit;
using CodexFlow.Services.Background;
using CodexFlow.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class ArtifactVerificationFeedbackTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task RecordsOwnedReceiptAndHistoryOnceWithoutChangingExecutionStatus(bool useEf, bool ownerMatches)
    {
        var dir = Directory.CreateTempSubdirectory("codexflow-verification-feedback-");
        var dbPath = Path.Combine(dir.FullName, "state.db");
        await using var services = new ServiceCollection().AddLogging().AddTestSqliteStorage(dbPath).BuildServiceProvider();
        try
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
            await db.Database.MigrateAsync();
            var session = new IvilsonSession { UserId = "owner", Name = "plan" };
            var conversation = new IvilsonConversation
            {
                SessionId = session.Id,
                UserId = session.UserId,
                Model = "test",
                Name = "main",
                ThreadType = ConversationThreadType.Master
            };
            var job = new BackgroundJob
            {
                SessionId = session.Id,
                TaskId = "T6",
                JobType = "ForgeWorker",
                Attempt = 1,
                Status = BackgroundJobStatus.Completed,
                ResultPayloadJson = """{"success":true}"""
            };
            db.Sessions.Add(session);
            db.Conversations.Add(conversation);
            db.BackgroundJobs.Add(job);
            await db.SaveChangesAsync();

            var receipt = DependencyFailure(job);
            var record = ArtifactVerificationRecord.Create(receipt);
            var payload = ArtifactVerificationRecord.Attach(job.ResultPayloadJson, record.Serialize());
            var entry = new OutboxEvent
            {
                SessionId = session.Id,
                JobId = job.JobId,
                TaskId = job.TaskId,
                EventType = ArtifactVerificationRecord.EventType,
                Payload = record.Serialize()
            };
            var notice = new IvilsonChatMessage
            {
                ConversationId = conversation.Id,
                AiContent = record.Summary,
                MessageType = "notification"
            };
            IWorkerJobStore store = useEf ? new EfWorkerJobStore(db) : scope.ServiceProvider.GetRequiredService<IWorkerJobStore>();
            var result = await store.TryRecordArtifactVerificationAsync(
                job, payload, entry, notice, ownerMatches ? "owner" : "other", CancellationToken.None);
            Assert.True(result.Saved);
            Assert.Equal(ownerMatches, result.NotificationSaved);

            var stale = await store.TryRecordArtifactVerificationAsync(
                job, payload, entry, notice, "owner", CancellationToken.None);
            Assert.False(stale.Saved);
            var saved = await db.BackgroundJobs.AsNoTracking().SingleAsync();
            Assert.Equal(BackgroundJobStatus.Completed, saved.Status);
            Assert.Equal("SecurityGateNotPassed", ArtifactVerificationRecord.Read(saved.ResultPayloadJson)?.Receipt.FailureCode);
            Assert.Equal(entry.EventId, (await db.OutboxEvents.AsNoTracking().SingleAsync()).EventId);
            Assert.Equal(ownerMatches ? 1 : 0, await db.ChatMessages.CountAsync());

            var oldRecord = Assert.IsType<ArtifactVerificationRecord>(ArtifactVerificationRecord.Read(saved.ResultPayloadJson));
            Assert.Null(oldRecord.RemediationDeferredReason);
            var deferred = oldRecord with { RemediationDeferredReason = "ApprovalMissing" };
            var deferredPayload = ArtifactVerificationRecord.Attach(saved.ResultPayloadJson!, deferred.Serialize());
            var deferralEvent = new OutboxEvent
            {
                SessionId = session.Id, JobId = job.JobId, TaskId = job.TaskId,
                EventType = ArtifactVerificationRecord.RemediationDeferredEventType, Payload = deferred.Serialize()
            };
            var deferralNotice = new IvilsonChatMessage
            {
                ConversationId = conversation.Id,
                AiContent = ArtifactVerificationRecord.DescribeRemediationDeferral("ApprovalMissing"),
                MessageType = "notification"
            };
            var written = await store.TryRecordArtifactVerificationAsync(
                saved, deferredPayload, deferralEvent, deferralNotice, ownerMatches ? "owner" : "other", CancellationToken.None);
            Assert.True(written.Saved);
            Assert.Equal(ownerMatches, written.NotificationSaved);
            Assert.False((await store.TryRecordArtifactVerificationAsync(
                saved, deferredPayload, deferralEvent, deferralNotice, "owner", CancellationToken.None)).Saved);
            var afterDeferral = await db.BackgroundJobs.AsNoTracking().SingleAsync();
            Assert.Equal(BackgroundJobStatus.Completed, afterDeferral.Status);
            var savedDeferral = Assert.IsType<ArtifactVerificationRecord>(ArtifactVerificationRecord.Read(afterDeferral.ResultPayloadJson));
            Assert.Equal(deferred.Fingerprint, savedDeferral.Fingerprint);
            Assert.Equal("ApprovalMissing", savedDeferral.RemediationDeferredReason);
            Assert.Equal(2, await db.OutboxEvents.CountAsync());
            Assert.Equal(ownerMatches ? 2 : 0, await db.ChatMessages.CountAsync());
        }
        finally
        {
            await using (var scope = services.CreateAsyncScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<JobDbContext>();
                SqliteConnection.ClearPool((SqliteConnection)context.Database.GetDbConnection());
            }
            await using (var connection = services.GetRequiredService<SqliteConnectionFactory>().Open())
                SqliteConnection.ClearPool(connection);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void RepeatedAdvisoryKeepsFingerprintAndChangedOutcomeGetsAnother()
    {
        var job = new BackgroundJob { SessionId = "owner-session", TaskId = "T6" };
        var receipt = DependencyFailure(job);
        var original = ArtifactVerificationRecord.Create(receipt);
        var retry = ArtifactVerificationRecord.Create(receipt with { CompletedAtUtc = receipt.CompletedAtUtc.AddMinutes(5) });
        var changed = ArtifactVerificationRecord.Create(receipt with { FailureCode = "ArtifactBuildFailed", Audit = new() });
        Assert.Equal(original.Fingerprint, retry.Fingerprint);
        Assert.NotEqual(original.Fingerprint, changed.Fingerprint);
        Assert.Contains("draft-js", original.Summary);
        Assert.Contains("更换组件", original.Summary);
        Assert.Equal("Failed", original.ToDto().Status);
    }

    private static ForgeArtifactVerificationReceipt DependencyFailure(BackgroundJob job)
    {
        var manifest = new ForgeArtifactManifest { JobId = job.JobId, SessionId = job.SessionId!, TaskId = job.TaskId! };
        return new ForgeArtifactVerificationReceipt
        {
            Manifest = manifest,
            ManifestHash = ArtifactQualityGate.ComputeManifestHash(manifest),
            IdentityVerified = true,
            BuildPassed = true,
            TestsPassed = true,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            FailureCode = "SecurityGateNotPassed",
            Audit = new ArtifactAuditResult
            {
                State = ArtifactAuditState.Fail,
                ReasonCode = ArtifactAuditReasons.VulnerableHigh,
                Remediation = [new ArtifactDependencyRemediation { Package = "draft-js", Action = "NoKnownFix" }]
            }
        };
    }
}
