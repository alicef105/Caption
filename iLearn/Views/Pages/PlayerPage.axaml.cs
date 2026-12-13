using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using iLearn.Controls;
using iLearn.ViewModels.Pages;
using iLearn.Views.Windows;

namespace iLearn.Views.Pages;

public partial class PlayerPage : UserControl
{
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private PlayerViewModel? _viewModel;
    private MainWindow? _main;
    private TopLevel? _overlayWindow;
    private bool _followSubtitles = true;
    private bool _fullscreen;
    private bool _draggingControl;

    public PlayerPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _idle.Tick += (_, _) =>
        {
            if (Transport.IsPointerOver || _draggingControl || RateSelector.IsDropDownOpen) return;
            _idle.Stop();
            if (_viewModel?.IsPlaying == true) Transport.IsVisible = false;
        };
        VideoOverlay.PointerEntered += (_, _) => RevealControls();
        VideoOverlay.AddHandler(PointerMovedEvent, (_, _) => RevealControls(), RoutingStrategies.Tunnel);
        VideoOverlay.AddHandler(PointerPressedEvent, (_, _) => RevealControls(), RoutingStrategies.Tunnel);
        VideoOverlay.SizeChanged += (_, e) =>
        {
            VolumeSlider.Width = e.NewSize.Width < 550 ? 52 : 82;
            VolumeSlider.IsVisible = e.NewSize.Width >= 490;
        };
        Transport.PointerExited += (_, _) => RevealControls();
        RateSelector.DropDownClosed += (_, _) => RevealControls();
        foreach (var slider in new[] { SeekSlider, VolumeSlider })
        {
            slider.AddHandler(PointerPressedEvent, (_, _) =>
            {
                _draggingControl = true;
                if (slider == SeekSlider) _viewModel?.BeginSeek();
            }, RoutingStrategies.Tunnel);
            slider.AddHandler(PointerReleasedEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, true);
            slider.AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Direct | RoutingStrategies.Bubble, true);
        }
        PlayerColumns.SizeChanged += (_, _) => UpdateLayoutColumns();
        SubtitleList.AddHandler(PointerWheelChangedEvent, (_, _) => _followSubtitles = false, RoutingStrategies.Tunnel);
        SubtitleList.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (args.Pointer.Type == PointerType.Touch || args.Source is Control control &&
                (control is ScrollBar || control.FindAncestorOfType<ScrollBar>() is not null))
                _followSubtitles = false;
        }, RoutingStrategies.Tunnel);
    }

    public PlayerPage(PlayerViewModel viewModel) : this() => DataContext = viewModel;

    private void EndDrag()
    {
        if (!_draggingControl) return;
        _draggingControl = false;
        _viewModel?.EndSeek();
        RevealControls();
    }

    private void RevealControls()
    {
        _idle.Stop();
        Transport.IsVisible = true;
        if (_viewModel?.IsPlaying == true) _idle.Start();
    }

    private void OnLoaded(object? sender, RoutedEventArgs args)
    {
        _viewModel = DataContext as PlayerViewModel;
        if (_viewModel is null) return;
        _main = TopLevel.GetTopLevel(this) as MainWindow;
        // VideoView places its content in a separate top-level window on Windows.
        VideoOverlay.DataContext = _viewModel;
        _overlayWindow = TopLevel.GetTopLevel(VideoOverlay);
        if (_overlayWindow is not null && _overlayWindow != _main)
            _overlayWindow.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _viewModel.PropertyChanged += OnPlayerPropertyChanged;
        _viewModel.PlaybackPrepared += OnPlaybackPrepared;
        BindPlayers();
        Focus();
    }

    private void BindPlayers()
    {
        if (_viewModel is null) return;
        CourseVideo.MediaPlayer = _viewModel.VideoPlayer;
        UpdateLayoutColumns();
        RevealControls();
        FollowCurrentSentence();
        Dispatcher.UIThread.Post(() => _viewModel?.Activate(), DispatcherPriority.Loaded);
    }

    private void OnPlaybackPrepared(object? sender, EventArgs args) => BindPlayers();

    private void OnUnloaded(object? sender, RoutedEventArgs args)
    {
        _idle.Stop();
        if (_overlayWindow is not null && _overlayWindow != _main)
            _overlayWindow.RemoveHandler(KeyDownEvent, OnKeyDown);
        _overlayWindow = null;
        if (_viewModel is null) return;
        _viewModel.PropertyChanged -= OnPlayerPropertyChanged;
        _viewModel.PlaybackPrepared -= OnPlaybackPrepared;
        CourseVideo.MediaPlayer = null;
        _viewModel.Deactivate();
        _main?.SetPlayerFullscreen(false);
        _main = null;
        _viewModel = null;
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(PlayerViewModel.ShowSubtitlePanel):
                UpdateLayoutColumns();
                FollowCurrentSentence();
                break;
            case nameof(PlayerViewModel.VideoPlayer):
                CourseVideo.MediaPlayer = _viewModel?.VideoPlayer;
                break;
            case nameof(PlayerViewModel.IsPlaying):
                RevealControls();
                break;
            case nameof(PlayerViewModel.ActiveSubtitle):
            case nameof(PlayerViewModel.SubtitleQuery):
                FollowCurrentSentence();
                break;
        }
    }

    private void UpdateLayoutColumns()
    {
        if (_viewModel is null) return;
        var show = !_fullscreen && _viewModel.ShowSubtitlePanel;
        var width = Math.Clamp(PlayerColumns.Bounds.Width * 0.28, 298, 390);
        SubtitlePanel.IsVisible = show;
        PlayerColumns.ColumnDefinitions[1].Width = new GridLength(show ? width : 0);
        PlayerColumns.ColumnSpacing = show ? 12 : 0;
    }

    private void FollowCurrentSentence()
    {
        if (!_followSubtitles || !SubtitlePanel.IsVisible || _viewModel?.ActiveParagraph is not { } paragraph ||
            !string.IsNullOrWhiteSpace(_viewModel.SubtitleQuery)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_followSubtitles || !SubtitlePanel.IsVisible || _viewModel?.ActiveParagraph != paragraph ||
                !string.IsNullOrWhiteSpace(_viewModel.SubtitleQuery)) return;
            if (SubtitleList.ContainerFromItem(paragraph) is null)
                SubtitleList.ScrollIntoView(paragraph);
            Dispatcher.UIThread.Post(() =>
            {
                if (_followSubtitles && _viewModel?.ActiveParagraph == paragraph && _viewModel.ActiveSubtitle is { } cue &&
                    string.IsNullOrWhiteSpace(_viewModel.SubtitleQuery))
                    SubtitleList.ContainerFromItem(paragraph)?.GetVisualDescendants()
                        .OfType<SubtitleParagraphText>().FirstOrDefault()?.Follow(cue);
            }, DispatcherPriority.Loaded);
        }, DispatcherPriority.Loaded);
    }

    private void ResumeSubtitleFollow(object? sender, RoutedEventArgs args)
    {
        if (_viewModel is null) return;
        _followSubtitles = true;
        _viewModel.SubtitleQuery = "";
        FollowCurrentSentence();
    }

    private void ToggleCaptions(object? sender, RoutedEventArgs args)
    {
        if (_viewModel is not null) _viewModel.ShowCaptions = !_viewModel.ShowCaptions;
    }

    private void ToggleVideoPlayback(object? sender, TappedEventArgs args)
    {
        VideoOverlay.Focus();
        _viewModel?.TogglePlayCommand.Execute(null);
        args.Handled = true;
    }

    internal void SetFullscreen(bool fullscreen)
    {
        _fullscreen = fullscreen;
        LessonHeader.IsVisible = !fullscreen;
        EnterFullscreen.IsVisible = !fullscreen;
        ExitFullscreen.IsVisible = fullscreen;
        UpdateLayoutColumns();
        FollowCurrentSentence();
        RevealControls();
    }

    private void ToggleFullscreen(object? sender, RoutedEventArgs args) => _main?.SetPlayerFullscreen(!_fullscreen);

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (_viewModel is null || args.Handled) return;
        if (args.KeyModifiers != KeyModifiers.None)
        {
            if (sender == _overlayWindow) _main?.HandleSidebarShortcut(sender, args);
            return;
        }
        if ((sender != _overlayWindow && SearchBox.IsKeyboardFocusWithin) || RateSelector.IsDropDownOpen) return;
        switch (args.Key)
        {
            case Key.Space: _viewModel.TogglePlayCommand.Execute(null); break;
            case Key.Left: _viewModel.SkipBackCommand.Execute(null); break;
            case Key.Right: _viewModel.SkipForwardCommand.Execute(null); break;
            case Key.M: _viewModel.ToggleMuteCommand.Execute(null); break;
            case Key.F: _main?.SetPlayerFullscreen(!_fullscreen); break;
            case Key.Escape:
                if (_fullscreen) _main?.SetPlayerFullscreen(false);
                else _viewModel.BackCommand.Execute(null);
                break;
            default: return;
        }
        args.Handled = true;
        RevealControls();
    }
}
