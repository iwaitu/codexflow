// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Application.Jobs;
using CodexFlow.Domain.Jobs;
using CodexFlow.Services.Background;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CodexFlow.Core.Tests.Workers;

public class JobViewExcerptTests
{
    [Theory]
    [InlineData("ExploreWorker", "## 核查结果\n目录中共有 3 个文件。")]
    [InlineData("PlanWorker", "先清点，再复核。")]
    [InlineData("ForgeWorker", "已修复日期校验。")]
    [InlineData("VerifyWorker", "全部检查通过。")]
    public async Task ProjectsTheWorkerConclusionInBothViews(string kind, string expected)
    {
        var result = new JObject
        {
            ["result"] = kind == "VerifyWorker" ? """{"evidence":["internal verifier data"]}""" : expected,
            ["summary"] = "Worker completed with 3 tools.",
            ["verificationSummary"] = kind == "VerifyWorker" ? expected : null
        };
        var snapshot = Snapshot(kind, """{"description":"临时目录核查","prompt":"internal instructions"}""", result.ToString());
        var service = Service(snapshot);
        var listView = Assert.Single(await service.GetSessionJobsAsync("session"));
        var byId = await service.GetViewAsync("job");
        Assert.NotNull(byId);
        Assert.Equal("临时目录核查", listView.DisplayTitle);
        Assert.Equal(expected, listView.ResultExcerpt);
        Assert.Equal(listView.DisplayTitle, byId.DisplayTitle);
        Assert.Equal(listView.ResultExcerpt, byId.ResultExcerpt);
    }

    [Fact]
    public async Task BoundsAndRedactsExcerptsAndNeverFallsBackToThePromptOrWholeReport()
    {
        var result = new JObject { ["result"] = "token=abcde123456 " + new string('x', 1600) };
        var title = new JObject { ["title"] = new string('n', 160), ["description"] = "extra" };
        var service = Service(Snapshot("ExploreWorker", title.ToString(), result.ToString()));
        var view = Assert.Single(await service.GetSessionJobsAsync("session"));
        Assert.Equal(96, view.DisplayTitle!.Length);
        Assert.Equal(1500, view.ResultExcerpt!.Length);
        Assert.DoesNotContain("abcde123456", view.ResultExcerpt);
        Assert.EndsWith("…", view.ResultExcerpt);

        service = Service(Snapshot("ForgeWorker", """{"prompt":"sensitive input"}""", """{"result":"{\"private\":\"private data\"}"}"""));
        view = Assert.Single(await service.GetSessionJobsAsync("session"));
        Assert.Null(view.DisplayTitle);
        Assert.Null(view.ResultExcerpt);

        service = Service(Snapshot("ExploreWorker", "{}", """{"result":{"internal":"structured data"}}"""));
        view = Assert.Single(await service.GetSessionJobsAsync("session"));
        Assert.Null(view.ResultExcerpt);
    }

    [Theory]
    [InlineData(BackgroundJobStatus.Queued, "TASK_STATE_SUBMITTED")]
    [InlineData(BackgroundJobStatus.Running, "TASK_STATE_WORKING")]
    [InlineData(BackgroundJobStatus.WaitingUser, "TASK_STATE_INPUT_REQUIRED")]
    [InlineData(BackgroundJobStatus.Completed, "TASK_STATE_COMPLETED")]
    [InlineData(BackgroundJobStatus.Failed, "TASK_STATE_FAILED")]
    [InlineData(BackgroundJobStatus.Cancelled, "TASK_STATE_CANCELED")]
    [InlineData(BackgroundJobStatus.FailedRecoveryNeeded, "TASK_STATE_FAILED")]
    public async Task WorkerA2aIdentityAndBudgetAreRecoveredFromTheStoredAttempt(BackgroundJobStatus status, string state)
    {
        var row = Snapshot("ExploreWorker", """{"failureHistory":[{"requestId":"one"}]}""",
            """{"result":"old result","recoveryNeeded":true}""") with
        {
            Attempt = 4, StatusCode = status, ShortSummary = "prior attempt summary"
        };
        var views = Service(row);
        var list = Assert.Single(await views.GetSessionJobsAsync("session"));
        var detail = await views.GetViewAsync("job");
        foreach (var view in new[] { list, detail! })
        {
            Assert.Equal(4, view.Attempt);
            Assert.Equal(1, view.ManualRetryCount);
            Assert.Equal(3, view.MaxManualRetries);
            var task = view.A2aTask!;
            Assert.Equal("job:attempt:4", task.Id);
            Assert.Equal("session", task.ContextId);
            Assert.Equal("job:attempt:3", Assert.Single(task.ReferenceTaskIds));
            Assert.Equal(state, task.Status.State);
            if (status is BackgroundJobStatus.Queued or BackgroundJobStatus.Running)
            {
                Assert.False(view.RecoveryNeeded);
                Assert.DoesNotContain("prior attempt", view.Summary);
                Assert.Empty(task.Artifacts);
                Assert.DoesNotContain("old result", Assert.Single(task.Status.Message!.Parts).Text);
            }
        }
    }

    private static JobViewSnapshot Snapshot(string type, string payload, string result) => new(
        "job", "session", "task", type, null, 0, BackgroundJobStatus.Completed, DateTime.UtcNow,
        payload, result, null, null, null, null, null, 1);

    private static JobViewService Service(JobViewSnapshot snapshot)
    {
        var store = new Mock<IJobReadStore>();
        store.Setup(s => s.FindViewAsync("job", default)).ReturnsAsync(snapshot);
        store.Setup(s => s.ReadSessionViewsAsync("session", default)).ReturnsAsync([snapshot]);
        var hot = new Mock<IJobHotView>();
        hot.Setup(s => s.GetAsync("job")).ReturnsAsync(new Dictionary<string, string> { ["Status"] = "Completed" });
        return new JobViewService(store.Object, hot.Object, Mock.Of<IServiceProvider>());
    }
}
