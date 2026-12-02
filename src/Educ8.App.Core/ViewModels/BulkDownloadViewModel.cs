using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Educ8.App.Core.Presentation;
using Educ8.App.Core.Resources;
using Educ8.App.Core.Services;
using Educ8.Itslearning.Content;
using Educ8.Itslearning.Http;

namespace Educ8.App.Core.ViewModels;

/// <summary>
/// What "Download all" downloads: <see cref="Name"/> names the new folder inside the one the user picks; <see cref="Add"/> adds
/// the material to the download (a folder recursively, a plan's material, …) into the folder it's given.
/// </summary>
public sealed record DownloadSource(string Name, Func<CourseDownload, string, CancellationToken, Task> Add);

/// <summary>The result of a "Download all": a line for a toast, and the folder to offer opening (null when nothing was saved).</summary>
public sealed record DownloadFinished(string Message, string? Folder);

/// <summary>Creates <see cref="BulkDownloadViewModel"/>s: one per page that offers "Download all".</summary>
public sealed class BulkDownloads(Func<ItslearningClient> client, ICourseFileSource files, LearningToolContentReader content, IOpenFile openFile,
    IPickFolder? pickFolder = null)
{
    public BulkDownloadViewModel Create() => new(client, files, content, openFile, pickFolder);
}

/// <summary>
/// "Download all": asks for a folder, creates a folder named after the source in it, and downloads the source's files there
/// with the shared <see cref="CourseDownload"/> (itslearning's folders mirrored, nothing overwritten). Pages, links, tests and
/// the like aren't files and are left out. One download at a time per view model; <c>StartCancelCommand</c> stops it.
/// </summary>
public sealed partial class BulkDownloadViewModel : ObservableObject
{
    private readonly Func<ItslearningClient> _client;
    private readonly ICourseFileSource _files;
    private readonly LearningToolContentReader _content;
    private readonly IOpenFile _openFile;
    private readonly IPickFolder? _pickFolder;

    internal BulkDownloadViewModel(Func<ItslearningClient> client, ICourseFileSource files, LearningToolContentReader content, IOpenFile openFile,
        IPickFolder? pickFolder)
    {
        _client = client;
        _files = files;
        _content = content;
        _openFile = openFile;
        _pickFolder = pickFolder;
    }

    /// <summary>Raised when a download ends (done, stopped or failed), for a toast with "Open folder".</summary>
    public event EventHandler<DownloadFinished>? Finished;

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    /// <summary>How far the download got (0–1); null while finding the files.</summary>
    [ObservableProperty]
    public partial double? Fraction { get; private set; }

    /// <summary>"Finding files…", then "Downloading 3 of 12 files".</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = "";

    public string ButtonText => Strings.DownloadAll;
    public AppIcon Icon => AppIcon.DownloadAll;
    public string CancelText => Strings.CancelDownload;
    public string OpenFolderText => Strings.OpenFolder;

    private bool CanStart(DownloadSource? source) => source is not null && _pickFolder is not null;

    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanStart))]
    private async Task StartAsync(DownloadSource? source, CancellationToken ct)
    {
        if (source is null || _pickFolder is null) return;
        var picked = await _pickFolder.PickFolderAsync(Strings.DownloadChooseFolder, ct);
        if (string.IsNullOrEmpty(picked)) return;
        var dir = Path.Combine(picked, CourseDownload.SafeName(source.Name, 0));
        var download = new CourseDownload(_client(), _files, _content, picked);
        IsRunning = true;
        Fraction = null;
        StatusText = Strings.DownloadFinding;
        DownloadFinished result;
        try
        {
            await source.Add(download, dir, ct);
            var total = download.Planned;
            await download.RunAsync(new Progress<CourseDownloadProgress>(p =>
            {
                if (!IsRunning) return; // a late report after the end
                Fraction = p.Fraction;
                StatusText = string.Format(CultureInfo.CurrentCulture, Strings.DownloadProgress, Math.Min(p.Done + 1, p.Total), p.Total);
            }), ct);
            result = Summary(download, dir, total);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new(string.Format(CultureInfo.CurrentCulture, Strings.DownloadStopped, download.Saved.Count), download.Saved.Count > 0 ? dir : null);
        }
        catch (Exception e)
        {
            result = new(string.Format(CultureInfo.CurrentCulture, Strings.DownloadFailed, Texts.Error(e)), download.Saved.Count > 0 ? dir : null);
        }
        finally
        {
            IsRunning = false;
            Fraction = null;
            StatusText = "";
        }
        Finished?.Invoke(this, result);
    }

    /// <summary>Opens a downloaded folder in the file manager.</summary>
    [RelayCommand]
    private void OpenFolder(string? folder)
    {
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) _openFile.Open(folder);
    }

    /// <summary>"Downloaded 12 files to Week 3 · 2 left out (pages, links, tests) · 1 failed".</summary>
    internal static DownloadFinished Summary(CourseDownload download, string dir, int planned)
    {
        var saved = download.Saved.Count;
        var parts = new List<string>();
        if (saved > 0)
            parts.Add(string.Format(CultureInfo.CurrentCulture, saved == 1 ? Strings.DownloadDoneOne : Strings.DownloadDone, saved, Path.GetFileName(dir)));
        else if (planned == 0 && download.Failed.Count == 0) parts.Add(Strings.DownloadNothing);
        if (download.Skipped.Count > 0) parts.Add(string.Format(CultureInfo.CurrentCulture, Strings.DownloadLeftOut, download.Skipped.Count));
        if (download.Failed.Count > 0)
            parts.Add(saved == 0 && planned == 0
                ? string.Format(CultureInfo.CurrentCulture, Strings.DownloadFailed, download.Failed[0].Message)
                : string.Format(CultureInfo.CurrentCulture, Strings.DownloadSomeFailed, download.Failed.Count));
        return new(string.Join(" · ", parts), saved > 0 ? dir : null);
    }
}
