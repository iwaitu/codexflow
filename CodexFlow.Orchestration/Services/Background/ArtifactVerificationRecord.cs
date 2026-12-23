// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodexFlow.Application.Jobs.Dtos;
using CodexFlow.Contracts;
using CodexFlow.Services.ArtifactAudit;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CodexFlow.Services.Background;

internal sealed record ArtifactVerificationRecord(string Fingerprint, ForgeArtifactVerificationReceipt Receipt, string Summary)
{
    internal const string PayloadKey = "artifactVerification";
    internal const string EventType = "ArtifactVerificationRecorded";
    internal const string RemediationDeferredEventType = "ArtifactRemediationDeferred";
    internal const string NoticeType = "artifact_verification";
    public string? RemediationDeferredReason { get; init; }

    internal static ArtifactVerificationRecord Create(ForgeArtifactVerificationReceipt receipt)
    {
        var remediation = receipt.Audit.Remediation.Where(item => !item.BaselineAccepted).ToArray();
        var identity = new JObject
        {
            ["manifestHash"] = receipt.ManifestHash,
            ["failure"] = receipt.FailureCode,
            ["buildPassed"] = receipt.BuildPassed,
            ["buildExitCode"] = receipt.BuildExitCode,
            ["testsPassed"] = receipt.TestsPassed,
            ["testExitCode"] = receipt.TestExitCode,
            ["testCount"] = receipt.TestCount,
            ["auditState"] = receipt.Audit.State.ToString(),
            ["auditReason"] = receipt.Audit.ReasonCode,
            ["layers"] = new JArray(receipt.Audit.Layers.Select(layer =>
                new JArray(layer.Name, layer.State.ToString(), layer.ReasonCode)).Select(Canonical).Order(StringComparer.Ordinal)),
            ["findings"] = new JArray(receipt.Audit.Findings.Select(finding => finding.Fingerprint).Distinct().Order(StringComparer.Ordinal)),
            ["remediation"] = new JArray(remediation.Select(item => new JArray(item.Ecosystem, item.Package, item.CurrentVersion,
                item.Action, new JValue(item.MinimumFixedVersion), new JValue(item.MustExceedVersion)))
                .Select(Canonical).Order(StringComparer.Ordinal))
        };
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(identity))));
        return new(fingerprint, receipt, Describe(receipt, remediation));
    }

    internal static ArtifactVerificationRecord? Read(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
            return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(PayloadKey, out var record))
                return null;
            var value = System.Text.Json.JsonSerializer.Deserialize(record, ArtifactVerificationRecordJsonContext.Default.ArtifactVerificationRecord);
            if (value?.Receipt is not { Manifest: { } manifest, IdentityVerified: true } receipt)
                return null;
            var valid = receipt.FailureCode is null
                ? ArtifactQualityGate.Passes(receipt, manifest.SessionId, manifest.JobId)
                : receipt.ManifestHash == ArtifactQualityGate.ComputeManifestHash(manifest);
            return valid ? value : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal string Serialize() => System.Text.Json.JsonSerializer.Serialize(this, ArtifactVerificationRecordJsonContext.Default.ArtifactVerificationRecord);

    internal static string Attach(string workerPayload, string recordJson)
    {
        var payload = ReadObject(workerPayload);
        payload[PayloadKey] = ReadObject(recordJson);
        return Canonical(payload);
    }

    internal BackgroundJobArtifactVerificationDto ToDto() => new()
    {
        Status = Receipt.FailureCode is null ? "Passed" : "Failed",
        FailureCode = Receipt.FailureCode,
        ReasonCode = Receipt.Audit.ReasonCode,
        Summary = RemediationDeferredReason is { } reason
            ? Summary + " " + DescribeRemediationDeferral(reason)
            : Summary,
        CompletedAtUtc = Receipt.CompletedAtUtc
    };

    internal static string DescribeRemediationDeferral(string reason) => reason switch
    {
        "ApprovalMissing" => "未自动补修。批准此计划时未授权自动应用兼容的 npm 补丁，请在主会话确认后续处理。",
        "FileScopeDenied" => "未自动补修。原计划的文件范围不允许修改根 package-lock.json，请先确认修改范围。",
        "PackageNeedsReview" => "未自动补修。该依赖建议不在单个 npm 直接依赖的兼容补丁范围内，请在主会话确认修复方案。",
        "IsolationUnavailable" => "未自动补修。当前需要 Docker 隔离、影子工作树和任务文件范围保护。",
        "PlanChanged" => "未自动补修。当前计划或批准已变化，请确认现行计划。",
        "PlanJobsChanged" => "未自动补修。原计划作业尚未全部完成或作业状态已变化，请在主会话查看。",
        "RepositoryUnavailable" => "未自动补修。原提交或仓库身份无法核验，请在主会话查看。",
        "LockfileNeedsReview" => "未自动补修。根锁文件、npm 配置或目标版本无法满足兼容补丁条件，请确认修复方案。",
        _ => "未自动补修。请在主会话确认后续处理。"
    };

    internal static bool HasSameWorkerResult(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
            return true;
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            return false;
        try
        {
            var first = ReadObject(left);
            var second = ReadObject(right);
            first.Remove(PayloadKey);
            second.Remove(PayloadKey);
            return JToken.DeepEquals(first, second);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return false;
        }
    }

    private static string Describe(ForgeArtifactVerificationReceipt receipt, IReadOnlyList<ArtifactDependencyRemediation> remediation)
    {
        if (receipt.FailureCode is null)
            return "隔离验收已通过，构建、测试和安全审计均通过。";

        if (receipt.Audit.ReasonCode is ArtifactAuditReasons.VulnerableHigh or ArtifactAuditReasons.VulnerableLow)
        {
            var packages = remediation.Select(item => item.Package)
                .Where(IsSafePackageName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(6).ToArray();
            var names = packages.Length > 0 ? $"（{string.Join("、", packages)}）" : string.Empty;
            var action = remediation.Count == 0 ? "请核对依赖路径和可用修复版本。"
                : remediation.Any(item => item.Action == "NoKnownFix")
                    ? "部分依赖没有已知修复版本，需核对依赖路径。若需更换组件或扩大修改范围，请先确认。"
                    : "可按当前批准范围核对兼容修复，再派发补修。";
            return $"作业已执行完成，依赖审计未通过{names}。{action}";
        }

        var reason = receipt.FailureCode switch
        {
            "ArtifactRestoreFailed" => "依赖恢复失败",
            "ArtifactBuildFailed" => "隔离构建失败",
            "ArtifactTestsFailed" => "隔离测试未通过",
            "ArtifactTestEvidenceMissing" or "ArtifactTestEvidenceInvalid" => "测试证据缺失或无效",
            "ArtifactAuditError" => "安全扫描执行出错",
            "ArtifactAuditCoverageIncomplete" => "安全审核覆盖不完整",
            _ when receipt.Audit.State == ArtifactAuditState.NeedsReview => "安全审计需要复核",
            _ when receipt.Audit.State == ArtifactAuditState.Error => "安全扫描执行出错",
            _ when receipt.Audit.State == ArtifactAuditState.Fail => "安全审计未通过",
            _ => "隔离验收未通过"
        };
        return $"作业已执行完成，{reason}。";
    }

    private static bool IsSafePackageName(string value) =>
        value.Length is > 0 and <= 120 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '/' or '.' or '_' or '-');

    private static JObject ReadObject(string source)
    {
        // Manifest timestamps participate in the hash, including their original offset.
        using var reader = new JsonTextReader(new StringReader(source)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    private static string Canonical(JToken value) => value.ToString(Formatting.None);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ArtifactVerificationRecord))]
internal sealed partial class ArtifactVerificationRecordJsonContext : JsonSerializerContext;
