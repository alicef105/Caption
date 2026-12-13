using HtmlAgilityPack;
using iLearn.Helpers;
using iLearn.Helpers.Extensions;
using iLearn.Models;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace iLearn.Services
{
    public enum LoginStepResult
    {
        Success,
        NeedWechatCode,
        WrongPassword,
        Failed
    }

    public enum QrLoginStatus { Waiting, ConfirmationReceived, Failed }

    public class ILearnApiService
    {
        private HttpClient _httpClient = null!;
        private HttpClient _noRedirectClient = null!;
        private CookieContainer _cookieContainer = null!;

        public bool Logined { get; private set; } = false;
        public event EventHandler? SessionExpired;
        private int _sessionExpired;

        private string? _pendingLt;
        private string? _pendingExecution;
        private string? _pendingEventId;
        private string? _pendingUsername;
        private string? _pendingPassword;

        private const string CAS_BASE = "https://cas.jlu.edu.cn/tpass";
        private const string CAS_SERVICE = "https://jwcidentity.jlu.edu.cn/iplat-pass-jlu/thirdLogin/jlu/login";
        private const string ILEARN_CAS = "https://ilearn.jlu.edu.cn/cas-server";
        private const string ILEARN_IPLAT = "https://ilearn.jlu.edu.cn/iplat";
        private const string ILEARNTEC = "https://ilearntec.jlu.edu.cn";
        private const string ILEARNTEC_SERVICE = $"{ILEARNTEC}/";

        private void Init()
        {
            _httpClient?.Dispose();
            _noRedirectClient?.Dispose();
            ClearPendingState();
            Interlocked.Exchange(ref _sessionExpired, 0);
            _cookieContainer = new CookieContainer();

            var handler = new HttpClientHandler()
            {
                CookieContainer = _cookieContainer,
                UseCookies = true,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = CreateClient(handler);

            var noRedirectHandler = new HttpClientHandler()
            {
                CookieContainer = _cookieContainer,
                UseCookies = true,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _noRedirectClient = CreateClient(noRedirectHandler);
        }

        private static HttpClient CreateClient(HttpMessageHandler handler)
        {
            var client = new HttpClient(new LoginHttpLoggingHandler(handler)) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Add("Accept", "*/*");
            client.DefaultRequestHeaders.Add("Accept-Charset", "*");
            client.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            return client;
        }

        // ── Step 1: 提交账号密码 ──

        public async Task<(string Id, string Url)> BeginQrLoginAsync(CancellationToken token)
        {
            Init();
            Logined = false;
            using var page = await _httpClient.GetAsync($"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}", token);
            page.EnsureSuccessStatusCode();
            var id = Guid.NewGuid().ToString();
            var service = Uri.EscapeDataString(CAS_SERVICE);
            service = service[..Math.Min(100, service.Length)];
            return (id, $"{CAS_BASE}/qyQrLogin?uuid={id}&service={service}");
        }

        public async Task<QrLoginStatus> PollQrLoginAsync(string id, CancellationToken token)
        {
            var client = _httpClient;
            var loginUrl = $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}";
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{CAS_BASE}/checkQRCodeScan?random={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&uuid={Uri.EscapeDataString(id)}");
            request.Headers.Referrer = new Uri(loginUrl);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return QrLoginStatus.Failed;
            var body = await response.Content.ReadAsStringAsync(token);
            // The website treats an empty response as pending and reloads on a JSON response.
            if (string.IsNullOrWhiteSpace(body)) return QrLoginStatus.Waiting;
            try { using var result = JsonDocument.Parse(body); }
            catch (JsonException) { return QrLoginStatus.Failed; }
            return QrLoginStatus.ConfirmationReceived;
        }

        public async Task<bool> CompleteQrLoginAsync(CancellationToken token)
        {
            var loginUrl = $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}";
            token.ThrowIfCancellationRequested();
            using var relay = await _httpClient.GetAsync(loginUrl, token);
            relay.EnsureSuccessStatusCode();
            return await CompleteLoginFromJwcRelayPageAsync(await relay.Content.ReadAsStringAsync(token), token);
        }

        public virtual async Task<LoginStepResult> LoginStep1Async(string username, string password)
        {
            AppLog.Write("Login step 1 started");
            if (Logined) return LoginStepResult.Success;

            Init();

            var casLoginUrl = $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}";
            var casPageResp = await _httpClient.GetWithRetryAsync(casLoginUrl);
            casPageResp.EnsureSuccessStatusCode();

            var casDoc = new HtmlDocument();
            casDoc.LoadHtml(await casPageResp.Content.ReadAsStringAsync());

            var lt = GetAttributeValueOrNull(casDoc.DocumentNode.SelectSingleNode("//input[@name='lt']"), "value");
            var execution = GetAttributeValueOrNull(casDoc.DocumentNode.SelectSingleNode("//input[@name='execution']"), "value");
            AppLog.Write($"CAS form: ltPresent={!string.IsNullOrEmpty(lt)}; executionPresent={!string.IsNullOrEmpty(execution)}");

            if (string.IsNullOrEmpty(lt) || string.IsNullOrEmpty(execution))
                return LoginStepResult.Failed;

            var rsa = DesEncryption.StrEnc(username + password + lt, "1", "2", "3");
            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("rsa", rsa),
                new KeyValuePair<string, string>("ul", username.Length.ToString()),
                new KeyValuePair<string, string>("pl", password.Length.ToString()),
                new KeyValuePair<string, string>("sl", "0"),
                new KeyValuePair<string, string>("lt", lt),
                new KeyValuePair<string, string>("execution", execution),
                new KeyValuePair<string, string>("_eventId", "submit")
            });

            var loginResp = await _httpClient.PostAsync(
                $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}", form);

            var responseHtml = await loginResp.Content.ReadAsStringAsync();
            loginResp.EnsureSuccessStatusCode();

            var loginResult = LoginResponseClassifier.Classify(responseHtml);
            AppLog.Write($"CAS login response classified as {loginResult}; length={responseHtml.Length}");
            if (loginResult == LoginStepResult.Success)
                return await CompleteLoginFromJwcRelayPageAsync(responseHtml)
                    ? LoginStepResult.Success
                    : LoginStepResult.Failed;

            if (loginResult != LoginStepResult.NeedWechatCode)
                return loginResult;

            var recheckDoc = new HtmlDocument();
            recheckDoc.LoadHtml(responseHtml);

            _pendingUsername = username;
            _pendingPassword = password;
            _pendingLt = GetAttributeValueOrNull(recheckDoc.DocumentNode.SelectSingleNode("//input[@name='lt']"), "value") ?? lt;
            _pendingExecution = GetAttributeValueOrNull(recheckDoc.DocumentNode.SelectSingleNode("//input[@name='execution']"), "value") ?? "e1s2";
            _pendingEventId = GetAttributeValueOrNull(recheckDoc.DocumentNode.SelectSingleNode("//input[@name='_eventId']"), "value") ?? "submit";

            return LoginStepResult.NeedWechatCode;
        }

        // ── 获取图形验证码 ──

        public virtual async Task<byte[]> GetCasCaptchaBytesAsync()
        {
            AppLog.Write("Image captcha requested");
            var resp = await _httpClient.GetAsync(
                $"{CAS_BASE}/code?{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync();
        }

        // ── 请求微信验证码 ──

        public enum WechatCodeRequestResult
        {
            Success,
            CaptchaError,
            TooFrequent,
            SessionExpired,
            Failed
        }

        public virtual async Task<WechatCodeRequestResult> RequestWechatCodeAsync(string imageCaptcha)
        {
            var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _cookieContainer.Add(
                new Uri($"{CAS_BASE}/"),
                new Cookie("recheck_djsendtime", (time + 120000).ToString()));

            var req = new HttpRequestMessage(HttpMethod.Get,
                $"{CAS_BASE}/recheckcode?code={Uri.EscapeDataString(imageCaptcha)}&t={time}");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Referer", $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}");

            var resp = await _httpClient.SendAsync(req);
            resp.EnsureSuccessStatusCode();

            var resultCookie = _cookieContainer.GetCookies(new Uri($"{CAS_BASE}/recheckcode"))["recheck_mobile_error_info"];
            AppLog.Write($"Wechat code request result: {resultCookie?.Value ?? "missing result cookie"}");
            if (resultCookie == null)
                return WechatCodeRequestResult.Failed;

            return resultCookie.Value switch
            {
                "success" => WechatCodeRequestResult.Success,
                "img_code_error" => WechatCodeRequestResult.CaptchaError,
                "get_times_more" => WechatCodeRequestResult.TooFrequent,
                "get_session_error" => WechatCodeRequestResult.SessionExpired,
                _ => WechatCodeRequestResult.Failed
            };
        }

        // ── Step 2: 提交验证码完成二次认证 ──

        public virtual async Task<LoginStepResult> LoginStep2Async(string imageCaptcha, string wechatCode)
        {
            AppLog.Write($"Login step 2 started; pendingStatePresent={_pendingLt is not null && _pendingUsername is not null && _pendingPassword is not null}");
            if (_pendingLt == null || _pendingUsername == null || _pendingPassword == null)
                return LoginStepResult.Failed;

            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("rsa", ""),
                new KeyValuePair<string, string>("ul", ""),
                new KeyValuePair<string, string>("pl", ""),
                new KeyValuePair<string, string>("sl", ""),
                new KeyValuePair<string, string>("lt", _pendingLt),
                new KeyValuePair<string, string>("execution", _pendingExecution ?? "e1s2"),
                new KeyValuePair<string, string>("_eventId", _pendingEventId ?? "submit"),
                new KeyValuePair<string, string>("code", imageCaptcha),
                new KeyValuePair<string, string>("WxCode", wechatCode),
                new KeyValuePair<string, string>("not_exit_number", ""),
                new KeyValuePair<string, string>("service_id", "")
            });

            var loginResp = await _noRedirectClient.PostAsync(
                $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}", form);
            if (loginResp.StatusCode != HttpStatusCode.Found)
            {
                var html = await loginResp.Content.ReadAsStringAsync();
                return html.Contains("验证码错误") ? LoginStepResult.WrongPassword : LoginStepResult.Failed;
            }

            var redirectUrl = loginResp.Headers.Location?.ToString();
            if (string.IsNullOrEmpty(redirectUrl))
                return LoginStepResult.Failed;

            if (!await FollowJwcAndCompleteLoginAsync(redirectUrl))
                return LoginStepResult.Failed;

            ClearPendingState();
            return LoginStepResult.Success;
        }

        public async Task<bool> LoginAsync(string username, string password)
        {
            var result = await LoginStep1Async(username, password);
            return result == LoginStepResult.Success;
        }

        // ── iLearn 登录 (CAS ticket → iLearn session) ──

        private async Task<bool> FollowJwcAndCompleteLoginAsync(string redirectUrl)
        {
            var jwcResp = await _httpClient.GetWithRetryAsync(redirectUrl);
            jwcResp.EnsureSuccessStatusCode();

            return await CompleteLoginFromJwcRelayPageAsync(await jwcResp.Content.ReadAsStringAsync());
        }

        private async Task<bool> CompleteLoginFromJwcRelayPageAsync(string html, CancellationToken token = default)
        {
            var jwcDoc = new HtmlDocument();
            jwcDoc.LoadHtml(html);

            var casUsername = jwcDoc.DocumentNode.SelectSingleNode("//input[@id='username']")?.GetAttributeValue("value", string.Empty);
            var casPassword = jwcDoc.DocumentNode.SelectSingleNode("//input[@id='password']")?.GetAttributeValue("value", string.Empty);
            AppLog.Write($"JWC relay: usernamePresent={!string.IsNullOrEmpty(casUsername)}; passwordPresent={!string.IsNullOrEmpty(casPassword)}");

            if (string.IsNullOrEmpty(casUsername) || string.IsNullOrEmpty(casPassword))
                return false;

            return await CompleteILearnLoginAsync(casUsername, casPassword, token);
        }

        private async Task<bool> CompleteILearnLoginAsync(string username, string password, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var client = _httpClient;
            var ts0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var getNonceUrl = $"{ILEARN_CAS}/login?service={Uri.EscapeDataString(ILEARNTEC_SERVICE)}&get-lt=true&callback=jsonpcallback&n={ts0 + 1}&_={ts0}";

            using var nonceResp = await client.GetWithRetryAsync(getNonceUrl, token);
            nonceResp.EnsureSuccessStatusCode();

            var nonceText = await nonceResp.Content.ReadAsStringAsync();
            using var nonceDoc = ParseJsonp(nonceText);
            AppLog.Write("iLearn nonce response parsed");

            var lt = nonceDoc.RootElement.GetProperty("lt").GetString() ?? string.Empty;
            var execution = nonceDoc.RootElement.GetProperty("execution").GetString() ?? string.Empty;

            var passwordBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(password));
            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var loginUrl = $"{ILEARN_CAS}/login?" +
                $"service={Uri.EscapeDataString(ILEARNTEC_SERVICE)}&" +
                $"username={Uri.EscapeDataString(username)}&" +
                $"password={Uri.EscapeDataString(passwordBase64)}&" +
                $"isajax=true&isframe=true&_eventId=submit&" +
                $"lt={Uri.EscapeDataString(lt)}&" +
                $"execution={Uri.EscapeDataString(execution)}&" +
                $"type=pwd&callback=logincallback&n={ts + 1}&_={ts}";

            using var loginResp = await client.GetWithRetryAsync(loginUrl, token);
            loginResp.EnsureSuccessStatusCode();

            var loginText = await loginResp.Content.ReadAsStringAsync();
            using var loginDoc = ParseJsonp(loginText);
            AppLog.Write($"iLearn login response: ticketFieldPresent={loginDoc.RootElement.TryGetProperty("ticket", out _)}");

            if (loginDoc.RootElement.TryGetProperty("login", out var loginStatus) &&
                loginStatus.GetString() == "fails")
                return false;

            if (!loginDoc.RootElement.TryGetProperty("ticket", out var ticketEl))
                return false;

            var ticket = ticketEl.GetString();
            if (string.IsNullOrEmpty(ticket))
                return false;

            var ssoUrl = $"{ILEARN_IPLAT}/ssoservice?ssoservice={Uri.EscapeDataString(ILEARNTEC_SERVICE)}&ticket={Uri.EscapeDataString(ticket)}";
            using var ssoResponse = await client.GetWithRetryAsync(ssoUrl, token);
            using var coursePage = await client.GetWithRetryAsync($"{ILEARNTEC}/coursecenter/main/index", token);
            using var studyPage = await client.GetWithRetryAsync(
                $"{ILEARN_CAS}/login?service={Uri.EscapeDataString($"{ILEARNTEC}/studycenter/platform/main/index")}", token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(client, _httpClient)) return false;
            ClearPendingState();

            Logined = true;
            AppLog.Write("Login completed successfully");
            return true;
        }

        // ── helpers ──

        private void ClearPendingState()
        {
            _pendingLt = null;
            _pendingExecution = null;
            _pendingEventId = null;
            _pendingUsername = null;
            _pendingPassword = null;
        }

        private static string? GetAttributeValueOrNull(HtmlNode? node, string attributeName)
        {
            return node?.Attributes[attributeName]?.Value;
        }

        // ── API methods ──

        private static JsonDocument ParseJsonp(string text)
        {
            var start = text.IndexOf('(');
            var end = text.LastIndexOf(')');
            if (start < 0 || end <= start)
                throw new InvalidOperationException("登录服务返回了无效的数据");
            return JsonDocument.Parse(text[(start + 1)..end]);
        }

        private Task<HttpResponseMessage> GetAuthenticatedAsync(string url, CancellationToken token = default) =>
            CheckSessionAsync(_httpClient.GetWithRetryAsync(url, token), _httpClient);

        private Task<HttpResponseMessage> PostAuthenticatedAsync(string url, HttpContent content) =>
            CheckSessionAsync(_httpClient.PostWithRetryAsync(url, content), _httpClient);

        private async Task<HttpResponseMessage> CheckSessionAsync(Task<HttpResponseMessage> pending, HttpClient client)
        {
            var response = await pending;
            try
            {
                var text = await response.Content.ReadAsStringAsync();
                if (!ReferenceEquals(client, _httpClient))
                    throw new OperationCanceledException("旧登录会话的请求已取消");
                var path = response.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
                var expired = response.StatusCode == HttpStatusCode.Unauthorized ||
                    path.Contains("/login", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("/tpass", StringComparison.OrdinalIgnoreCase);
                if (text.TrimStart().StartsWith("{"))
                {
                    using var json = JsonDocument.Parse(text);
                    var root = json.RootElement;
                    foreach (var name in new[] { "code", "status" })
                    {
                        if (root.TryGetProperty(name, out var code) &&
                            code.ToString() is "401" or "440" or "NO_LOGIN" or "UNAUTHORIZED")
                            expired = true;
                    }
                    foreach (var name in new[] { "message", "msg" })
                    {
                        if (root.TryGetProperty(name, out var message) && message.ValueKind == JsonValueKind.String)
                        {
                            var value = message.GetString() ?? string.Empty;
                            if (new[] { "未登录", "请先登录", "登录已过期", "重新登录" }.Any(value.Contains))
                                expired = true;
                        }
                    }
                }
                else if (text.Contains("name=\"lt\"", StringComparison.OrdinalIgnoreCase) &&
                         text.Contains("password", StringComparison.OrdinalIgnoreCase))
                {
                    expired = true;
                }
                if (expired)
                {
                    Logined = false;
                    ClearPendingState();
                    if (Interlocked.Exchange(ref _sessionExpired, 1) == 0)
                        SessionExpired?.Invoke(this, EventArgs.Empty);
                    throw new InvalidOperationException("登录已过期，请重新登录");
                }
                response.EnsureSuccessStatusCode();
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        public virtual async Task<List<TermInfo>> GetTermsAsync()
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await PostAuthenticatedAsync(
                "https://ilearntec.jlu.edu.cn/studycenter/platform/common/termList",
                new StringContent(""));
            response.EnsureSuccessStatusCode();
            return TermInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public virtual async Task<List<ClassInfo>> GetClassesAsync(string year, string term)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await GetAuthenticatedAsync(
                $"https://ilearntec.jlu.edu.cn/studycenter/platform/classroom/myClassroom?termYear={Uri.EscapeDataString(year)}&term={Uri.EscapeDataString(term)}");
            response.EnsureSuccessStatusCode();
            return ClassInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public virtual async Task<List<LiveAndRecordInfo>> GetLiveAndRecordInfoAsync(string termId, string classId)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await GetAuthenticatedAsync(
                $"https://ilearntec.jlu.edu.cn/coursecenter/liveAndRecord/getLiveAndRecordInfoList?" +
                $"memberId=&termId={Uri.EscapeDataString(termId)}&roomType=0&identity=2&liveStatus=0&submitStatus=0" +
                $"&weekNum=&dayNum=&timeRange=&teachClassId={Uri.EscapeDataString(classId)}");
            response.EnsureSuccessStatusCode();
            return LiveAndRecordInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public virtual Task<VideoInfo> GetVideoInfoAsync(string resourceId) => GetVideoInfoAsync(resourceId, default);

        public async Task<VideoInfo> GetVideoInfoAsync(string resourceId, CancellationToken token)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var languageResponse = await GetAuthenticatedAsync(
                $"https://ilearnres.jlu.edu.cn/resource-center/zhwk/selectLanguageExists?resourceId={Uri.EscapeDataString(resourceId)}", token);
            using var response = await GetAuthenticatedAsync(
                $"https://ilearnres.jlu.edu.cn/resource-center/videoclass/videoClassInfo?resourceId={Uri.EscapeDataString(resourceId)}", token);
            response.EnsureSuccessStatusCode();
            return VideoInfo.Parse(await response.Content.ReadAsStringAsync(token));
        }

        public async Task<List<SubtitleCue>> GetCourseSubtitlesAsync(string resourceId, CancellationToken token)
        {
            if (!Logined) return [];
            using var response = await GetAuthenticatedAsync(
                $"https://ilearnres.jlu.edu.cn/resource-center/videoclass/videoPointInfo?resourceId={Uri.EscapeDataString(resourceId)}", token);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(token);
            return await Task.Run(() => SubtitleService.ParseCoursePoints(json), token);
        }

        public async Task<string> GetSubtitleTextAsync(string url, CancellationToken cancellationToken)
        {
            if (!Logined) throw new InvalidOperationException("请先登录");
            using var response = await _httpClient.GetWithRetryAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        public async Task<string> JoinCourse(string courseId)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await GetAuthenticatedAsync(
                $"https://ilearntec.jlu.edu.cn/studycenter/platform/classroom/joinClassroom?classroomCode={Uri.EscapeDataString(courseId)}");
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
        }

        public async Task<UserInfo> GetUserInfo()
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await PostAuthenticatedAsync(
                $"https://ilearntec.jlu.edu.cn/studycenter/platform/public/getUserInfo",
                new StringContent(""));
            response.EnsureSuccessStatusCode();
            return UserInfo.Parse(await response.Content.ReadAsStringAsync());
        }
    }
}
