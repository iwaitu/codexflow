using CodexFlow.Gateway;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public class PlanApprovalIntentTests
{
    [Theory]
    [InlineData("请在此工作区仅创建正式计划并请求桌面批准，保持只读。计划只有一个可执行的代码修改任务 T1：根目录创建 panel.txt，内容仅为一行 Panel OK；写入范围仅 panel.txt。在隔离工作树写入并核对后提交。")]
    [InlineData("生成开发计划并申请用户批准，计划中包括修改文件。")]
    [InlineData("制定正式开发计划，提交人工审批。")]
    public void RequestForApprovalStaysInPlanning(string content)
    {
        var intent = GatewayIntentClassifier.Classify(content);
        Assert.Equal(GatewayIntentKind.PlanOnly, intent.Kind);
        Assert.False(intent.AuthorizesApproval);
        Assert.False(intent.StartsExecution);
        Assert.False(intent.ElevatesToExecutionStage);
    }

    [Theory]
    [InlineData("查询桌面批准的记录？")]
    [InlineData("文档示例：“创建正式计划并请求桌面批准”")]
    public void DescribingApprovalDoesNotRequestAPlanOrAuthorizeExecution(string content)
    {
        var intent = GatewayIntentClassifier.Classify(content);
        Assert.NotEqual(GatewayIntentKind.PlanOnly, intent.Kind);
        Assert.False(intent.AuthorizesApproval);
        Assert.False(intent.StartsExecution);
    }

    [Fact]
    public void ASeparateExplicitApprovalStillAuthorizesExecution()
    {
        var intent = GatewayIntentClassifier.Classify("批准当前计划并开始执行。");
        Assert.True(intent.AuthorizesApproval);
        Assert.True(intent.StartsExecution);
    }
}
