using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace LocalAIAgent.Core;

/// <summary>本地文件 / 历史检索工具。写操作严格限制在当前对话挂载的工作区内。</summary>
public sealed class LocalTools
{
    public static readonly string[] Names =
    {
        "read_file", "write_file", "copy_into_workspace", "list_directory",
        "rename_conversation", "search_chat_history", "web_search", "fetch_url",
    };

    private readonly HistoryStore _history;

    static LocalTools()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public LocalTools(HistoryStore history) => _history = history;

    public static JsonArray Specs()
    {
        var tools = new JsonArray
        {
            Tool("read_file", "读取文本文件（UTF-8/GBK 自动识别）。工作区内可读；工作区外也可读，但不可修改。",
                new JsonObject
                {
                    ["filepath"] = Prop("string", "绝对路径或相对第一个工作区的路径"),
                }, "filepath"),
            Tool("write_file", "整体覆盖写入文件（UTF-8，自动创建父目录）。只允许写当前对话工作区内的路径，工作区外会被拒绝；工作区外的文件请先用 copy_into_workspace 复制进来。",
                new JsonObject
                {
                    ["filepath"] = Prop("string", "绝对路径或相对路径"),
                    ["content"] = Prop("string", "完整文件内容"),
                }, "filepath", "content"),
            Tool("copy_into_workspace", "把工作区之外的已有文件复制进工作区，复制后可在工作区内正常读写。",
                new JsonObject
                {
                    ["source_path"] = Prop("string", "要复制的外部文件绝对路径（可以是工作区外）"),
                    ["target_path"] = Prop("string", "复制到工作区内的目标路径，相对路径按第一个工作区解析"),
                    ["overwrite"] = Prop("boolean", "目标已存在时是否覆盖，默认 false"),
                }, "source_path", "target_path"),
            Tool("list_directory", "列出目录内容（只读）。不传 path 时返回当前对话挂载的工作区根目录；传绝对 path 时也可以浏览工作区外的目录（只能看，不能改）。",
                new JsonObject { ["path"] = Prop("string", "工作区内的目录路径；留空则列出所有工作区根目录") }),
            Tool("rename_conversation", "给当前对话起一个简短的标题（用于左侧会话列表归档）。",
                new JsonObject { ["title"] = Prop("string", "新的对话标题，建议 6-16 个字") }, "title"),
            Tool("search_chat_history", "在本地 SQLite 全部历史对话中按关键词检索（LIKE 匹配），用于回忆很久之前的上下文。",
                new JsonObject
                {
                    ["keyword"] = Prop("string", "要搜索的关键词"),
                    ["limit"] = Prop("integer", "返回条数，默认 10，最多 50"),
                }, "keyword"),
            Tool("web_search", "联网搜索网页（支持 Bing 网页 / DuckDuckGo / Tavily / SearXNG / Bing API，由设置里的搜索后端决定），返回标题、链接与摘要。",
                new JsonObject
                {
                    ["query"] = Prop("string", "搜索关键词"),
                    ["limit"] = Prop("integer", "结果条数，默认 5"),
                }, "query"),
            Tool("fetch_url", "抓取网页正文并转成纯文本，用于阅读文档、报错页面等。",
                new JsonObject
                {
                    ["url"] = Prop("string", "http/https 链接"),
                    ["max_chars"] = Prop("integer", "返回的最大字符数，默认 8000"),
                }, "url"),
        };
        return tools;
    }

