using System.ComponentModel;
using System.Text;
using Educ8.Documents;
using Educ8.Itslearning.Auth;
using Educ8.Itslearning.Http;
using Educ8.Itslearning.Models;
using Educ8.Mcp.Formatting;
using ModelContextProtocol.Server;

namespace Educ8.Mcp.Tools;

/// <summary>A course's lesson plans: all of them in course order, or the ones running today.</summary>
[McpServerToolType]
public static class PlanTools
{
    private const int MaxOutputChars = 40_000;

    [McpServerTool(Name = "list_course_plans", Title = "List a course's lesson plans", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("A course's lesson plans with their dates, topic, description and material (element ids to read or download). " +
                 "current=true: only plans running today (a plan dated today, or a period that includes today). Default: every plan in " +
                 "the course, in the course's order (get_course_overview only shows plans near today).")]
    public static Task<string> ListCoursePlans(
        LoginService login, ItslearningClient client, TimeProvider time,
        [Description("Course id from list_my_courses.")] int courseId,
        [Description("Only the plans running today.")] bool current = false,
        CancellationToken ct = default) =>
        ToolGuard.RunAsync(login, async () =>
        {
            var zone = time.LocalTimeZone;
            var course = await client.GetCourseAsync(courseId, ct);
            var sb = new StringBuilder();
            if (current)
            {
                var today = DateOnly.FromDateTime(TimeFormat.Local(time.GetUtcNow(), zone).DateTime);
                var plans = await client.GetCurrentPlansAsync(courseId, today, zone, ct);
                sb.Append($"## Current lesson plans in {course.Title} ({TimeFormat.Day(today.ToDateTime(TimeOnly.MinValue))})\n\nTimes in {zone.Id}.\n");
                if (plans.Count == 0) return sb.Append("\nNo plans run today.").ToString();
                IReadOnlyList<CourseTopic>? topics;
                try { topics = await client.GetCourseTopicsAsync(courseId, ct); }
                catch (Exception e) when (e is ItslearningApiException or HttpRequestException) { topics = null; }
                var materials = await client.GetPlanMaterialsAsync(courseId, topics, plans, ct);
                var topicNames = topics?.ToDictionary(t => t.TopicId, t => t.TopicName) ?? [];
                foreach (var p in plans)
                    Plan(sb, p.PlanName, topicNames.GetValueOrDefault(p.TopicId), TimeFormat.When(p.Start, p.Stop, zone), p.PlanDescription,
                        materials.GetValueOrDefault(p.PlanId)?.Items);
            }
            else
            {
                var groups = await client.GetAllPlansAsync(courseId, ct);
                var all = groups.SelectMany(g => g.Plans.Select(p => (Topic: g.Topic?.Name, Plan: p))).OrderBy(x => x.Plan.OrderNumber).ToList();
                sb.Append($"## Lesson plans in {course.Title}\n\n{all.Count} plan(s), in the course's order. Times in {zone.Id}.\n");
                if (all.Count == 0) return sb.Append("\nThis course has no plans.").ToString();
                foreach (var (topic, p) in all)
                {
                    var topicText = topic is not null && !topic.Trim().Equals(p.Title.Trim(), StringComparison.OrdinalIgnoreCase) ? topic : null;
                    Plan(sb, p.Title, topicText, p.Start is null ? "no date" : TimeFormat.When(p.Start, p.Stop, zone), p.Description, client.MaterialsOf(courseId, p));
                }
            }
            sb.Append('\n').Append(ResourceFormatter.UseLegend);
            return HtmlToMarkdown.Truncate(sb.ToString(), MaxOutputChars);
        }, ct);

    private static void Plan(StringBuilder sb, string title, string? topic, string when, string? descriptionHtml, IReadOnlyList<CourseResource>? material)
    {
        sb.Append($"\n### {title}\n\n{when}{(string.IsNullOrWhiteSpace(topic) ? "" : $" · topic: {topic}")}\n");
        var description = HtmlToMarkdown.Convert(descriptionHtml);
        if (description.Length > 0) sb.Append('\n').Append(description).Append('\n');
        if (material is { Count: > 0 }) sb.Append('\n').Append(ResourceFormatter.Table(material, includePath: false));
        else sb.Append("\nNo material.\n");
    }
}
