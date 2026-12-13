using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using iLearn.ViewModels.Pages;

namespace iLearn.Views.Pages;

public partial class SettingPage : UserControl
{
    public SettingPage()
    {
        InitializeComponent();
    }

    public SettingPage(SettingViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    private async void PickDownloadFolder(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not SettingViewModel model || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择音频保存目录", AllowMultiple = false
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                model.DownloadPath = path;
                model.SaveDownloadPathCommand.Execute(null);
            }
        }
        catch (Exception ex) { model.ReportFolderError(ex); }
    }
}
