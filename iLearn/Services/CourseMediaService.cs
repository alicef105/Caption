using LibVLCSharp.Shared;

namespace iLearn.Services;

public sealed record CourseMedia(string? Hdmi, string? Teacher, string? Title, string? Audio, string? Subtitle = null);

public sealed class CourseMediaService(ILearnApiService api)
{
    public async Task<CourseMedia> GetAsync(string resourceId, CancellationToken token)
    {
        var info = await api.GetVideoInfoAsync(resourceId, token);
        return new CourseMedia(OnlineUrl(info.GetVideo("HDMI")?.VideoPath),
            OnlineUrl(info.GetVideo("teacher")?.VideoPath), info.ResourceName, OnlineUrl(info.AudioPath), OnlineUrl(info.PhaseUrl));
    }

    public static Media CreateMedia(LibVLC vlc, string source, bool mute = false, bool audioOnly = false)
    {
        var uri = Uri.TryCreate(source, UriKind.Absolute, out var parsed) ? parsed : new Uri(Path.GetFullPath(source));
        var media = new Media(vlc, uri);
        if (!uri.IsFile)
        {
            media.AddOption(":network-caching=1000");
            media.AddOption(":http-referrer=https://ilearnres.jlu.edu.cn/");
        }
        if (mute) media.AddOption(":no-audio");
        if (audioOnly) media.AddOption(":no-video");
        return media;
    }

    private static string? OnlineUrl(string? source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? source : null;
}
