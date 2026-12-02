using System.Security.Cryptography;
using Educ8.Itslearning.Http;
using Educ8.Itslearning.Models;

namespace Educ8.Itslearning.Content;

/// <summary>A file a <see cref="CourseDownload"/> saved (or found already there, identical).</summary>
public sealed record SavedFile(string Path, long Size, string Note, bool AlreadyThere);

/// <summary>Something that couldn't be listed or downloaded; <paramref name="Where"/> is relative to the download's root.</summary>
public sealed record DownloadProblem(string Where, string Message);

/// <summary>An element with nothing to download as a file (a test, a survey, …; pages and links unless a caller handles them).</summary>
public sealed record SkippedElement(CourseResource Item, string Where);

/// <summary>How far <see cref="CourseDownload.RunAsync"/> got: <see cref="Done"/> of <see cref="Total"/> files, and the share overall (0–1).</summary>
public readonly record struct CourseDownloadProgress(int Done, int Total, string? Current, double Fraction);

/// <summary>
/// Downloads course material into a folder on the user's disk, mirroring itslearning's folders. Shared by the MCP server
/// (<c>download_course_files</c>) and the desktop app ("Download all"). Two steps: <c>Add…</c> what to download (folders and
/// learning paths are listed recursively, an assignment becomes a folder with its files), then <see cref="RunAsync"/> saves it,
/// reporting progress. Course files come from <c>files</c> (the web chain), assignments are read with <c>content</c>. Each file is downloaded into a temporary folder first and then moved, so nothing half-written lands in
/// the target. Never overwrites: an identical file already there is kept, a different one gets a numbered name.
/// </summary>
public sealed class CourseDownload(ItslearningClient client, ICourseFileSource files, LearningToolContentReader content, string root,
    int maxItems = CourseDownload.DefaultMaxItems)
{
    public const int DefaultMaxItems = 5000;

    private readonly List<Entry> _entries = [];
    private readonly List<SavedFile> _saved = [];
    private readonly List<DownloadProblem> _failed = [];
    private readonly List<SkippedElement> _skipped = [];
    private readonly HashSet<int> _seen = [];
    private int _items;

    /// <summary>
    /// Called for every element that isn't a folder before the default handling, with the folder it belongs in. Return true when
    /// it was handled (e.g. the MCP server saves pages and links as Markdown with <see cref="AddText"/>). Default handling:
    /// files and assignments (their files) are downloaded, everything else is <see cref="Skipped"/>.
    /// </summary>
    public Func<CourseDownload, CourseResource, string, CancellationToken, Task<bool>>? Handle { get; init; }

    public string Root { get; } = Path.GetFullPath(root);
    public int MaxItems => maxItems;

    /// <summary>True once <see cref="MaxItems"/> elements were added; later ones are left out.</summary>
    public bool Full => _items >= maxItems;

    /// <summary>Files to download (known after adding, before <see cref="RunAsync"/>).</summary>
    public int Planned => _entries.Count;

    public IReadOnlyList<SavedFile> Saved => _saved;
    public IReadOnlyList<DownloadProblem> Failed => _failed;
    public IReadOnlyList<SkippedElement> Skipped => _skipped;

    /// <summary>A path relative to <see cref="Root"/>, for reports.</summary>
    public string Relative(string path) => Path.GetRelativePath(Root, path);

    /// <summary>A file or folder name from an itslearning title (unsafe characters replaced; "item-&lt;id&gt;" when empty).</summary>
    public static string SafeName(string? title, int id) => LearningToolContentReader.SafeFileName(title?.Trim(), id);

    /// <summary>Adds a folder's visible items (the course's top level when <paramref name="folderId"/> is null) into <paramref name="dir"/>.</summary>
    public async Task AddFolderAsync(int courseId, int? folderId, string dir, CancellationToken ct = default)
    {
        List<CourseResource> items;
        try
        {
            items = await client.GetFolderResourcesAsync(courseId, folderId, ct);
        }
        catch (Exception e) when (e is ItslearningApiException or HttpRequestException)
        {
            _failed.Add(new($"{Relative(dir)}/ (folder)", e.Message));
            return;
        }
        foreach (var r in items.Where(r => r.Active))
        {
            if (Full) return;
            await AddAsync(r, dir, ct);
        }
    }

    /// <summary>Adds an element into <paramref name="dir"/>: a folder or learning path becomes a subfolder with its items.</summary>
    public async Task AddAsync(CourseResource item, string dir, CancellationToken ct = default)
    {
        if (Full || !_seen.Add(item.ElementId)) return;
        ct.ThrowIfCancellationRequested();
        try
        {
            if (item.Kind is ResourceKind.Folder or ResourceKind.LearningPath)
            {
                await AddFolderAsync(item.CourseId, item.ElementId, Path.Combine(dir, SafeName(item.Title, item.ElementId)), ct);
                return;
            }
            if (Handle is { } handle && await handle(this, item, dir, ct)) return;
            switch (item.Kind)
            {
                case ResourceKind.File:
                    _items++;
                    var id = item.ElementId;
                    _entries.Add(new(dir, item.Title, "", (staging, p, c) => files.SaveFileAsync(id, staging, p, c)));
                    return;
                case ResourceKind.Assignment:
                    AddAssignmentFiles(await client.LoadAssignmentAsync(content, item.ElementId, ct), AssignmentFolder(item, dir));
                    return;
                default:
                    _skipped.Add(new(item, Relative(Path.Combine(dir, item.Title))));
                    return;
            }
        }
        catch (Exception e) when (e is ItslearningApiException or ContentUnavailableException or HttpRequestException)
        {
            _failed.Add(new(Relative(Path.Combine(dir, item.Title)), e.Message));
        }
    }

    /// <summary>The folder an assignment's files go in: &lt;dir&gt;/&lt;assignment title&gt;.</summary>
    public static string AssignmentFolder(CourseResource item, string dir) => Path.Combine(dir, SafeName(item.Title, item.ElementId));

    /// <summary>
    /// Adds an assignment's files to <paramref name="dir"/>: the teacher's files (and template), the user's answer in "my answer"
    /// and feedback files in "feedback". Counts as one element.
    /// </summary>
    public void AddAssignmentFiles(AssignmentInfo info, string dir)
    {
        _items++;
        var d = info.Details;
        foreach (var f in d.Files) Rest(dir, ItslearningClient.AssignmentFilePath(d.ElementId, f.FileId), f.Name, "teacher's file");
        if (d.TemplateFile is { } template && d.Files.All(f => f.FileId != template.FileId))
            Rest(dir, ItslearningClient.AssignmentFilePath(d.ElementId, template.FileId), template.Name, "template");
        if (info.Answer is not { } answer) return;
        foreach (var f in answer.Files)
            Rest(Path.Combine(dir, "my answer"), ItslearningClient.AnswerFilePath(d.ElementId, answer.AnswerId, f.FileId), f.Name, "your answer");
        foreach (var f in info.FeedbackFiles)
            Rest(Path.Combine(dir, "feedback"), ItslearningClient.FeedbackFilePath(d.ElementId, answer.AnswerId, f.FileId), f.Name, "feedback");
    }

    /// <summary>Adds a text file written at download time (e.g. a page as Markdown). Counts as one element unless <paramref name="partOfElement"/>.</summary>
    public void AddText(string dir, string fileName, string note, Func<CancellationToken, Task<string>> render, bool partOfElement = false)
    {
        if (!partOfElement) _items++;
        _entries.Add(new(dir, fileName, note, async (staging, _, ct) =>
        {
            var file = Path.Combine(staging, fileName);
            await File.WriteAllTextAsync(file, await render(ct), ct);
            return file;
        }));
    }

    private void Rest(string dir, string relativePath, string name, string note) =>
        _entries.Add(new(dir, name, note, (staging, p, ct) => client.SaveAsync(relativePath, staging, name, p, ct)));

    /// <summary>
    /// Downloads everything added, in order. A file that fails is reported in <see cref="Failed"/> and the rest continue;
    /// cancelling stops after removing the file being downloaded (files already saved stay).
    /// </summary>
    public async Task RunAsync(IProgress<CourseDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var total = _entries.Count;
        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = _entries[i];
            var done = i;
            progress?.Report(new(done, total, entry.Label, (double)done / total));
            var fileProgress = progress is null ? null : new SyncProgress(f => progress.Report(new(done, total, entry.Label, (done + Math.Clamp(f, 0, 1)) / total)));
            var staging = Directory.CreateTempSubdirectory("educ8-download-").FullName;
            try
            {
                var downloaded = await entry.Save(staging, fileProgress, ct);
                await KeepAsync(downloaded, entry.Dir, entry.Note, ct);
            }
            catch (Exception e) when (e is ItslearningApiException or ContentUnavailableException or HttpRequestException or IOException or UnauthorizedAccessException)
            {
                _failed.Add(new(Relative(Path.Combine(entry.Dir, entry.Label)), e.Message));
            }
            finally
            {
                try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
            }
        }
        _entries.Clear();
        if (total > 0) progress?.Report(new(total, total, null, 1));
    }

    /// <summary>Moves a downloaded file into <paramref name="dir"/>: kept as-is if an identical file is there, else under a free name.</summary>
    private async Task KeepAsync(string downloaded, string dir, string note, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(downloaded);
        var target = Path.Combine(dir, name);
        for (var n = 2; File.Exists(target); n++)
        {
            if (await SameAsync(downloaded, target, ct))
            {
                _saved.Add(new(target, new FileInfo(target).Length, note, AlreadyThere: true));
                return;
            }
            target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
        }
        File.Move(downloaded, target);
        _saved.Add(new(target, new FileInfo(target).Length, note, AlreadyThere: false));
    }

    private static async Task<bool> SameAsync(string a, string b, CancellationToken ct)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        byte[] ha, hb;
        await using (var fa = File.OpenRead(a)) ha = await SHA256.HashDataAsync(fa, ct);
        await using (var fb = File.OpenRead(b)) hb = await SHA256.HashDataAsync(fb, ct);
        return ha.AsSpan().SequenceEqual(hb);
    }

    /// <summary>One file to download: where it goes, its name for progress and problems, and how to fetch it into a staging folder.</summary>
    private sealed record Entry(string Dir, string Label, string Note, Func<string, IProgress<double>?, CancellationToken, Task<string>> Save);

    /// <summary>Reports straight away (no SynchronizationContext hop), so per-file progress keeps its order.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
