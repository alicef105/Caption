using Avalonia.Controls;
using iLearn.Audio;
namespace iLearn.Views.Pages;
public partial class AudioDownloadPage : UserControl
{
    private void ReplaceAudio(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { DataContext: CourseAudioLesson row } && DataContext is AudioDownloadViewModel model)
            model.ReplaceCommand.Execute(row);
    }
    public AudioDownloadPage() { InitializeComponent(); }
    public AudioDownloadPage(AudioDownloadViewModel model) : this()
    {
        DataContext = model;
        Loaded += (_, _) => model.RefreshPlaybackOptions();
        Unloaded += (_, _) => model.CancelOpeningPlayer();
    }
}
