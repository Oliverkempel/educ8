using System.IO.Pipelines;
using System.Net;
using Educ8.Itslearning.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Educ8.Itslearning.Tests.MessagesClientTests;

namespace Educ8.Mcp.Tests;

/// <summary>
/// Messages (list, read, find people; send and mark read as write actions), notifications marked read, and lesson plans, through
/// the MCP protocol on a fake itslearning. Clock: Wed 18 Nov 2026 12:00 UTC (TestServices).
/// </summary>
public sealed class MessageAndPlanToolTests : IAsyncLifetime
{
    private readonly TestServices _t = new();
    private readonly Educ8McpOptions _options = new() { AllowWriteActions = true };
    private IHost _host = null!;
    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        _t.SignedIn();
        _t.Http.Respond = (req, body) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Put) return new HttpResponseMessage(HttpStatusCode.OK);
            if (req.Method == HttpMethod.Post && p == "/restapi/personal/instantmessages/v2")
                return FakeItslearning.Json(Thread(3, "", Message(30, 3, 5, "Test Student", "Hi"), 30, 900));
            return p switch
            {
                "/restapi/personal/person/v1" => FakeItslearning.Json("""{"PersonId":5,"FirstName":"Test","LastName":"Student"}"""),
                "/restapi/personal/person/9/v1" => FakeItslearning.Json("""{"PersonId":9,"FirstName":"Ann","LastName":"Teacher","FullName":"Ann Teacher"}"""),
                "/restapi/personal/instantmessages/messagethreads/v4" => FakeItslearning.Json($$"""
                    {"Threads":{"EntityArray":[{{Thread(1, "", Message(12, 1, 9, "Ann Teacher", "See you\\nTomorrow"), 11, 500)}},
                      {{Thread(2, "Course news", Message(20, 2, 9, "Ann Teacher", "Exam moved"), 20, 400, adminOnly: true, type: "Group")}}],"Total":2},"HasMore":false}
                    """),
                "/restapi/personal/instantmessages/messagethreads/unread/count/v1" => FakeItslearning.Json("1"),
                "/restapi/personal/instantmessages/messagethreads/1/messages/v3" => FakeItslearning.Json($$"""
                    {"Messages":{"EntityArray":[{{Message(12, 1, 9, "Ann Teacher", "See you")}},{{Message(11, 1, 5, "Test Student", "Thanks!")}}],"Total":2},"HasMore":false}
                    """),
                "/restapi/personal/instantmessages/recipients/search/v1" => FakeItslearning.Json("""[{"TypeName":"Person","Id":9,"Label":"Ann Teacher","Organization":"University","CanReceive":true}]"""),
                "/restapi/personal/notifications/v2" => FakeItslearning.Json("""
                    {"EntityArray":[{"NotificationId":7,"Text":"Assessment is available","PublishedDate":"2026-11-18T09:00:00Z","IsRead":false},
                      {"NotificationId":6,"Text":"New announcement","PublishedDate":"2026-11-17T09:00:00Z","IsRead":true}],"Total":2}
                    """),
                "/restapi/personal/notifications/stream/v2" => FakeItslearning.Json("""{"EntityArray":[],"Total":0}"""),
                "/restapi/personal/courses/10/v1" => FakeItslearning.Json("""{"CourseId":10,"Title":"Statistics, (E26)"}"""),
                "/restapi/personal/course/10/plans/topics/v1" => FakeItslearning.Json("""[{"Id":1,"Name":"Week 47","PlanCount":1}]"""),
                "/restapi/personal/course/10/plans/topics/0/all/v1" => FakeItslearning.Json("""{"EntityArray":[{"Id":4,"Title":"About the course","IsActive":true,"OrderNumber":1,"Elements":[]}],"Total":1}"""),
                "/restapi/personal/course/10/plans/topics/1/all/v1" => FakeItslearning.Json("""
                    {"EntityArray":[{"Id":5,"Title":"Lecture 11","Description":"<p>Read <b>chapter 3</b></p>","Start":"2026-11-18T13:00:00Z","Stop":"2026-11-18T15:00:00Z","IsActive":true,"OrderNumber":2,
                      "Elements":[{"id":72,"title":"slides.pdf","type":"LearningToolElement","learningToolId":5009,"isActive":true,"isFolder":false}]}],"Total":1}
                    """),
                "/restapi/personal/planner/v1" => FakeItslearning.Json("""
                    {"EntityArray":[{"PlanId":4,"PlanName":"Yesterday","Start":"2026-11-17T13:00:00Z","Stop":"2026-11-17T15:00:00Z","TopicId":0},
                      {"PlanId":5,"PlanName":"Lecture 11","PlanDescription":"<p>Read</p>","Start":"2026-11-18T13:00:00Z","Stop":"2026-11-18T15:00:00Z","TopicId":0}],"Total":2}
                    """),
                "/restapi/personal/courses/10/topics/v1" => FakeItslearning.Json("""{"EntityArray":[],"Total":0}"""),
                "/restapi/personal/course/10/plans/5/v2" => FakeItslearning.Json("""{"id":5,"title":"Lecture 11","elements":[{"id":72,"title":"slides.pdf","type":"LearningToolElement","learningToolId":5009,"isActive":true,"isFolder":false}]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        };

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        foreach (var d in _t.Services) builder.Services.Add(d);
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .AddEduc8Tools(_options);
        _host = builder.Build();
        await _host.StartAsync();
        _client = await McpClient.CreateAsync(new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()));
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
        _t.Dispose();
    }

    private async Task<(string Text, bool IsError)> Call(string tool, Dictionary<string, object?> args)
    {
        var r = await _client.CallToolAsync(tool, args);
        return (string.Join("\n", r.Content.OfType<TextContentBlock>().Select(c => c.Text)), r.IsError == true);
    }

    private int Writes => _t.Http.Requests.Count(r => r.Method != HttpMethod.Get);

    [Fact]
    public async Task Conversations_are_listed_and_read_without_marking_them_read()
    {
        var (list, _) = await Call("list_conversations", new());
        Assert.Contains("1 conversation(s) with unread messages", list);
        Assert.Contains("| 1 | Ann Teacher | Ann Teacher: See you |", list);
        Assert.Contains("**unread** | yes |", list);
        Assert.Contains("| 2 | Course news | you: Exam moved |".Replace("you", "Ann Teacher"), list);
        Assert.Contains("no (broadcast)", list);

        var (thread, _) = await Call("read_conversation", new() { ["conversationId"] = 1 });
        Assert.True(thread.IndexOf("Thanks!", StringComparison.Ordinal) < thread.IndexOf("See you", StringComparison.Ordinal)); // oldest first
        Assert.Contains("**You**", thread);
        Assert.Contains("You can reply", thread);
        Assert.Equal(0, Writes);

        var (people, _) = await Call("find_message_recipients", new() { ["name"] = "ann" });
        Assert.Contains("| 9 | Ann Teacher | University |", people);
    }

    [Fact]
    public async Task Sending_previews_first_and_refuses_broadcasts()
    {
        var (preview, _) = await Call("send_message", new() { ["text"] = "Hi Ann", ["personIds"] = new[] { 9 } });
        Assert.StartsWith("PREVIEW: nothing has been sent.", preview);
        Assert.Contains("To: Ann Teacher (9)", preview);
        Assert.Equal(0, Writes);

        var (sent, _) = await Call("send_message", new() { ["text"] = "Hi Ann", ["personIds"] = new[] { 9 }, ["confirm"] = true });
        Assert.Contains("Sent to Ann Teacher (9). Conversation id 3.", sent);
        Assert.Equal("""{"ToPersonIds":[9],"Text":"Hi Ann"}""", _t.Http.Requests.Single(r => r.Method == HttpMethod.Post).Body);

        var (reply, _) = await Call("send_message", new() { ["text"] = "Thanks", ["conversationId"] = 1 });
        Assert.Contains("the conversation \"Ann Teacher\"", reply);
        var (broadcast, isError) = await Call("send_message", new() { ["text"] = "Hi", ["conversationId"] = 2, ["confirm"] = true });
        Assert.True(isError);
        Assert.Contains("doesn't take replies", broadcast);
        Assert.Single(_t.Http.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Marking_read_previews_first()
    {
        var (preview, _) = await Call("mark_notifications_read", new() { ["allUnread"] = true });
        Assert.Contains("Would mark 1 notification(s) as read: 7.", preview);
        Assert.Equal(0, Writes);
        await Call("mark_notifications_read", new() { ["allUnread"] = true, ["confirm"] = true });
        Assert.Equal("""[{"NotificationId":7,"IsRead":true}]""", _t.Http.Requests.Single(r => r.Method == HttpMethod.Put).Body);

        var (conversations, _) = await Call("mark_conversations_read", new() { ["conversationIds"] = new[] { 1 }, ["confirm"] = true });
        Assert.Contains("Marked 1 conversation(s) as read.", conversations);
        Assert.Contains(_t.Http.Requests, r => r.Method == HttpMethod.Put && r.PathAndQuery == "/restapi/personal/instantmessages/messagethreads/1/updatelastread/12/v1");
    }

    [Fact]
    public async Task Write_tools_are_off_without_write_actions()
    {
        _options.AllowWriteActions = false;
        var (text, isError) = await Call("send_message", new() { ["text"] = "Hi", ["personIds"] = new[] { 9 }, ["confirm"] = true });
        Assert.True(isError);
        Assert.Contains("Write actions are turned off", text);
        Assert.Equal(0, Writes);
    }

    [Fact]
    public async Task Plans_all_in_course_order_or_just_the_current_ones()
    {
        var (all, _) = await Call("list_course_plans", new() { ["courseId"] = 10 });
        Assert.Contains("2 plan(s), in the course's order", all);
        Assert.True(all.IndexOf("### About the course", StringComparison.Ordinal) < all.IndexOf("### Lecture 11", StringComparison.Ordinal));
        Assert.Contains("topic: Week 47", all);
        Assert.Contains("Read **chapter 3**", all);
        Assert.Contains("| 72 | File | slides.pdf | read_file |", all);

        var (current, _) = await Call("list_course_plans", new() { ["courseId"] = 10, ["current"] = true });
        Assert.Contains("### Lecture 11", current);
        Assert.DoesNotContain("Yesterday", current);
    }

    [Fact]
    public async Task Whats_new_shows_notification_ids_for_marking_read()
    {
        var (text, _) = await Call("whats_new", new());
        Assert.Contains("**(unread)** · notification 7", text);
    }
}
