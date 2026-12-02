using System.ComponentModel;
using System.Text;
using Educ8.Documents;
using Educ8.Itslearning.Auth;
using Educ8.Itslearning.Content;
using Educ8.Itslearning.Http;
using Educ8.Itslearning.Models;
using Educ8.Mcp.Formatting;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Educ8.Mcp.Tools;

/// <summary>
/// Saves course material to the user's disk as real files, so the model can work with them using its own tools (open, unzip,
/// run, convert). Doesn't change anything in itslearning. Writes only below the chosen folder, never overwrites an existing file
/// with different content, and never writes into hidden folders.
/// </summary>
[McpServerToolType]
public static class DownloadTools
{
    internal const int DefaultMaxItems = 300, MaxListed = 150;

    [McpServerTool(Name = "download_course_files", Title = "Download course files to disk", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Downloads course material to a folder on the user's computer and returns the local paths, so you can work with " +
                 "the real files (open, unzip, run code, convert, compare). Give element ids (files, folders, pages, links, assignments, " +
                 "learning paths) and/or a courseId for a whole course. Folders are downloaded recursively, mirroring itslearning's folder " +
                 "structure under <targetFolder>/<course title>/. Files are saved as-is; pages as Markdown (.md); links as .md files with " +
                 "their target; an assignment as a folder with its description, the user's answer and feedback (assignment.md) and all " +
                 "its files. Tests, surveys and other kinds are listed as skipped. Existing identical files are kept; a different file " +
                 "with the same name gets a numbered name. Use read_file instead when you only need to read a file's text.")]
    public static Task<string> DownloadCourseFiles(
        LoginService login, ItslearningClient client, LearningToolContentReader content, TimeProvider time,
        [Description("Element ids to download (files, folders, pages, links, assignments, learning paths).")] int[]? elementIds = null,
        [Description("Download a whole course (all its folders, recursively).")] int? courseId = null,
        [Description("Absolute path of the folder to save into (created if missing), e.g. \"/home/me/Downloads/Educ8\". Default: the user's Downloads folder + /Educ8.")] string? targetFolder = null,
        [Description("Also save pages and links as Markdown files (default true). false: real files only (course and assignment files).")] bool includePages = true,
        [Description($"Stop after this many items (default 300).")] int maxItems = DefaultMaxItems,
        CancellationToken ct = default) =>
        ToolGuard.RunAsync(login, async () =>
        {
            if ((elementIds is null || elementIds.Length == 0) && courseId is null)
                throw new McpException("Give elementIds and/or a courseId to download.");
            var root = TargetFolder(targetFolder);
            Directory.CreateDirectory(root);
            var download = new CourseDownload(client, content, content, root, Math.Clamp(maxItems, 1, 5000))
            {
                Handle = (d, item, dir, c) => SaveAsTextAsync(d, client, content, time, item, dir, includePages, c),
            };

            if (courseId is { } cid)
            {
                var course = await client.GetCourseAsync(cid, ct);
                await download.AddFolderAsync(cid, null, Path.Combine(root, Safe(course.Title, cid)), ct);
            }
            foreach (var id in elementIds ?? [])
            {
                if (download.Full) break;
                var item = await client.GetResourceAsync(id, ct);
                var dir = Path.Combine(new[] { root, Safe(item.CourseTitle, item.CourseId) }
                    .Concat(ResourceFormatter.CleanPath(item.Path).Split(" / ", StringSplitOptions.RemoveEmptyEntries).SkipLast(1).Select(p => Safe(p, 0)))
                    .ToArray());
                await download.AddAsync(item, dir, ct);
            }
            await download.RunAsync(null, ct);
            return Report(download);
        }, ct);

