using System.IO;
using System.Text.Json.Nodes;

namespace LocalAIAgent.Core;

public sealed class ModelEntry
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public ModelEntry Clone() => new()
    {
        Id = Id, Label = Label, BaseUrl = BaseUrl, Model = Model, ApiKey = ApiKey,
    };
}

/// <summary>config.json：多模型配置 + 联网设置（与 Python 版结构兼容）。</summary>
public sealed class ConfigStore
{
    private readonly object _gate = new();
    private JsonObject _root;

    public string Path { get; }

    public ConfigStore(string configPath)
    {
        Path = configPath;
        _root = Load();
        if (!File.Exists(Path)) Save();
    }

    private static JsonObject Defaults()
    {
        var models = new JsonArray
        {
            ModelNode(new ModelEntry
            {
                Id = "deepseek-chat", Label = "DeepSeek Chat",
                BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat",
            }),
            ModelNode(new ModelEntry
            {
                Id = "deepseek-reasoner", Label = "DeepSeek Reasoner",
                BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-reasoner",
            }),
            ModelNode(new ModelEntry
            {
                Id = "gpt-4o-mini", Label = "OpenAI GPT-4o mini",
                BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini",
            }),
        };
        return new JsonObject
        {
            ["models"] = models,
            ["active_model"] = "deepseek-chat",
            ["web"] = new JsonObject
            {
                ["enabled"] = true,
                ["provider"] = "bing",
                ["api_key"] = "",
                ["searxng_url"] = "http://127.0.0.1:8888",
                ["proxy"] = "",
                ["search_engine"] = "bing",
                ["search_endpoint"] = "https://html.duckduckgo.com/html/",
            },
        };
    }

    private static JsonObject ModelNode(ModelEntry entry)
    {
        var node = new JsonObject
        {
            ["id"] = entry.Id,
            ["label"] = entry.Label,
            ["base_url"] = entry.BaseUrl,
            ["model"] = entry.Model,
        };
        if (!string.IsNullOrWhiteSpace(entry.ApiKey)) node["api_key"] = entry.ApiKey;
        return node;
    }

    private JsonObject Load()
    {
        if (!File.Exists(Path)) return Defaults();
        try
        {
            var parsed = JsonUtil.TryParseObject(File.ReadAllText(Path));
            if (parsed is null) return Defaults();
            if (parsed["models"] is not JsonArray { Count: > 0 }) parsed["models"] = Defaults()["models"];
            if (string.IsNullOrWhiteSpace(parsed.Str("active_model"))) parsed["active_model"] = "deepseek-chat";
            if (parsed["web"] is not JsonObject) parsed["web"] = Defaults()["web"];
            return parsed;
        }
        catch (Exception ex)
        {
            Log.Warn("读取 config.json 失败，使用默认配置：{0}", ex.Message);
            return Defaults();
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.WriteAllText(Path, JsonUtil.Serialize(_root));
            }
            catch (Exception ex)
            {
                Log.Error("保存 config.json 失败：{0}", ex.Message);
            }
        }
    }

    public IReadOnlyList<ModelEntry> Models
    {
        get
        {
            lock (_gate)
            {
                var result = new List<ModelEntry>();
                if (_root["models"] is JsonArray array)
                {
                    foreach (var node in array)
                    {
                        if (node is not JsonObject item) continue;
                        var entry = new ModelEntry
                        {
                            Id = item.Str("id"),
                            Label = item.Str("label"),
                            BaseUrl = item.Str("base_url"),
                            Model = item.Str("model"),
                            ApiKey = item.Str("api_key"),
                        };
                        if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Model)) continue;
                        if (string.IsNullOrWhiteSpace(entry.Label)) entry.Label = entry.Id;
                        result.Add(entry);
                    }
                }
                return result;
            }
        }
    }

    public string ActiveModelId
    {
        get
        {
            lock (_gate) return _root.Str("active_model");
        }
    }

    public ModelEntry ActiveModel()
    {
        var models = Models;
        var id = ActiveModelId;
        return models.FirstOrDefault(m => m.Id == id) ?? models.FirstOrDefault() ?? new ModelEntry
        {
            Id = "deepseek-chat", Label = "DeepSeek Chat",
            BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat",
        };
    }

    public void SetActiveModel(string id)
    {
        lock (_gate)
        {
            if (_root["models"] is JsonArray array &&
                !array.Any(n => n is JsonObject o && o.Str("id") == id)) return;
            _root["active_model"] = id;
        }
        Save();
    }

    /// <summary>整表保存模型；未填新 Key 的模型沿用原有 Key。</summary>
    public void ReplaceModels(IReadOnlyList<ModelEntry> models)
    {
        lock (_gate)
        {
            var oldKeys = new Dictionary<string, string>();
            if (_root["models"] is JsonArray old)
            {
                foreach (var node in old)
                {
                    if (node is JsonObject item)
                    {
                        var key = item.Str("api_key");
                        if (!string.IsNullOrWhiteSpace(key)) oldKeys[item.Str("id")] = key;
                    }
                }
            }

            var array = new JsonArray();
            foreach (var model in models)
            {
                var entry = model.Clone();
                if (string.IsNullOrWhiteSpace(entry.ApiKey) && oldKeys.TryGetValue(entry.Id, out var key))
                {
                    entry.ApiKey = key;
                }
                array.Add(ModelNode(entry));
            }
            if (array.Count == 0) array = (JsonArray)Defaults()["models"]!.DeepClone();
            _root["models"] = array;

            var active = _root.Str("active_model");
            if (!array.Any(n => n is JsonObject o && o.Str("id") == active))
            {
                _root["active_model"] = ((JsonObject)array[0]!).Str("id");
            }
        }
        Save();
    }

    public void SetModelKey(string modelId, string apiKey)
    {
        lock (_gate)
        {
            if (_root["models"] is not JsonArray array) return;
            foreach (var node in array)
            {
                if (node is not JsonObject item || item.Str("id") != modelId) continue;
                if (string.IsNullOrWhiteSpace(apiKey)) item.Remove("api_key");
                else item["api_key"] = apiKey;
                break;
            }
        }
        Save();
    }

    public JsonObject Web
    {
        get
        {
            lock (_gate)
            {
                return (_root["web"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
            }
        }
    }

    public void SaveWeb(JsonObject web)
    {
        lock (_gate) _root["web"] = web.DeepClone();
        Save();
    }

    public string DataDir => AppPaths.DataDir;
}
