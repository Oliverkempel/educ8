using System.ComponentModel;
using System.Globalization;
using System.Text;
using Educ8.Itslearning.Auth;
using Educ8.Itslearning.Http;
using Educ8.Itslearning.Models;
using Educ8.Mcp.Formatting;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Educ8.Mcp.Tools;

/// <summary>itslearning's instant messages (conversations), read-only. Sending and marking read are in <see cref="WriteTools"/>.</summary>
[McpServerToolType]
public static class MessageTools
{
    internal const int MaxConversations = 100, MaxMessages = 200, MaxRecipients = 25;

    [McpServerTool(Name = "list_conversations", Title = "List message conversations", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("The user's itslearning message conversations (instant messages), most recently active first: conversation id, " +
                 "name or participants, the newest message, when, and whether it's unread or takes replies. Use read_conversation for the " +
                 "messages. Doesn't mark anything as read.")]
    public static Task<string> ListConversations(
        LoginService login, ItslearningClient client, TimeProvider time,
        [Description("How many conversations to list (default 30, max 100).")] int maxConversations = 30,
        [Description("Only conversations with unread messages.")] bool unreadOnly = false,
        CancellationToken ct = default) =>
        ToolGuard.RunAsync(login, async () =>
        {
            var max = Math.Clamp(maxConversations, 1, MaxConversations);
            var meTask = client.GetCurrentPersonAsync(ct);
            var threads = new List<MessageThread>();
            long? from = null;
            var hasMore = true;
            while (hasMore && threads.Count < max)
            {
                var page = await client.GetMessageThreadsAsync(from, 30, ct);
                threads.AddRange(page.Threads.EntityArray.Where(t => !unreadOnly || t.IsUnread));
                from = page.Threads.EntityArray.Count > 0 ? page.Threads.EntityArray[^1].SortIndex : null;
                hasMore = page.HasMore && from is not null;
                if (page.Threads.EntityArray.Count == 0) break;
            }
            var me = (await meTask).PersonId;
            var zone = time.LocalTimeZone;
            var unread = await client.GetUnreadThreadCountAsync(ct);

            var sb = new StringBuilder($"## Conversations\n\n{unread} conversation(s) with unread messages. Times in {zone.Id}.\n\n");
            if (threads.Count == 0) return sb.Append(unreadOnly ? "No unread conversations." : "No conversations.").ToString();
            sb.Append("| Conversation id | Name | Newest message | When | Unread | Replies |\n|---|---|---|---|---|---|\n");
            foreach (var t in threads.Take(max))
            {
                var last = t.LastMessage;
                var sender = last is null ? "" : last.CreatedBy == me ? "you" : last.CreatedByName ?? "";
                var preview = last is null ? "" : $"{sender}: {FirstLine(last.Text, 120)}";
                sb.Append($"| {t.InstantMessageThreadId} | {Markdown.Cell(Name(t, me))} | {Markdown.Cell(preview)} | {When(last?.Created, zone)} | {(t.IsUnread ? "**unread**" : "")} | {(t.CanReply ? "yes" : "no (broadcast)")} |\n");
            }
            if (hasMore) sb.Append("\nMore conversations exist; raise maxConversations to see them.\n");
            return sb.ToString();
        }, ct);

    [McpServerTool(Name = "read_conversation", Title = "Read a message conversation", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("The messages of one itslearning conversation (id from list_conversations), oldest first, with sender, time and " +
                 "attachment names. Reading here doesn't mark it as read (mark_conversations_read does, if write actions are on).")]
    public static Task<string> ReadConversation(
        LoginService login, ItslearningClient client, TimeProvider time,
        [Description("Conversation id from list_conversations.")] int conversationId,
        [Description("How many of the newest messages to show (default 50, max 200).")] int maxMessages = 50,
        CancellationToken ct = default) =>
        ToolGuard.RunAsync(login, async () =>
        {
            var max = Math.Clamp(maxMessages, 1, MaxMessages);
            var meTask = client.GetCurrentPersonAsync(ct);
            var messages = new List<InstantMessage>(); // newest first while paging
            long? from = null;
            var hasMore = true;
            while (hasMore && messages.Count < max)
            {
                var page = await client.GetThreadMessagesAsync(conversationId, from, 50, ct);
                messages.AddRange(page.Messages.EntityArray);
                hasMore = page.HasMore && page.Messages.EntityArray.Count > 0;
                from = page.Messages.EntityArray.Count > 0 ? page.Messages.EntityArray[^1].MessageId : null;
                if (page.Messages.EntityArray.Count == 0) break;
            }
            var me = (await meTask).PersonId;
            var thread = await FindThreadAsync(client, conversationId, ct);
            var zone = time.LocalTimeZone;

            var sb = new StringBuilder($"## {(thread is null ? $"Conversation {conversationId}" : Name(thread, me))}\n\n");
            if (thread is not null)
            {
                var others = thread.Participants.Where(p => p.PersonId != me).Select(p => p.FullName).OfType<string>().ToList();
                if (others.Count > 0) sb.Append($"Participants: {string.Join(", ", others.Take(15))}{(others.Count > 15 ? $" and {others.Count - 15} more" : "")}.\n");
                sb.Append(thread.CanReply ? "You can reply (send_message with this conversationId).\n" : "Replies are turned off (a broadcast).\n");
                if (thread.IsUnread) sb.Append("It has unread messages (reading here doesn't change that).\n");
            }
            sb.Append($"Times in {zone.Id}.\n");
            if (messages.Count == 0) return sb.Append("\nNo messages.").ToString();
            if (hasMore) sb.Append($"\nShowing the newest {messages.Count}; older messages exist (raise maxMessages).\n");
            foreach (var m in messages.Take(max).Reverse())
            {
                var sender = m.CreatedBy == me ? "You" : m.CreatedByName ?? "Someone";
                sb.Append($"\n**{Markdown.Cell(sender)}** · {When(m.Created, zone)}\n\n");
                sb.Append(m.IsDeleted ? "_(deleted)_" : (m.Text ?? "").Trim()).Append('\n');
                if (!string.IsNullOrWhiteSpace(m.AttachmentUrl)) sb.Append($"\nAttachment: {m.AttachmentName ?? "file"}\n");
            }
            return sb.ToString();
        }, ct);

    [McpServerTool(Name = "find_message_recipients", Title = "Find people to message", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Searches the people the user may write to in itslearning, by name (itslearning's own rules on who can message " +
                 "whom apply). Returns person ids for send_message.")]
    public static Task<string> FindMessageRecipients(
        LoginService login, ItslearningClient client,
        [Description("Part of the person's name (at least 2 characters).")] string name,
        CancellationToken ct = default) =>
        ToolGuard.RunAsync(login, async () =>
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 2) throw new McpException("Give at least 2 characters of the name.");
            var found = await client.SearchMessageRecipientsAsync(name.Trim(), ct);
            if (found.Count == 0) return $"No one found for \"{name.Trim()}\".";
            var sb = new StringBuilder($"People matching \"{name.Trim()}\" (who can receive messages):\n\n| Person id | Name | Organisation |\n|---|---|---|\n");
            foreach (var r in found.Take(MaxRecipients)) sb.Append($"| {r.Id} | {Markdown.Cell(r.Label)} | {Markdown.Cell(r.Organization)} |\n");
            if (found.Count > MaxRecipients) sb.Append($"\n{found.Count - MaxRecipients} more; give more of the name to narrow it down.\n");
            return sb.ToString();
        }, ct);

    /// <summary>The thread's name, else the other participants.</summary>
    internal static string Name(MessageThread t, int me)
    {
        if (!string.IsNullOrWhiteSpace(t.Name)) return t.Name.Trim();
        var others = t.Participants.Where(p => p.PersonId != me).Select(p => p.FullName?.Trim()).OfType<string>().Where(n => n.Length > 0).ToList();
        return others.Count == 0 ? $"Conversation {t.InstantMessageThreadId}" : string.Join(", ", others.Take(4)) + (others.Count > 4 ? $" and {others.Count - 4} more" : "");
    }

    /// <summary>The thread among the user's most recent conversations (for its name and participants), or null.</summary>
    internal static async Task<MessageThread?> FindThreadAsync(ItslearningClient client, int threadId, CancellationToken ct)
    {
        long? from = null;
        for (var page = 0; page < 4; page++)
        {
            var threads = await client.GetMessageThreadsAsync(from, 50, ct);
            if (threads.Threads.EntityArray.FirstOrDefault(t => t.InstantMessageThreadId == threadId) is { } found) return found;
            if (!threads.HasMore || threads.Threads.EntityArray.Count == 0) return null;
            from = threads.Threads.EntityArray[^1].SortIndex;
        }
        return null;
    }

    private static string FirstLine(string? text, int max)
    {
        var line = (text ?? "").Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length <= max ? line : line[..max] + "…";
    }

    private static string When(DateTimeOffset? at, TimeZoneInfo zone) =>
        at is { } a ? TimeFormat.Local(a, zone).ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
}