    /// <summary>
    /// The folder to write into: absolute (or "~/…"), and not inside a hidden folder (e.g. ~/.ssh, ~/.config), which keeps a
    /// prompt in course content from steering files into configuration. Default: the Downloads folder + /Educ8.
    /// </summary>
    internal static string TargetFolder(string? requested)
    {
        var home = Itslearning.Educ8Paths.UserHome;
        var path = string.IsNullOrWhiteSpace(requested) ? Path.Combine(DownloadsFolder(home), "Educ8") : requested.Trim();
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)) path = Path.Combine(home, path.TrimStart('~').TrimStart('/'));
        if (!Path.IsPathFullyQualified(path)) throw new McpException($"\"{requested}\" isn't an absolute path. Give the full path of the folder to save into.");
        var full = Path.GetFullPath(path);
        if (full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Any(s => s.StartsWith('.')))
            throw new McpException($"\"{full}\" is a hidden folder or inside one; choose a normal folder.");
        return full;
    }

    /// <summary>The XDG download folder (~/.config/user-dirs.dirs), else ~/Downloads.</summary>
    private static string DownloadsFolder(string home)
    {
        var config = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config"), "user-dirs.dirs");
        try
        {
            if (File.Exists(config))
                foreach (var line in File.ReadLines(config))
                    if (line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal))
                        return line["XDG_DOWNLOAD_DIR=".Length..].Trim('"').Replace("$HOME", home, StringComparison.Ordinal);
        }
        catch (IOException) { }
        return Path.Combine(home, "Downloads");
    }

    private static string Safe(string? name, int id) => CourseDownload.SafeName(name, id);

    /// <summary>
    /// The MCP server's additions to the shared download: pages and links as Markdown files (unless <paramref name="includePages"/>
    /// is off), and an assignment's description, answer and feedback as assignment.md next to its files.
    /// </summary>
    private static async Task<bool> SaveAsTextAsync(CourseDownload download, ItslearningClient client, LearningToolContentReader content, TimeProvider time,
        CourseResource item, string dir, bool includePages, CancellationToken ct)
    {
        switch (item.Kind)
        {
            case ResourceKind.Page or ResourceKind.Link when !includePages:
                return true; // left out
            case ResourceKind.Page:
                download.AddText(dir, Safe(item.Title, item.ElementId) + ".md", "page", async c =>
                {
                    var sb = new StringBuilder($"# {item.Title}\n\n");
                    CourseContentTools.AppendPage(sb, await content.ReadPageAsync(item.ElementId, c));
                    return Source(sb, item);
                });
                return true;
            case ResourceKind.Link:
                download.AddText(dir, Safe(item.Title, item.ElementId) + ".md", "link", async c =>
                {
                    var link = await content.ReadLinkAsync(item.ElementId, c);
                    var text = new StringBuilder($"# {item.Title}\n\nLink: <{link.Url}>\n\n");
                    var description = HtmlToMarkdown.Convert(link.DescriptionHtml);
                    if (description.Length > 0) text.Append(description).Append("\n\n");
                    return Source(text, item);
                });
                return true;
            case ResourceKind.Assignment:
                var info = await client.LoadAssignmentAsync(content, item.ElementId, ct);
                var folder = CourseDownload.AssignmentFolder(item, dir);
                var md = AssignmentFormatter.Format(info, time.LocalTimeZone, time.GetUtcNow()) + "\n";
                download.AddText(folder, "assignment.md", "assignment", _ => Task.FromResult(md), partOfElement: true);
                download.AddAssignmentFiles(info, folder);
                return true;
            default:
                return false;
        }
    }

    private static string Source(StringBuilder sb, CourseResource item) =>
        sb.Append(item.Url is { Length: > 0 } url ? $"---\nFrom itslearning: {url}\n" : "").ToString();

    private static string Report(CourseDownload d)
    {
        var saved = d.Saved;
        var sb = new StringBuilder($"Downloaded to `{d.Root}`: {saved.Count} file(s), {DocumentExtractor.Size(saved.Sum(s => s.Size))}.");
        if (d.Skipped.Count > 0) sb.Append($" {d.Skipped.Count} skipped.");
        if (d.Failed.Count > 0) sb.Append($" {d.Failed.Count} failed.");
        if (d.Full) sb.Append($" Stopped at {d.MaxItems} items (maxItems); run again with a higher maxItems or narrower elementIds for the rest.");
        sb.Append("\n\n");
        if (saved.Count > 0)
        {
            sb.Append("| Local path | Size | Note |\n|---|---|---|\n");
            foreach (var f in saved.Take(MaxListed))
            {
                var note = f.AlreadyThere ? (f.Note.Length == 0 ? "already there" : $"{f.Note}, already there") : f.Note;
                sb.Append($"| {Markdown.Cell(f.Path)} | {DocumentExtractor.Size(f.Size)} | {Markdown.Cell(note)} |\n");
            }
            if (saved.Count > MaxListed) sb.Append($"\n…and {saved.Count - MaxListed} more under `{d.Root}`.\n");
        }
        if (d.Skipped.Count > 0)
            sb.Append("\nSkipped:\n").Append(string.Concat(d.Skipped.Take(MaxListed).Select(s =>
                $"- {s.Where} ({ResourceFormatter.KindLabel(s.Item.Kind, s.Item.LearningToolId)}): can't be downloaded; open it in itslearning: {s.Item.Url}\n")));
        if (d.Failed.Count > 0) sb.Append("\nFailed:\n").Append(string.Concat(d.Failed.Take(MaxListed).Select(f => $"- {f.Where}: {f.Message}\n")));
        return sb.ToString().TrimEnd();
    }
}
