using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using iLearn.Audio;
using System.ComponentModel;

namespace iLearn.Views.Pages;

public partial class AudioWorkspacePage : UserControl
{
    private bool _loaded;
    private bool _previewExpanded;
    private int _tab;
    private bool _showLibrary = true;
    private bool _showCuts = true;
    private int _widthMode = -1;

    public AudioWorkspacePage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loaded = true;
            if (DataContext is AudioWorkspaceViewModel model)
            {
                model.PropertyChanged += OnWorkspaceChanged;
                PreviewVideo.MediaPlayer = model.PreviewPlayer;
                UpdatePreviewRow(model);
            }
            UpdateEditor();
            if (_tab == 0) Focus();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            if (DataContext is AudioWorkspaceViewModel model)
            {
                model.PropertyChanged -= OnWorkspaceChanged;
                PreviewVideo.MediaPlayer = null;
                model.CancelOpeningPlayer();
                model.DeactivateEditor();
            }
        };
        SizeChanged += (_, _) => AdjustLayout();
        Waveform.BoundaryMoved += (from, to) => (DataContext as AudioWorkspaceViewModel)?.MoveBoundary(from, to);
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        Waveform.ScrubStarted += (_, _) => (DataContext as AudioWorkspaceViewModel)?.BeginScrub();
        Waveform.ScrubEnded += (_, _) => (DataContext as AudioWorkspaceViewModel)?.EndScrub();
        AudioSeekSlider.AddHandler(PointerPressedEvent, (_, _) => (DataContext as AudioWorkspaceViewModel)?.BeginScrub(), RoutingStrategies.Tunnel);
        AudioSeekSlider.AddHandler(PointerReleasedEvent, (_, _) => (DataContext as AudioWorkspaceViewModel)?.EndScrub(), RoutingStrategies.Tunnel);
        AudioSeekSlider.PointerCaptureLost += (_, _) => (DataContext as AudioWorkspaceViewModel)?.EndScrub();
    }
    public AudioWorkspacePage(AudioWorkspaceViewModel model) : this()
    {
        DataContext = model;
    }
    public void ShowTab(int index)
    {
        _tab = index;
        WorkspaceStatus.IsVisible = index != 2;
        EditorPanel.IsVisible = index == 0;
        SpeechPanel.IsVisible = index == 1;
        ApiPanel.IsVisible = index == 2;
        ToolsPanel.IsVisible = index == 3;
        if (DataContext is not AudioWorkspaceViewModel model) return;
        if (index == 2) RecognitionTabs.SelectedIndex = model.SelectedProvider?.SettingsTab ?? 0;
        model.RefreshSpeech();
        if (index == 0) model.Refresh();
    }

    private void ToggleLibrary(object? sender, RoutedEventArgs args)
    {
        _showLibrary = !_showLibrary;
        if (_showLibrary && _widthMode < 2) _showCuts = false;
        AdjustLayout();
    }
    private void ToggleCuts(object? sender, RoutedEventArgs args)
    {
        _showCuts = !_showCuts;
        if (_showCuts && _widthMode < 2) _showLibrary = false;
        AdjustLayout();
    }
    private void PlayRange(object? sender, TappedEventArgs e)
    {
        if (DataContext is AudioWorkspaceViewModel model) model.PlaySelectionCommand.Execute(null);
    }
    private void AdjustLayout()
    {
        int mode = Bounds.Width >= 1100 ? 2 : Bounds.Width >= 825 ? 1 : 0;
        if (mode != _widthMode)
        {
            _widthMode = mode;
            _showLibrary = mode != 0;
            _showCuts = mode == 2;
        }
        LibraryPane.IsVisible = !_previewExpanded && _showLibrary;
        CutsPane.IsVisible = !_previewExpanded && _showCuts;
        var single = mode == 0 && (LibraryPane.IsVisible || CutsPane.IsVisible);
        EditorLayout.IsVisible = !single;
        WorkspaceLayout.ColumnDefinitions[0].Width = single && LibraryPane.IsVisible ? GridLength.Star : new GridLength(LibraryPane.IsVisible ? 224 : 0);
        WorkspaceLayout.ColumnDefinitions[1].Width = single ? new GridLength(0) : GridLength.Star;
        WorkspaceLayout.ColumnDefinitions[2].Width = single && CutsPane.IsVisible ? GridLength.Star : new GridLength(CutsPane.IsVisible ? 255 : 0);
        if (DataContext is AudioWorkspaceViewModel model) UpdatePreviewRow(model);
    }

    private void UpdateEditor()
    {
        if (!_loaded || DataContext is not AudioWorkspaceViewModel model) return;
        if (_tab is 0 or 1) model.EditorTab = _tab;
        if (_tab == 0) model.ActivateEditor();
        else model.DeactivateEditor();
    }

    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not AudioWorkspaceViewModel model) return;
        if (args.PropertyName == nameof(AudioWorkspaceViewModel.PreviewPlayer))
            PreviewVideo.MediaPlayer = model.PreviewPlayer;
        if (args.PropertyName == nameof(AudioWorkspaceViewModel.ShowPreviewVideo))
        {
            UpdatePreviewRow(model);
            if (!model.ShowPreviewVideo && _previewExpanded) SetPreviewExpanded(false);
        }
    }

    private void UpdatePreviewRow(AudioWorkspaceViewModel model)
    {
        var video = model.ShowPreviewVideo;
        EditorLayout.RowDefinitions[1].Height = video ? GridLength.Star : new GridLength(0);
        EditorLayout.RowDefinitions[3].Height = video ? GridLength.Auto : GridLength.Star;
        Waveform.Height = video ? _previewExpanded ? 38 : Bounds.Height < 570 ? 54 : 78 : double.NaN;
    }

    private void TogglePreviewSize(object? sender, RoutedEventArgs args) => SetPreviewExpanded(!_previewExpanded);

    private void SetPreviewExpanded(bool expanded)
    {
        _previewExpanded = expanded;
        EditActions.IsVisible = !expanded;
        AdjustLayout();
        PreviewSizeButton.Content = expanded ? "恢复裁剪布局" : "放大预览";
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (_tab != 0 || DataContext is not AudioWorkspaceViewModel model ||
            args.Source is TextBox or NumericUpDown or ComboBox ||
            args.Source is Button && args.Key == Key.Space) return;
        switch (args.Key)
        {
            case Key.S: model.SplitCommand.Execute(null); break;
            case Key.Delete: model.SkipCommand.Execute(null); break;
            case Key.Z when args.KeyModifiers.HasFlag(KeyModifiers.Control): model.UndoCommand.Execute(null); break;
            case Key.Space: model.TogglePlayCommand.Execute(null); break;
            case Key.Left: model.MovePosition(model.Position - 5); break;
            case Key.Right: model.MovePosition(model.Position + 5); break;
            case Key.I: model.SetStartCommand.Execute(null); break;
            case Key.O: model.SetEndCommand.Execute(null); break;
            default: return;
        }
        args.Handled = true;
    }
    private async void ImportAudio(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AudioWorkspaceViewModel model || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入音频", AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("音频") { Patterns = ["*.mp3", "*.wav", "*.m4a", "*.flac", "*.aac", "*.ogg"] }]
            });
            await model.ImportAsync(files.Select(file => file.TryGetLocalPath()).OfType<string>());
        }
        catch (Exception ex) { model.Status = ex.Message; }
    }
    private void RecognizeSelected(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AudioWorkspaceViewModel model) return;
        try { model.RecognizeBatch(AudioList.SelectedItems?.OfType<AudioEntry>().ToArray() ?? []); }
        catch (Exception ex) { model.Status = ex.Message; }
    }
}
