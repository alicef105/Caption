using iLearn.Services;
using LibVLCSharp.Shared;

namespace iLearn.Audio;

internal sealed class AudioVideoSyncService : IDisposable
{
    private readonly LibVLC _vlc;
    private readonly NativeMediaPlayback _audio;
    private readonly NativeMediaPlayback _video;
    private AudioMetadata? _metadata;
    private long? _pendingVideoSeek;
    private long _lastVideoCheck;
    private long _lastVideoSeek;
    private long _videoOpenedAt;
    private int _driftCount;
    private bool _wasBuffering;

    public AudioVideoSyncService()
    {
        Core.Initialize();
        _vlc = new LibVLC("--no-video-title-show", "--no-osd");
        _audio = new NativeMediaPlayback(_vlc);
        _video = new NativeMediaPlayback(_vlc);
    }

    public MediaPlayer VideoPlayer => _video.Player;
    public bool HasAudio => _audio.HasMedia;
    public bool AudioEnded => _audio.State == VLCState.Ended;
    public bool AudioFailed => HasAudio && _audio.State == VLCState.Error;
    public double AudioTime => (AudioEnded ? _audio.Length : _audio.Time) / 1000d;
    public bool VideoFailed => _video.HasMedia && (_video.State is VLCState.Error or VLCState.Ended ||
        _video.IsOpening && Environment.TickCount64 - _videoOpenedAt > 20_000);
    public bool VideoBuffering => _video.HasMedia && (_video.IsOpening ||
        _video.State is VLCState.Opening or VLCState.Buffering);

    public bool OpenVideo(string url, AudioMetadata metadata, double position, bool playing)
    {
        _metadata = metadata;
        _pendingVideoSeek = null;
        _driftCount = 0;
        _wasBuffering = false;
        _videoOpenedAt = Environment.TickCount64;
        return _video.Open(url, CourseTime(position), playing, noAudio: true);
    }

    public bool PlayAudio(string path, double position)
    {
        if (!_audio.HasMedia || AudioEnded || AudioFailed)
        {
            if (!_audio.Open(path, Milliseconds(position), true, audioOnly: true)) return false;
        }
        else
        {
            _audio.Seek(Milliseconds(position));
            _audio.Pause(false);
        }
        Seek(position);
        _video.Pause(false);
        return true;
    }

    public void Pause()
    {
        _audio.Pause(true);
        _video.Pause(true);
    }

    public void Seek(double seconds)
    {
        _audio.Seek(Milliseconds(seconds));
        _pendingVideoSeek = CourseTime(seconds);
        FlushSeek();
    }

    public void SetRate(double rate)
    {
        _audio.SetSettings(rate, 100, false);
        _video.SetSettings(rate, 0, true);
    }

    public void Tick(double position, bool playing)
    {
        _audio.Tick();
        _video.Tick();
        if (!_video.HasMedia) return;
        FlushSeek();
        var now = Environment.TickCount64;
        if (now - _lastVideoCheck < 250) return;
        _lastVideoCheck = now;
        var buffering = VideoBuffering;
        if (!buffering && !_video.IsSeeking && _pendingVideoSeek is null && (playing || _wasBuffering))
        {
            var expected = CourseTime(position);
            var drift = Math.Abs(_video.Time - expected);
            _driftCount = drift >= 150 ? _driftCount + 1 : 0;
            if (_wasBuffering || drift > 500 || _driftCount >= 3)
            {
                _pendingVideoSeek = expected;
                FlushSeek();
            }
        }
        _wasBuffering = buffering;
    }

    private void FlushSeek()
    {
        var now = Environment.TickCount64;
        if (_pendingVideoSeek is not { } target || now - _lastVideoSeek < 180 || !_video.HasMedia) return;
        _video.Seek(target);
        _pendingVideoSeek = null;
        _lastVideoSeek = now;
        _driftCount = 0;
    }

    private long CourseTime(double seconds) => Milliseconds(_metadata?.ToCourseTime(seconds) ?? seconds);
    private static long Milliseconds(double seconds) => (long)(seconds * 1000);

    public void ClearVideo() => _video.Clear();

    public void Dispose()
    {
        _audio.Dispose();
        _video.Dispose();
        _vlc.Dispose();
    }
}
