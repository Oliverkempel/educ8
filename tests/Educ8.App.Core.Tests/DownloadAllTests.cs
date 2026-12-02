using Educ8.App.Core.ViewModels;
using Educ8.Itslearning.Content;

namespace Educ8.App.Core.Tests;

/// <summary>"Download all" on the Resources tab, folders and plans (course 10 from <see cref="CourseViewModelTests"/>).</summary>
public sealed class DownloadAllTests : IDisposable
{
    private readonly string _picked = Path.Combine(Path.GetTempPath(), "educ8-tests", "download-all-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_picked)) Directory.Delete(_picked, recursive: true);
    }

    private static async Task<DownloadFinished> Run(BulkDownloadViewModel download, DownloadSource? source)
    {
        DownloadFinished? finished = null;
        download.Finished += (_, f) => finished = f;
        await download.StartCommand.ExecuteAsync(source);
        Assert.False(download.IsRunning);
        return finished ?? throw new Xunit.Sdk.XunitException("No result was reported.");
    }

    [Fact]
    public async Task Resources_tab_downloads_the_course_into_a_folder_named_after_it()
    {
        using var h = CourseViewModelTests.Host();
        h.PickFolder.Folder = _picked;
        var course = await CourseViewModelTests.OpenCourse(h);

        var result = await Run(course.Download, course.Resources.DownloadSource);

        var folder = Path.Combine(_picked, CourseDownload.SafeName("Statistics, (E26)", 0));
        Assert.True(File.Exists(Path.Combine(folder, "element-72.pdf")));
        // Week 1 only has a page: left out, so no empty folder either; the hidden folder isn't listed.
        Assert.False(Directory.Exists(Path.Combine(folder, "Week 1")));
        Assert.Equal($"Downloaded 1 file to {Path.GetFileName(folder)} · 1 left out (pages, links, tests)", result.Message);
        Assert.Equal(folder, result.Folder);

        course.Download.OpenFolderCommand.Execute(result.Folder);
        Assert.Equal(folder, h.OpenFile.Opened.Single());

        // Again: the identical file is kept, not duplicated.
        await Run(course.Download, course.Resources.DownloadSource);
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task A_plan_downloads_its_material_into_a_folder_named_after_the_plan()
    {
        using var h = CourseViewModelTests.Host();
        h.PickFolder.Folder = _picked;
        var course = await CourseViewModelTests.OpenCourse(h);
        await course.EnsureLoadedAsync();
        var plan = course.Plans.Items.Single();

        var result = await Run(course.Download, plan.DownloadSource);

        Assert.True(File.Exists(Path.Combine(_picked, "Lecture 10", "element-72.pdf")));
        Assert.StartsWith("Downloaded 1 file to Lecture 10", result.Message);
    }

    [Fact]
    public async Task Plans_without_material_offer_nothing_and_a_cancelled_folder_choice_downloads_nothing()
    {
        using var h = CourseViewModelTests.Host();
        var course = await CourseViewModelTests.OpenCourse(h);
        await course.AllPlans.EnsureLoadedAsync();
        Assert.Null(course.AllPlans.Plans.Single(p => p.Name == "Exam information").DownloadSource);
        Assert.False(course.Download.StartCommand.CanExecute(null));

        h.PickFolder.Folder = null; // cancelled
        var finished = false;
        course.Download.Finished += (_, _) => finished = true;
        await course.Download.StartCommand.ExecuteAsync(course.Resources.DownloadSource);
        Assert.Equal(1, h.PickFolder.Asked);
        Assert.False(finished);
        Assert.Empty(h.Files.Downloads);
    }

    [Fact]
    public async Task Cancelling_stops_the_download_and_keeps_no_partial_file()
    {
        using var h = CourseViewModelTests.Host();
        h.PickFolder.Folder = _picked;
        h.Files.Gate = new TaskCompletionSource();
        var course = await CourseViewModelTests.OpenCourse(h);
        DownloadFinished? finished = null;
        course.Download.Finished += (_, f) => finished = f;

        var running = course.Download.StartCommand.ExecuteAsync(course.Resources.DownloadSource);
        for (var i = 0; i < 200 && h.Files.Downloads.Count == 0; i++) await Task.Delay(10);
        Assert.True(course.Download.IsRunning);
        Assert.False(course.Download.StartCommand.CanExecute(course.Resources.DownloadSource)); // one at a time
        course.Download.StartCancelCommand.Execute(null);
        await running;

        Assert.Equal("Download stopped · 0 files saved", finished!.Message);
        Assert.Null(finished.Folder);
        Assert.False(Directory.Exists(Path.Combine(_picked, CourseDownload.SafeName("Statistics, (E26)", 0))));
    }
}
