using Educ8.App.Core.ViewModels;
using Educ8.App.Gtk.Ui;
using Gtk;

namespace Educ8.App.Gtk.Views;

/// <summary>
/// "Download all" on a page: a button that starts it, and on the page a banner (status and Cancel) with a progress line while it
/// runs, then a toast with "Open folder".
/// </summary>
internal static class DownloadAll
{
    /// <summary>A flat icon button that downloads <paramref name="source"/> (asks for a folder first). Disabled while one runs.</summary>
    public static Button Button(BulkDownloadViewModel vm, Func<DownloadSource?> source)
    {
        var button = Widgets.IconButton(Icons.Name(vm.Icon), vm.ButtonText);
        button.AddCssClass("flat");
        button.SetValign(Align.Center);
        Bind.Command(button, vm.StartCommand, () => source());
        return button;
    }

    /// <summary>
    /// Adds the banner and progress line under <paramref name="toolbar"/>'s header and shows <paramref name="content"/> in a toast
    /// overlay for the result.
    /// </summary>
    public static void Attach(Adw.ToolbarView toolbar, Widget content, BulkDownloadViewModel vm)
    {
        var banner = Adw.Banner.New("");
        banner.SetButtonLabel(vm.CancelText);
        banner.OnButtonClicked += (_, _) => vm.StartCancelCommand.Execute(null);
        var progress = ProgressBar.New();
        progress.SetVisible(false);
        Bind.Property(vm, () =>
        {
            banner.SetTitle(vm.StatusText);
            banner.SetRevealed(vm.IsRunning);
            progress.SetVisible(vm.IsRunning && vm.Fraction is not null);
            progress.SetFraction(vm.Fraction ?? 0);
        }, nameof(BulkDownloadViewModel.IsRunning), nameof(BulkDownloadViewModel.StatusText), nameof(BulkDownloadViewModel.Fraction));
        toolbar.AddTopBar(Widgets.VBox(0, banner, progress));

        var toasts = Adw.ToastOverlay.New();
        toasts.SetChild(content);
        vm.Finished += (_, result) =>
        {
            var toast = Adw.Toast.New(result.Message);
            if (result.Folder is { } folder)
            {
                toast.SetButtonLabel(vm.OpenFolderText);
                toast.OnButtonClicked += (_, _) => vm.OpenFolderCommand.Execute(folder);
            }
            toasts.AddToast(toast);
        };
        toolbar.SetContent(toasts);
    }
}
