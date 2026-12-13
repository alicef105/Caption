using System.Text.RegularExpressions;

namespace iLearn.Services;

internal static class AppLog
{
    private static readonly object Gate = new();

    public static string DirectoryPath => Path.Combine(
        Models.AppConfig.DataDirectory, "logs");

    public static void Write(string message, Exception? exception = null)
    {
        try
        {
            var detail = exception is null ? message : $"{message}{Environment.NewLine}{exception}";
            // Login URLs can contain passwords and tickets. Keep only the endpoint path.
            detail = Regex.Replace(detail, @"https?://[^\s<>""']+", match => Endpoint(match.Value));
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                File.AppendAllText(Path.Combine(DirectoryPath, $"Caption-{DateTime.Now:yyyyMMdd}.log"),
                    $"[{DateTimeOffset.Now:O}] {detail}{Environment.NewLine}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Unable to write diagnostic log: {error.GetType().Name}");
        }
    }

    public static string Endpoint(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : "(none)";
}

internal sealed class LoginHttpLoggingHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var endpoint = AppLog.Endpoint(request.RequestUri?.AbsoluteUri);
        if (endpoint.EndsWith("/checkQRCodeScan", StringComparison.Ordinal))
            return await base.SendAsync(request, cancellationToken);
        var started = System.Diagnostics.Stopwatch.StartNew();
        AppLog.Write($"HTTP start {request.Method} {endpoint}");
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            AppLog.Write($"HTTP end {request.Method} {endpoint}: status={(int)response.StatusCode}; " +
                $"elapsedMs={started.ElapsedMilliseconds}; final={AppLog.Endpoint(response.RequestMessage?.RequestUri?.AbsoluteUri)}; " +
                $"redirect={AppLog.Endpoint(response.Headers.Location?.ToString())}; type={response.Content.Headers.ContentType?.MediaType}");
            return response;
        }
        catch (Exception exception)
        {
            AppLog.Write($"HTTP failed {request.Method} {endpoint}; elapsedMs={started.ElapsedMilliseconds}", exception);
            throw;
        }
    }
}
