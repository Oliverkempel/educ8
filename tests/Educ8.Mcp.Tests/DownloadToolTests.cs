using System.IO.Pipelines;
using System.Net;
using System.Text;
using Educ8.Itslearning.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Educ8.Mcp.Tests;

/// <summary><c>download_course_files</c> through the MCP protocol, on a fake itslearning; files go to a throwaway folder.</summary>
public sealed class DownloadToolTests : IAsyncLifetime
{
    private const string Site = "https://school.itslearning.com";
    private readonly TestServices _t = new();
    private readonly string _target = Path.Combine(Path.GetTempPath(), "educ8-download-tests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, (string Name, byte[] Bytes)> _files = new()
    {
        [72] = ("slides.pdf", "%PDF-1.4 slides"u8.ToArray()),
        [73] = ("notes.txt", "week 1 notes"u8.ToArray()),
    };
    private IHost _host = null!;
    private McpClient _client = null!;
    private int _lastElement;

    private static string Item(int id, string type, int tool, string title) =>
        $$"""{"ElementId":{{id}},"ElementType":"{{type}}","LearningToolId":{{tool}},"Title":"{{title}}","CourseId":10,"Active":true,"Url":"{{Site}}/main.aspx?ElementID={{id}}","Path":" / Statistics, (E26)"}""";

    private static string Folder(params string[] items) =>
        "{\"Resources\":{\"EntityArray\":[" + string.Join(",", items) + "],\"Total\":" + items.Length + "}}";

    private static string WithCourse(int id, string type, int tool, string title, string path) =>
        $$"""{"CourseTitle":"Statistics, (E26)","ElementId":{{id}},"ElementType":"{{type}}","LearningToolId":{{tool}},"Title":"{{title}}","CourseId":10,"Active":true,"Url":"{{Site}}/main.aspx?ElementID={{id}}","Path":"{{path}}"}""";

    public async Task InitializeAsync()
    {
        _t.SignedIn();
        _t.Http.Respond = (req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p == "/restapi/personal/sso/url/v1")
            {
                _lastElement = int.Parse(Uri.UnescapeDataString(req.RequestUri.Query).Split("LearningToolElementId=")[1].Split('&')[0]);
                return FakeItslearning.Json($$"""{"Url":"{{Site}}/sso-login"}""");
            }
            return p switch
            {
                "/restapi/personal/courses/10/v1" => FakeItslearning.Json("""{"CourseId":10,"Title":"Statistics, (E26)","Code":"ST-E26"}"""),
                "/restapi/personal/courses/10/resources/v1" => FakeItslearning.Json(Folder(Item(300, "Folder", 0, "Week 1"), Item(72, "LearningToolElement", 5009, "slides.pdf"),
                    Item(5, "LearningToolElement", 5, "Course description"), Item(6, "LearningToolElement", 5010, "Kernel article"),
                    Item(7, "LearningToolElement", 5002, "Quiz 1"), Item(3002, "LearningToolElement", 5006, "Task 3"))),
                "/restapi/personal/courses/10/folders/300/resources/v1" => FakeItslearning.Json(Folder(Item(73, "LearningToolElement", 5009, "notes.txt"))),
                "/restapi/personal/courses/resources/73/v1" => FakeItslearning.Json(WithCourse(73, "LearningToolElement", 5009, "notes.txt", " / Statistics, (E26) / Week 1 / notes.txt")),
                "/restapi/personal/person/v1" => FakeItslearning.Json("""{"PersonId":77,"FirstName":"Test","LastName":"Student"}"""),
                "/restapi/personal/courses/resources/3002/v1" => FakeItslearning.Json(WithCourse(3002, "LearningToolElement", 5006, "Task 3", " / Statistics, (E26)")),
                "/restapi/personal/assignments/3002/v1" => FakeItslearning.Json("""{"ElementId":3002,"Title":"Task 3","Deadline":"2026-11-25T22:59:00Z","SubmissionType":"Individual","Files":[{"FileId":901,"Name":"instructions.docx","Size":3}],"RawText":"<p>Reflect.</p>"}"""),
                "/restapi/personal/assignments/3002/settings/v1" => FakeItslearning.Json("""{"StatusScale":null,"AssessmentScale":null}"""),
                "/restapi/personal/assignments/3002/answers/persons/77/v1" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                "/restapi/personal/assignments/3002/files/901/v1" => File("instructions.docx", [1, 2, 3]),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        };
        _t.Web.Respond = (req, _) =>
        {
            var u = req.RequestUri!;
            // A reused web session opens the element view directly (no SSO call): take the element from its URL.
            if (u.AbsolutePath.Contains("ViewLearningToolElement") && u.Query.Contains("LearningToolElementId="))
                _lastElement = int.Parse(u.Query.Split("LearningToolElementId=")[1].Split('&')[0]);
            if (u.AbsolutePath == "/sso-login" || u.AbsolutePath.Contains("ViewLearningToolElement"))
                return Fixtures.Html(Fixtures.Read("view_page_2266446.html"), $"{Site}/LearningToolElement/ViewLearningToolElement.aspx");
            if (u.Host == "platform.itslearning.com")
                return _lastElement switch
                {
                    72 or 73 => Fixtures.Html(Fixtures.Read("file_2371764.html"), "https://resource.itslearning.com/File/View.aspx"),
                    5 => Fixtures.Html(Fixtures.Read("page_coursedesc_2266446.html"), "https://page.itslearning.com/PageInstance.aspx"),
                    6 => Fixtures.Html(Fixtures.Read("link_2371739.html"), "https://resource.itslearning.com/Link/View.aspx"),
                    _ => Fixtures.Html(Fixtures.Read("assignment_unsubmitted.html"), "https://assignment.itslearning.com/view.aspx"),
                };
            if (u.AbsolutePath == "/Proxy/DownloadRedirect.ashx") return File(_files[_lastElement].Name, _files[_lastElement].Bytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        foreach (var d in _t.Services) builder.Services.Add(d);
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .AddEduc8Tools();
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
        try { Directory.Delete(_target, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private static HttpResponseMessage File(string name, byte[] bytes)
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        r.Content.Headers.ContentDisposition = new("attachment") { FileName = $"\"{name}\"" };
        return r;
    }

    private async Task<(string Text, bool IsError)> Call(Dictionary<string, object?> args)
    {
        var result = await _client.CallToolAsync("download_course_files", args);
        return (string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)), result.IsError == true);
    }

    private string Course => Path.Combine(_target, "Statistics, (E26)");

    [Fact]
    public async Task A_whole_course_is_saved_with_its_folders_pages_links_and_assignments()
    {
        var (text, isError) = await Call(new() { ["courseId"] = 10, ["targetFolder"] = _target });
        Assert.False(isError, text);

        Assert.Equal("%PDF-1.4 slides", await System.IO.File.ReadAllTextAsync(Path.Combine(Course, "slides.pdf")));
        Assert.Equal("week 1 notes", await System.IO.File.ReadAllTextAsync(Path.Combine(Course, "Week 1", "notes.txt")));
        Assert.StartsWith("# Course description", await System.IO.File.ReadAllTextAsync(Path.Combine(Course, "Course description.md")));
        Assert.Contains("Link: <https://digilent.com/blog/demystifiying-the-linux-kernel/>", await System.IO.File.ReadAllTextAsync(Path.Combine(Course, "Kernel article.md")));
        Assert.Contains("# Task 3", await System.IO.File.ReadAllTextAsync(Path.Combine(Course, "Task 3", "assignment.md")));
        Assert.Equal([1, 2, 3], await System.IO.File.ReadAllBytesAsync(Path.Combine(Course, "Task 3", "instructions.docx")));

        Assert.Contains("6 file(s)", text);
        Assert.Contains(Path.Combine(Course, "Week 1", "notes.txt"), text);
        Assert.Contains("Quiz 1 (Test): can't be downloaded", text);
        // Downloads are staged in temporary folders, which are removed again.
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath()), d => Path.GetFileName(d).StartsWith("educ8-download-") && !d.EndsWith("educ8-download-tests"));
    }

    [Fact]
    public async Task Running_again_keeps_identical_files_and_never_overwrites_a_different_one()
    {
        await Call(new() { ["elementIds"] = new[] { 73 }, ["targetFolder"] = _target });
        var notes = Path.Combine(Course, "Week 1", "notes.txt");
        Assert.True(System.IO.File.Exists(notes));

        var (again, _) = await Call(new() { ["elementIds"] = new[] { 73 }, ["targetFolder"] = _target });
        Assert.Contains("already there", again);
        Assert.Single(Directory.GetFiles(Path.Combine(Course, "Week 1")));

        await System.IO.File.WriteAllTextAsync(notes, "my own edits");
        var (changed, _) = await Call(new() { ["elementIds"] = new[] { 73 }, ["targetFolder"] = _target });
        Assert.Equal("my own edits", await System.IO.File.ReadAllTextAsync(notes));
        Assert.Equal("week 1 notes", await System.IO.File.ReadAllTextAsync(Path.Combine(Course, "Week 1", "notes (2).txt")));
        Assert.Contains("notes (2).txt", changed);
    }

    [Fact]
    public async Task Files_only_leaves_out_pages_and_links()
    {
        var (text, _) = await Call(new() { ["courseId"] = 10, ["targetFolder"] = _target, ["includePages"] = false });
        Assert.False(System.IO.File.Exists(Path.Combine(Course, "Course description.md")));
        Assert.False(System.IO.File.Exists(Path.Combine(Course, "Kernel article.md")));
        Assert.True(System.IO.File.Exists(Path.Combine(Course, "slides.pdf")));
        Assert.Contains("4 file(s)", text);
    }

    [Theory]
    [InlineData("relative/folder", "isn't an absolute path")]
    [InlineData("~/.ssh", "hidden folder")]
    [InlineData("/home/someone/.config/autostart", "hidden folder")]
    public async Task Unsafe_targets_are_refused(string target, string error)
    {
        var (text, isError) = await Call(new() { ["courseId"] = 10, ["targetFolder"] = target });
        Assert.True(isError);
        Assert.Contains(error, text);
    }

    [Fact]
    public async Task Something_to_download_is_required()
    {
        var (text, isError) = await Call(new() { ["targetFolder"] = _target });
        Assert.True(isError);
        Assert.Contains("elementIds", text);
    }
}
