using LibVLCSharp.Shared;

namespace iLearn.Services;

internal sealed class NativeMediaPlayback(LibVLC vlc) : IDisposable
{
    private Media? _media;
    private long? _seekTarget;
    private long _seekStarted;
    private bool _seekIssued;
    private bool _priming;
    private bool _playAfterSeek;
    private bool _muted;
    private int _volume = 100;
    private float _rate = 1;

    public MediaPlayer Player { get; } = new(vlc) { EnableKeyInput = false, EnableMouseInput = false };
    public bool HasMedia => _media is not null;
    public bool IsSeeking => _seekTarget.HasValue;
    public bool IsOpening => _priming;
    public long Time => _seekTarget ?? Math.Max(0, Player.Time);
    public long Length => Math.Max(0, Player.Length);
    public VLCState State => Player.State;

    public bool Open(string source, long time, bool play, bool noAudio = false, bool audioOnly = false)
    {
        Clear();
        _media = CourseMediaService.CreateMedia(vlc, source, noAudio, audioOnly);
        _seekTarget = time;
        _priming = true;
        _seekStarted = Environment.TickCount64;
        _playAfterSeek = play;
        Player.Mute = true;
        if (!Player.Play(_media))
        {
            Clear();
            return false;
        }
        ApplySettings();
        return true;
    }

    public void SetSettings(double rate, int volume, bool mute)
    {
        _rate = (float)rate;
        _volume = volume;
        _muted = mute;
        if (HasMedia) ApplySettings();
    }

    private void ApplySettings()
    {
        if (Player.Volume != _volume) Player.Volume = _volume;
        var muted = _muted || _priming;
        if (Player.Mute != muted) Player.Mute = muted;
        if (Math.Abs(Player.Rate - _rate) > 0.01f) Player.SetRate(_rate);
    }

    public void Pause(bool pause)
    {
        _playAfterSeek = !pause;
        if (!_priming && HasMedia) Player.SetPause(pause);
    }

    public void Seek(long time)
    {
        if (!HasMedia) return;
        if (_priming)
        {
            if (_seekTarget == time) return;
            _seekTarget = time;
            _seekIssued = false;
            return;
        }
        if (!Player.IsSeekable) return;
        _seekTarget = Length > 0 ? Math.Min(time, Length) : time;
        _seekStarted = Environment.TickCount64;
        _seekIssued = true;
        Player.Time = _seekTarget.Value;
    }

    public void Tick()
    {
        if (!HasMedia || !IsSeeking) return;
        var target = _seekTarget!.Value;
        var elapsed = Environment.TickCount64 - _seekStarted;
        if (!_priming)
        {
            if (Math.Abs(Player.Time - target) <= 200 || elapsed > 700)
            {
                _seekTarget = null;
                _seekIssued = false;
            }
            return;
        }
        if (State is not (VLCState.Playing or VLCState.Paused)) return;
        if (Length > 0) target = Math.Min(target, Length);
        if (target > 0 && !_seekIssued && Player.IsSeekable)
        {
            Player.Time = target;
            _seekIssued = true;
            _seekStarted = Environment.TickCount64;
            ApplySettings();
            return;
        }
        if (target > 0 && Math.Abs(Player.Time - target) > 300 && elapsed < 3500) return;
        _seekTarget = null;
        _seekIssued = false;
        _priming = false;
        Player.SetPause(!_playAfterSeek);
        ApplySettings();
    }

    public void Clear()
    {
        if (_media is null) return;
        Player.Stop();
        Player.Media = null;
        _media.Dispose();
        _media = null;
        _seekTarget = null;
        _seekIssued = false;
        _priming = false;
    }

    public void Dispose()
    {
        Clear();
        Player.Dispose();
    }
}