    private static JsonObject Prop(string type, string description) =>
        new() { ["type"] = type, ["description"] = description };

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
        if (required.Length > 0)
        {
            var array = new JsonArray();
            foreach (var item in required) array.Add(item);
            schema["required"] = array;
        }
        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = schema,
            },
        };
    }

    // ---------------- 文件工具 ----------------
    private static string ResolveReadable(string filepath, IReadOnlyList<string> roots)
    {
        var raw = (filepath ?? "").Trim().Trim('"');
        if (raw.Length == 0) throw new ArgumentException("路径不能为空。");
        var path = System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(raw));
        if (!System.IO.Path.IsPathRooted(raw))
        {
            if (roots.Count == 0) throw new UnauthorizedAccessException("相对路径需要先挂载工作区，或使用绝对路径。");
            path = System.IO.Path.GetFullPath(System.IO.Path.Combine(roots[0], raw));
        }
        return path;
    }

    private static bool InsideRoots(string fullPath, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            var rootFull = System.IO.Path.GetFullPath(root);
            var prefix = rootFull.EndsWith(System.IO.Path.DirectorySeparatorChar)
                ? rootFull
                : rootFull + System.IO.Path.DirectorySeparatorChar;
            if (fullPath.Equals(rootFull, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string ResolveWritable(string filepath, IReadOnlyList<string> roots)
    {
        if (roots.Count == 0)
            throw new UnauthorizedAccessException("当前对话未挂载任何工作区，请先添加目录。");
        var raw = (filepath ?? "").Trim().Trim('"');
        if (raw.Length == 0) throw new ArgumentException("路径不能为空。");
        var full = System.IO.Path.IsPathRooted(raw)
            ? System.IO.Path.GetFullPath(raw)
            : System.IO.Path.GetFullPath(System.IO.Path.Combine(roots[0], raw));
        if (!InsideRoots(full, roots))
        {
            throw new UnauthorizedAccessException(
                $"该路径不在当前对话工作区内，写操作已被拒绝：{full}。请先复制到工作区再修改（可用 copy_into_workspace）。当前工作区：{string.Join("；", roots)}");
        }
        return full;
    }

    private static string OutsideNote(string fullPath, IReadOnlyList<string> roots) =>
        InsideRoots(fullPath, roots) ? "" : "（工作区外，只读：如需修改请先复制到工作区）\n";

    public static string ReadFile(string filepath, IReadOnlyList<string> roots)
    {
        var path = ResolveReadable(filepath, roots);
        if (!File.Exists(path))
            return Directory.Exists(path)
                ? $"错误：{path} 是目录。目录内容：\n" + string.Join("\n", Directory.EnumerateFileSystemEntries(path).Select(System.IO.Path.GetFileName).OrderBy(n => n).Take(200))
                : $"错误：文件不存在 -> {path}";
        var info = new FileInfo(path);
        if (info.Length > 800_000) return $"错误：文件过大（{info.Length} 字节），请读取更小的文件。";
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                text = Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch (Exception)
            {
                return $"错误：无法解码 {path}（尝试过 utf-8/gbk）。";
            }
        }
        return $"{OutsideNote(path, roots)}路径：{path}\n\n{text}";
    }

    public static string WriteFile(string filepath, string content, IReadOnlyList<string> roots)
    {
        var path = ResolveWritable(filepath, roots);
        if (Directory.Exists(path)) return $"错误：{path} 是目录，不能写入。";
        var parent = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var existed = File.Exists(path);
        File.WriteAllText(path, content ?? "", new UTF8Encoding(false));
        return $"{(existed ? "已覆盖" : "已新建")} 文件：{path}\n写入 {(content ?? "").Length} 个字符（{new FileInfo(path).Length} 字节）。";
    }

    public static string CopyIntoWorkspace(string sourcePath, string targetPath, bool overwrite,
        IReadOnlyList<string> roots)
    {
        var source = System.IO.Path.GetFullPath(sourcePath ?? "");
        if (!System.IO.Path.IsPathRooted(sourcePath ?? ""))
            throw new UnauthorizedAccessException("源路径必须是绝对路径：" + sourcePath);
        if (!File.Exists(source))
            return Directory.Exists(source)
                ? $"错误：{source} 是目录。请先打包或指定具体文件。"
                : $"错误：源文件不存在 -> {source}";
        var size = new FileInfo(source).Length;
        if (size > 50_000_000) return $"错误：源文件过大（{size} 字节），上限 50MB。";
        var target = ResolveWritable(targetPath, roots);
        if (File.Exists(target) && !overwrite)
            return $"错误：目标已存在 -> {target}（如需覆盖请传 overwrite=true）";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        File.Copy(source, target, true);
        return $"已复制进工作区：{source} -> {target}\n大小 {size} 字节。";
    }

    public static string ListDirectory(string dirpath, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrWhiteSpace(dirpath))
        {
            if (roots.Count == 0) return "当前对话未挂载任何工作区（不能修改文件）；可以传绝对路径浏览其它目录。";
            var lines = new List<string> { "当前对话的工作区：" };
            for (var i = 0; i < roots.Count; i++) lines.Add($"  [{i}] {roots[i]}");
            lines.Add("（传入 path 可继续列出子目录内容）");
            return string.Join("\n", lines);
        }

        var target = ResolveReadable(dirpath, roots);
        if (!Directory.Exists(target))
            return File.Exists(target) ? $"错误：{target} 不是目录。" : $"错误：目录不存在 -> {target}";
        var entries = new List<string>();
        foreach (var item in Directory.EnumerateFileSystemEntries(target)
                     .OrderBy(p => File.Exists(p) ? 1 : 0)
                     .ThenBy(p => System.IO.Path.GetFileName(p).ToLowerInvariant()))
        {
            if (entries.Count >= 300)
            {
                entries.Add("…（已截断，共超过 300 项）");
                break;
            }
            if (Directory.Exists(item))
            {
                entries.Add($"[目录] {System.IO.Path.GetFileName(item)}/");
            }
            else
            {
                long size = 0;
                try { size = new FileInfo(item).Length; } catch { /* 忽略 */ }
                entries.Add($"[文件] {System.IO.Path.GetFileName(item)}  {size} 字节");
            }
        }
        return $"{OutsideNote(target, roots)}目录：{target}\n{(entries.Count > 0 ? string.Join("\n", entries) : "（空目录）")}";
    }

    public string SearchHistory(string keyword, int limit)
    {
        keyword = (keyword ?? "").Trim();
        if (keyword.Length == 0) return "关键词不能为空。";
        var rows = _history.Search(keyword, limit <= 0 ? 10 : limit);
        if (rows.Count == 0) return $"未找到包含「{keyword}」的历史消息。";
        var lines = new List<string> { $"找到 {rows.Count} 条包含「{keyword}」的历史记录：" };
        foreach (var row in rows)
        {
            var role = row.Payload.Str("role");
            var who = role switch
            {
                "user" => "用户" + (row.Payload.Str("source") == "game"
                    ? $"（游戏内 {row.Payload.Str("username", "玩家")}）" : ""),
                "assistant" => "助手",
                _ => "工具 " + row.Payload.Str("name"),
            };
            var text = row.Payload.Str("text");
            var index = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            var snippet = index >= 0
                ? text[Math.Max(0, index - 80)..Math.Min(text.Length, index + 200)]
                : text[..Math.Min(text.Length, 280)];
            snippet = snippet.Replace("\r", " ").Replace("\n", " ").Trim();
            var when = DateTimeOffset.FromUnixTimeMilliseconds((long)(row.CreatedAt * 1000))
                .LocalDateTime.ToString("yyyy-MM-dd HH:mm");
            lines.Add($"- [{when}] 《{row.Title}》 {who}：{snippet}");
        }
        return string.Join("\n", lines);
    }
}
