// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Text.RegularExpressions;

namespace CodexFlow.Domain.Chat
{
    public partial class IvilsonChatMessage
    {
        public IvilsonChatMessage()
        {
            Created = DateTime.UtcNow;
            Id = Ulid.NewUlid().ToString();
        }
        public string Id { get; set; }
        public string? SystemPrompt { get; set; }
        public string ConversationId { get; set; } = string.Empty;
        public string? UserContent { get; set; }
        public string? AiContent { get; set; }
        public string? ThinkingContent { get; set; } // ✅ 思维链内容（结构化存储）
        public string? ReplyId { get; set; }
        public DateTime Created { get; set; }
        public int TokenUsed { get; set; }
        public string? ToolCallResult { get; set; }

        /// <summary>消息类型：null=旧格式或普通对话，"chat"=明确的用户对话，其余类型为通知。</summary>
        public string? MessageType { get; set; }

        public const string UserChatType = "chat";

        public bool IsNotification() => !string.IsNullOrWhiteSpace(MessageType) && MessageType != UserChatType;

        // Older gateways saved the worker boundary in the user half of a chat row.
        // Only the complete generated line qualifies. User turns can quote the same text.
        [GeneratedRegex(@"\A\[系统\] 任务 [^\s]* (?:执行完成|执行失败|多次失败)\z")]
        private static partial Regex LegacyTaskBoundary();

        public static bool MatchesLegacyTaskBoundary(string? text)
            => text is not null && LegacyTaskBoundary().IsMatch(text);

        public string? GetTaskBoundary()
        {
            if (!string.IsNullOrEmpty(MessageType)) return null;
            if (string.IsNullOrEmpty(UserContent))
                return SystemPrompt?.StartsWith("[系统] 任务 ", StringComparison.Ordinal) == true ? SystemPrompt : null;

            return string.IsNullOrEmpty(ReplyId) && string.IsNullOrEmpty(SystemPrompt) &&
                string.IsNullOrEmpty(ThinkingContent) && TokenUsed == 0 && MatchesLegacyTaskBoundary(UserContent)
                ? UserContent : null;
        }

        /// <summary>通知元数据 JSON（event_type, suppression, job_id 等）</summary>
        public string? NotificationMeta { get; set; }
    }
}
