using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace GitHubUploader;

public sealed class GitHubException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public GitHubException(string message, HttpStatusCode? statusCode = null) : base(message)
    {
        StatusCode = statusCode;
    }
}

public sealed record DeviceCodeInfo(string DeviceCode, string UserCode, string VerificationUri, int ExpiresIn, int Interval);

public sealed record RepoInfo(string Owner, string Name, string DefaultBranch, string HtmlUrl);

/// <summary>Минимальный клиент GitHub REST API: вход, создание репозитория, загрузка файлов одним коммитом.</summary>
public sealed class GitHubClient : IDisposable
{
    private const string ApiBase = "https://api.github.com";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private string? _token;

    /// <summary>Логин вошедшего пользователя или null, если вход не выполнен.</summary>
    public string? Login { get; private set; }

    public GitHubClient()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GitHubUploader/1.0");
    }

    // ---------- Вход ----------

    /// <summary>Шаг 1 входа через браузер (OAuth Device Flow): получаем код, который пользователь вводит на github.com.</summary>
    public async Task<DeviceCodeInfo> StartDeviceFlowAsync(string clientId, CancellationToken ct)
    {
        var r = await PostFormAsync("https://github.com/login/device/code",
            new() { ["client_id"] = clientId, ["scope"] = "repo" }, ct);

        if (r["error"] is not null)
            throw new GitHubException(DescribeLoginError(r));

        return new DeviceCodeInfo(
            r["device_code"]!.ToString(),
            r["user_code"]!.ToString(),
            r["verification_uri"]!.ToString(),
            r["expires_in"]!.GetValue<int>(),
            r["interval"]?.GetValue<int>() ?? 5);
    }

    /// <summary>Шаг 2: ждём, пока пользователь подтвердит код в браузере, и получаем токен.</summary>
    public async Task<string> WaitForTokenAsync(string clientId, DeviceCodeInfo info, CancellationToken ct)
    {
        int interval = Math.Max(info.Interval, 5);
        var deadline = DateTime.UtcNow.AddSeconds(info.ExpiresIn);

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);

            var r = await PostFormAsync("https://github.com/login/oauth/access_token", new()
            {
                ["client_id"] = clientId,
                ["device_code"] = info.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            }, ct);

            var token = r["access_token"]?.ToString();
            if (!string.IsNullOrEmpty(token))
                return token;

            switch (r["error"]?.ToString())
            {
                case "authorization_pending":
                    break;
                case "slow_down":
                    interval += 5;
                    break;
                case "expired_token":
                    throw new GitHubException("Код истёк. Нажмите «Войти через браузер» ещё раз.");
                case "access_denied":
                    throw new GitHubException("Вход отклонён в браузере.");
                default:
                    throw new GitHubException(DescribeLoginError(r));
            }
        }

        throw new GitHubException("Время ввода кода истекло. Нажмите «Войти через браузер» ещё раз.");
    }

    /// <summary>Проверяет токен (OAuth или персональный) и запоминает его в памяти. Возвращает логин.</summary>
    public async Task<string> SignInAsync(string token, CancellationToken ct)
    {
        _token = token.Trim();
        try
        {
            var me = await ApiAsync(HttpMethod.Get, "/user", null, ct);
            Login = me["login"]!.ToString();
            return Login;
        }
        catch
        {
            _token = null;
            Login = null;
            throw;
        }
    }

    // ---------- Репозиторий и файлы ----------

    /// <summary>Создаёт репозиторий с начальным коммитом (README), чтобы в него можно было сразу коммитить через Git Data API.</summary>
    public async Task<RepoInfo> CreateRepoAsync(string name, string description, bool isPrivate, CancellationToken ct)
    {
        // Повторять POST при сбое сервера нельзя: репозиторий мог создаться, и повтор даст «name already exists».
        var r = await ApiAsync(HttpMethod.Post, "/user/repos",
            new { name, description, @private = isPrivate, auto_init = true }, ct, retry: false);

        return new RepoInfo(
            r["owner"]!["login"]!.ToString(),
            r["name"]!.ToString(),
            r["default_branch"]?.ToString() ?? "main",
            r["html_url"]!.ToString());
    }

    /// <summary>SHA последнего коммита ветки. Сразу после создания репозитория ветка может появиться с небольшой задержкой.</summary>
    public async Task<string> GetBranchHeadAsync(RepoInfo repo, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var r = await ApiAsync(HttpMethod.Get,
                    $"/repos/{repo.Owner}/{repo.Name}/git/ref/heads/{repo.DefaultBranch}", null, ct);
                return r["object"]!["sha"]!.ToString();
            }
            catch (GitHubException ex) when (ex.StatusCode == HttpStatusCode.NotFound && attempt < 6)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    public async Task<string> GetCommitTreeAsync(RepoInfo repo, string commitSha, CancellationToken ct)
    {
        var r = await ApiAsync(HttpMethod.Get, $"/repos/{repo.Owner}/{repo.Name}/git/commits/{commitSha}", null, ct);
        return r["tree"]!["sha"]!.ToString();
    }

    public async Task<string> CreateBlobAsync(RepoInfo repo, byte[] data, CancellationToken ct)
    {
        var r = await ApiAsync(HttpMethod.Post, $"/repos/{repo.Owner}/{repo.Name}/git/blobs",
            new { content = Convert.ToBase64String(data), encoding = "base64" }, ct);
        return r["sha"]!.ToString();
    }

    public async Task<string> CreateTreeAsync(RepoInfo repo, string baseTree,
        IReadOnlyList<(string Path, string Sha)> files, CancellationToken ct)
    {
        var tree = files
            .Select(f => new { path = f.Path, mode = "100644", type = "blob", sha = f.Sha })
            .ToArray();

        var r = await ApiAsync(HttpMethod.Post, $"/repos/{repo.Owner}/{repo.Name}/git/trees",
            new { base_tree = baseTree, tree }, ct);
        return r["sha"]!.ToString();
    }

    public async Task<string> CreateCommitAsync(RepoInfo repo, string message, string treeSha, string parentSha, CancellationToken ct)
    {
        var r = await ApiAsync(HttpMethod.Post, $"/repos/{repo.Owner}/{repo.Name}/git/commits",
            new { message, tree = treeSha, parents = new[] { parentSha } }, ct);
        return r["sha"]!.ToString();
    }

    public async Task UpdateBranchAsync(RepoInfo repo, string commitSha, CancellationToken ct)
    {
        await ApiAsync(new HttpMethod("PATCH"), $"/repos/{repo.Owner}/{repo.Name}/git/refs/heads/{repo.DefaultBranch}",
            new { sha = commitSha, force = false }, ct);
    }

    // ---------- HTTP ----------

    private async Task<JsonNode> ApiAsync(HttpMethod method, string path, object? body, CancellationToken ct, bool retry = true)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, ApiBase + path);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            if (body is not null)
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
                return JsonNode.Parse(text) ?? throw new GitHubException("Пустой ответ GitHub.", resp.StatusCode);

            bool rateLimited = resp.StatusCode == HttpStatusCode.TooManyRequests
                || (resp.StatusCode == HttpStatusCode.Forbidden
                    && (resp.Headers.RetryAfter is not null
                        || text.Contains("rate limit", StringComparison.OrdinalIgnoreCase)));
            bool serverError = (int)resp.StatusCode >= 500;

            if (retry && attempt < 5 && (rateLimited || serverError))
            {
                var delay = rateLimited
                    ? resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60)
                    : TimeSpan.FromSeconds(attempt * 2);
                if (delay > TimeSpan.FromMinutes(2)) delay = TimeSpan.FromMinutes(2);
                await Task.Delay(delay, ct);
                continue;
            }

            throw new GitHubException(Describe(resp.StatusCode, text), resp.StatusCode);
        }
    }

    private async Task<JsonNode> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Accept.ParseAdd("application/json");

        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            return JsonNode.Parse(text) ?? throw new GitHubException("Пустой ответ GitHub.");
        }
        catch (JsonException)
        {
            throw new GitHubException($"Неожиданный ответ GitHub ({(int)resp.StatusCode}): {Shorten(text)}");
        }
    }

    private static string DescribeLoginError(JsonNode r)
    {
        var error = r["error"]?.ToString();
        if (error == "device_flow_disabled")
            return "В настройках OAuth-приложения на GitHub включите «Enable Device Flow».";
        return r["error_description"]?.ToString() ?? error ?? "Неизвестная ошибка входа.";
    }

    private static string Describe(HttpStatusCode status, string text)
    {
        string msg = Shorten(text);
        try
        {
            var node = JsonNode.Parse(text);
            var m = node?["message"]?.ToString();
            if (m is not null)
            {
                msg = m;
                if (node?["errors"] is JsonArray errs && errs.Count > 0)
                {
                    var details = errs.Select(e => e is JsonObject o ? o["message"]?.ToString() ?? o.ToJsonString() : e?.ToString());
                    msg += " (" + string.Join("; ", details) + ")";
                }
            }
        }
        catch (JsonException)
        {
            // Ответ не JSON — оставляем сырой текст.
        }
        return $"GitHub {(int)status}: {msg}";
    }

    private static string Shorten(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public void Dispose() => _http.Dispose();
}
