using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace LocalAIAgent.Core;

/// <summary>联网搜索 / 网页抓取（只用静态 HTML，不需要浏览器内核）。</summary>
public sealed class WebTools
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    private readonly ConfigStore _config;

    public WebTools(ConfigStore config) => _config = config;

    private HttpClient CreateClient(TimeSpan timeout, string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }
        return new HttpClient(handler) { Timeout = timeout };
    }

    public async Task<string> SearchAsync(string query, int limit, CancellationToken ct)
    {
        var web = _config.Web;
        if (!web.Bool("enabled", true)) return "联网功能已在设置中关闭。";
        var provider = (web.Str("provider", web.Str("search_engine", "bing"))).ToLowerInvariant();
        var proxy = web.Str("proxy");
        limit = Math.Clamp(limit <= 0 ? 5 : limit, 1, 10);

        if (provider is "tavily" or "searxng" or "bing_api")
        {
            try
            {
                var rows = await SearchViaApiAsync(provider, query, limit, web, ct);
                if (rows.Count == 0) return $"「{query}」没有搜索到结果（{provider}）。";
                return Format(provider, query, rows);
            }
            catch (Exception ex)
            {
                return $"联网搜索失败（{provider}）：{ex.Message}。可在设置 → 联网里检查 Key/地址。";
            }
        }

        var plan = provider == "duckduckgo"
            ? new[] { ("duckduckgo", web.Str("search_endpoint", "https://html.duckduckgo.com/html/")), ("bing", "https://www.bing.com/search") }
            : new[] { ("bing", "https://www.bing.com/search"), ("duckduckgo", "https://html.duckduckgo.com/html/") };

        var errors = new List<string>();
        foreach (var (name, endpoint) in plan)
        {
            try
            {
                var url = name == "bing"
                    ? $"{endpoint}?q={Uri.EscapeDataString(query)}&count={limit}"
                    : $"{endpoint}?q={Uri.EscapeDataString(query)}";
                using var client = CreateClient(TimeSpan.FromSeconds(25), proxy);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                var page = await response.Content.ReadAsStringAsync(ct);
                var rows = name == "bing" ? ParseBing(page, limit) : ParseDuckDuckGo(page, limit);
                if (rows.Count == 0)
                {
                    errors.Add($"{name}：没有解析到结果");
                    continue;
                }
                var label = name == "bing" ? "Bing" : "DuckDuckGo";
                return Format(label, query, rows);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{name}：{ex.Message}");
            }
        }

        return $"联网搜索失败：{string.Join("；", errors)}。可稍后重试，或用 fetch_url 直接读取已知网址。";
    }

    private static string Format(string label, string query, List<(string Title, string Url, string Snippet)> rows)
    {
        var body = string.Join("\n\n", rows.Select((row, index) =>
            $"{index + 1}. {row.Title}\n   {row.Url}\n   {row.Snippet.Replace("\n", " ")}"));
        return $"搜索「{query}」（{label}）结果：\n\n{body}";
    }

    private async Task<List<(string Title, string Url, string Snippet)>> SearchViaApiAsync(
        string provider, string query, int limit, JsonObject web, CancellationToken ct)
    {
        var apiKey = web.Str("api_key").Trim();
        var proxy = web.Str("proxy");
        using var client = CreateClient(TimeSpan.FromSeconds(30), proxy);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);

        if (provider == "tavily")
        {
            if (apiKey.Length == 0) throw new InvalidOperationException("未配置 Tavily API Key（设置 → 联网）");
            var payload = new JsonObject
            {
                ["api_key"] = apiKey,
                ["query"] = query,
                ["max_results"] = limit,
                ["search_depth"] = "basic",
                ["include_answer"] = false,
            };
            using var content = new StringContent(JsonUtil.SerializeCompact(payload), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("https://api.tavily.com/search", content, ct);
            response.EnsureSuccessStatusCode();
            var data = JsonUtil.TryParseObject(await response.Content.ReadAsStringAsync(ct));
            return ReadRows(data, "results", "title", "url", "content", limit);
        }

        if (provider == "searxng")
        {
            var baseUrl = web.Str("searxng_url", "http://127.0.0.1:8888").TrimEnd('/');
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{baseUrl}/search?q={Uri.EscapeDataString(query)}&format=json&language=zh-CN");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (apiKey.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var data = JsonUtil.TryParseObject(await response.Content.ReadAsStringAsync(ct));
            return ReadRows(data, "results", "title", "url", "content", limit);
        }

        if (provider == "bing_api")
        {
            if (apiKey.Length == 0) throw new InvalidOperationException("未配置 Bing Search API Key（设置 → 联网）");
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.bing.microsoft.com/v7.0/search?q={Uri.EscapeDataString(query)}&count={limit}&mkt=zh-CN");
            request.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", apiKey);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var data = JsonUtil.TryParseObject(await response.Content.ReadAsStringAsync(ct));
            var rows = new List<(string, string, string)>();
            if (data?["webPages"]?["value"] is JsonArray values)
            {
                foreach (var item in values.Take(limit))
                {
                    if (item is not JsonObject obj) continue;
                    rows.Add((obj.Str("name"), obj.Str("url"), obj.Str("snippet")));
                }
            }
            return rows;
        }

        throw new InvalidOperationException("未知搜索后端：" + provider);
    }

    private static List<(string Title, string Url, string Snippet)> ReadRows(
        JsonObject? data, string arrayName, string titleKey, string urlKey, string snippetKey, int limit)
    {
        var rows = new List<(string, string, string)>();
        if (data?[arrayName] is not JsonArray array) return rows;
        foreach (var node in array.Take(limit))
        {
            if (node is not JsonObject item) continue;
            rows.Add((item.Str(titleKey), item.Str(urlKey), item.Str(snippetKey)));
        }
        return rows;
    }

    private static readonly Regex BingBlock = new(@"<li class=""b_algo"".*?</li>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex BingLink = new(
        @"<h2[^>]*>\s*<a[^>]+href=""([^""]+)""[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex BingSnippet = new(@"<p[^>]*>(.*?)</p>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static List<(string, string, string)> ParseBing(string page, int limit)
    {
        var rows = new List<(string, string, string)>();
        foreach (Match block in BingBlock.Matches(page))
        {
            var link = BingLink.Match(block.Value);
            if (!link.Success) continue;
            var url = WebUtility.HtmlDecode(link.Groups[1].Value);
            if (url.StartsWith('/')) url = "https://www.bing.com" + url;
            var title = HtmlText.ToText(link.Groups[2].Value);
            var snippetMatch = BingSnippet.Match(block.Value);
            var snippet = snippetMatch.Success ? HtmlText.ToText(snippetMatch.Groups[1].Value) : "";
            rows.Add((Truncate(title, 120), url, Truncate(snippet, 300)));
            if (rows.Count >= limit) break;
        }
        return rows;
    }

    private static readonly Regex DdgLink = new(
        @"<a[^>]+class=""[^""]*result__a[^""]*""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex DdgSnippet = new(
        @"class=""[^""]*result__snippet[^""]*""[^>]*>(.*?)</(?:a|div)>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static List<(string, string, string)> ParseDuckDuckGo(string page, int limit)
    {
        var links = DdgLink.Matches(page);
        var snippets = DdgSnippet.Matches(page);
        var rows = new List<(string, string, string)>();
        for (var i = 0; i < links.Count && rows.Count < limit; i++)
        {
            var url = WebUtility.HtmlDecode(links[i].Groups[1].Value);
            if (url.Contains("uddg="))
            {
                var query = HttpUtility.ParseQueryString(new Uri(url, UriKind.RelativeOrAbsolute).Query);
                var target = query["uddg"];
                if (!string.IsNullOrEmpty(target)) url = target;
            }
            else if (url.StartsWith("//"))
            {
                url = "https:" + url;
            }
            var snippet = i < snippets.Count ? HtmlText.ToText(snippets[i].Groups[1].Value) : "";
            rows.Add((Truncate(HtmlText.ToText(links[i].Groups[2].Value), 120), url, Truncate(snippet, 300)));
        }
        return rows;
    }

    public async Task<string> FetchAsync(string url, int maxChars, CancellationToken ct)
    {
        if (!Regex.IsMatch(url ?? "", @"^https?://", RegexOptions.IgnoreCase))
            return "错误：只支持 http/https 链接。";
        var web = _config.Web;
        var proxy = web.Str("proxy");
        string content;
        string contentType;
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(30), proxy);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            content = await response.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return "抓取失败：" + ex.Message;
        }

        if (contentType.Contains("html") || contentType.Contains("text") || contentType.Length == 0)
        {
            var text = HtmlText.ToText(content);
            var limit = Math.Clamp(maxChars <= 0 ? 8000 : maxChars, 500, 30000);
            if (text.Length > limit) text = text[..limit] + "\n…（已截断）";
            return $"URL: {url}\n\n{text}";
        }
        return $"该链接不是文本页面（Content-Type: {contentType}）。";
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max];
}
