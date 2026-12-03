// Copyright (c) 2026 iwaitu
// SPDX-License-Identifier: MPL-2.0

using System.Text.RegularExpressions;

namespace CodexFlow.Gateway;

internal sealed partial record SingleTaskRecovery(string TaskId, bool Recheck, string Guidance)
{
    [GeneratedRegex(@"(?<![A-Za-z0-9_])T[0-9]+(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskLabel();

    [GeneratedRegex(@"^(?:请\s*)?(?:帮我\s*)?(?:在开发模式(?:下)?\s*)?(?:实际\s*)?(?:(?:仅|只)(?:对)?\s*)?(?<action>重试|重新验收|复验)\s*(?:本会话(?:中)?\s*)?(?:失败的?\s*)?(?:任务\s*)?", RegexOptions.CultureInvariant)]
    private static partial Regex Verb();

    [GeneratedRegex(@"^(?:请)?(?:不要|不用|不必|暂不|别|先别|先不要|不)(?:再)?(?:启动|执行|派发|推进|重试|运行|处理)\s*(?:任务\s*)?T[0-9]+(?:\s*[/、和及与]\s*T[0-9]+)*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExcludedSuccessors();

    [GeneratedRegex(@"(?:(?:不要|暂不|别|不用|不必|取消|不)(?:再)?(?:执行|启动|重试|复验|重新验收)|先别|先不要)")]
    private static partial Regex StopAction();

    private static bool MentionsRecovery(string text) =>
        text.Contains("重试") || text.Contains("重新验收") || text.Contains("复验");

    internal static bool IsReadOnlyDiscussion(string? text) => text is not null && MentionsRecovery(text) &&
        (text.IndexOfAny(['?', '？', '吗']) >= 0 || text.Contains("是否") || text.Contains("如果") ||
         text.Contains("假如") || text.Contains("怎么") || text.Contains("为什么") || text.Contains("能否") ||
         text.Contains("解释") || text.Contains("说明一下") || text.Contains("如何"));

    // A non-imperative question goes to the normal tool-free conversation. Ambiguous imperatives are consumed locally.
    internal static bool TryParse(string content, out SingleTaskRecovery? command)
    {
        command = null;
        var text = content.Trim();
        if (!MentionsRecovery(text) || IsReadOnlyDiscussion(text)) return false;
        var verb = Verb().Match(text);
        if (!verb.Success) return TaskLabel().IsMatch(text) && StopAction().IsMatch(text);
        var rest = text[verb.Length..];
        var target = TaskLabel().Match(rest);
        if (!target.Success || target.Index != 0) return true;
        var suffix = rest[target.Length..].Trim();
        var recheck = verb.Groups["action"].Value != "重试";
        if (suffix.StartsWith('（') || suffix.StartsWith('('))
        {
            var end = suffix.IndexOf(suffix[0] == '（' ? '）' : ')');
            if (end < 0 || TaskLabel().IsMatch(suffix[..end])) return true;
            suffix = suffix[(end + 1)..].Trim();
        }
        if (recheck && suffix.StartsWith("的候选提交", StringComparison.Ordinal)) suffix = suffix[5..].Trim();
        const string delimiters = "，,。.!！：:；;\r\n";
        if (suffix.Length > 0 && !delimiters.Contains(suffix[0])) return true;
        var guidance = suffix.Trim(delimiters.ToCharArray()).Trim();
        foreach (var clause in guidance.Split(delimiters.ToCharArray(), StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var labels = TaskLabel().Matches(clause);
            if (ExcludedSuccessors().IsMatch(clause) && labels.All(m => !m.Value.Equals(target.Value, StringComparison.OrdinalIgnoreCase))) continue;
            if (StopAction().IsMatch(clause) || labels.Any(m => !m.Value.Equals(target.Value, StringComparison.OrdinalIgnoreCase))) return true;
        }
        command = new(target.Value.ToUpperInvariant(), recheck, guidance);
        return true;
    }
}
