using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace LocalAIAgent.Core;

public sealed class ConversationRecord
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public double CreatedAt { get; init; }
    public double UpdatedAt { get; init; }
}

public sealed class WorkspaceEntry
{
    public string Path { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Note { get; set; } = "";

    public WorkspaceEntry Clone() => new() { Path = Path, Enabled = Enabled, Note = Note };

    public JsonObject ToJson()
    {
        var node = new JsonObject { ["path"] = Path, ["enabled"] = Enabled, ["note"] = Note };
        return node;
    }
}

public sealed class SearchHit
{
    public string Title { get; init; } = "";
    public string Cid { get; init; } = "";
    public JsonObject Payload { get; init; } = new();
    public double CreatedAt { get; init; }
}

/// <summary>SQLite：会话 + 完整消息（history / transcript），表结构与 Python 版一致。</summary>
public sealed class HistoryStore : IDisposable
{
    private readonly object _gate = new();
    private readonly SqliteConnection _conn;

    public string Path { get; }

    public HistoryStore(string dbPath)
    {
        Path = dbPath;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dbPath)!);
        _conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared");
        _conn.Open();
        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA busy_timeout=15000;");
        Execute(@"
            CREATE TABLE IF NOT EXISTS conversations (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                created_at REAL NOT NULL,
                updated_at REAL NOT NULL
            );");
        Execute(@"
            CREATE TABLE IF NOT EXISTS messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                conversation_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                payload TEXT NOT NULL,
                created_at REAL NOT NULL
            );");
        Execute("CREATE INDEX IF NOT EXISTS idx_messages_conv ON messages(conversation_id, kind, id);");
        try
        {
            Execute("ALTER TABLE conversations ADD COLUMN workspaces TEXT;");
        }
        catch (SqliteException)
        {
            // 列已存在
        }
    }

    private void Execute(string sql)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    // ---------------- 会话 ----------------
    public string EnsureConversation()
    {
        var list = ListConversations();
        return list.Count > 0 ? list[0].Id : CreateConversation();
    }

    public List<ConversationRecord> ListConversations(int limit = 200)
    {
        lock (_gate)
        {
            var result = new List<ConversationRecord>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, title, created_at, updated_at FROM conversations ORDER BY updated_at DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new ConversationRecord
                {
                    Id = reader.GetString(0),
                    Title = reader.GetString(1),
                    CreatedAt = reader.GetDouble(2),
                    UpdatedAt = reader.GetDouble(3),
                });
            }
            return result;
        }
    }

    public string CreateConversation(string title = "新对话", IReadOnlyList<WorkspaceEntry>? workspaces = null)
    {
        var cid = Guid.NewGuid().ToString("N");
        var now = Now();
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO conversations(id, title, created_at, updated_at, workspaces) VALUES ($id,$title,$created,$updated,$ws)";
            cmd.Parameters.AddWithValue("$id", cid);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$created", now);
            cmd.Parameters.AddWithValue("$updated", now);
            cmd.Parameters.AddWithValue("$ws", workspaces is null
                ? DBNull.Value
                : WorkspacesJson(workspaces));
            cmd.ExecuteNonQuery();
        }
        return cid;
    }

    private static string WorkspacesJson(IReadOnlyList<WorkspaceEntry> workspaces)
    {
        var array = new JsonArray();
        foreach (var item in workspaces) array.Add(item.ToJson());
        return JsonUtil.SerializeCompact(array);
    }

    public List<WorkspaceEntry> GetWorkspaces(string cid)
    {
        string? raw = null;
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT workspaces FROM conversations WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", cid);
            var value = cmd.ExecuteScalar();
            if (value is string text) raw = text;
        }
        var result = new List<WorkspaceEntry>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        try
        {
            if (JsonNode.Parse(raw) is not JsonArray array) return result;
            foreach (var node in array)
            {
                if (node is not JsonObject item) continue;
                result.Add(new WorkspaceEntry
                {
                    Path = item.Str("path"),
                    Enabled = item.Bool("enabled", true),
                    Note = item.Str("note"),
                });
            }
        }
        catch
        {
            // 忽略损坏的工作区数据
        }
        return result;
    }

    public void SetWorkspaces(string cid, IReadOnlyList<WorkspaceEntry> workspaces)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE conversations SET workspaces = $ws, updated_at = $updated WHERE id = $id";
            cmd.Parameters.AddWithValue("$ws", WorkspacesJson(workspaces));
            cmd.Parameters.AddWithValue("$updated", Now());
            cmd.Parameters.AddWithValue("$id", cid);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteConversation(string cid)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM messages WHERE conversation_id = $id; DELETE FROM conversations WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", cid);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetTitle(string cid, string title)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE conversations SET title = $title, updated_at = $updated WHERE id = $id";
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$updated", Now());
            cmd.Parameters.AddWithValue("$id", cid);
            cmd.ExecuteNonQuery();
        }
    }

    public string TitleOf(string cid)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT title FROM conversations WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", cid);
            return cmd.ExecuteScalar() as string ?? "";
        }
    }

    public void ClearMessages(string cid)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText =
                "DELETE FROM messages WHERE conversation_id = $id; UPDATE conversations SET updated_at = $updated WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", cid);
            cmd.Parameters.AddWithValue("$updated", Now());
            cmd.ExecuteNonQuery();
        }
    }

    // ---------------- 消息 ----------------
    public void Append(string cid, string kind, JsonObject payload)
    {
        var now = Now();
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO messages(conversation_id, kind, payload, created_at) VALUES ($cid,$kind,$payload,$created);" +
                "UPDATE conversations SET updated_at = $created WHERE id = $cid;";
            cmd.Parameters.AddWithValue("$cid", cid);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$payload", JsonUtil.SerializeCompact(payload));
            cmd.Parameters.AddWithValue("$created", now);
            cmd.ExecuteNonQuery();
        }
    }

    public List<JsonObject> Load(string cid, string kind)
    {
        var rows = new List<string>();
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText =
                "SELECT payload FROM messages WHERE conversation_id = $cid AND kind = $kind ORDER BY id";
            cmd.Parameters.AddWithValue("$cid", cid);
            cmd.Parameters.AddWithValue("$kind", kind);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add(reader.GetString(0));
        }
        var result = new List<JsonObject>();
        foreach (var row in rows)
        {
            var obj = JsonUtil.TryParseObject(row);
            if (obj is not null) result.Add(obj);
        }
        return result;
    }

    /// <summary>整段替换（用于修复历史里不成对的 tool 消息）。</summary>
    public void Replace(string cid, string kind, IReadOnlyList<JsonObject> entries)
    {
        var now = Now();
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            using (var delete = _conn.CreateCommand())
            {
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM messages WHERE conversation_id = $cid AND kind = $kind";
                delete.Parameters.AddWithValue("$cid", cid);
                delete.Parameters.AddWithValue("$kind", kind);
                delete.ExecuteNonQuery();
            }
            foreach (var entry in entries)
            {
                using var insert = _conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText =
                    "INSERT INTO messages(conversation_id, kind, payload, created_at) VALUES ($cid,$kind,$payload,$created)";
                insert.Parameters.AddWithValue("$cid", cid);
                insert.Parameters.AddWithValue("$kind", kind);
                insert.Parameters.AddWithValue("$payload", JsonUtil.SerializeCompact(entry));
                insert.Parameters.AddWithValue("$created", now);
                insert.ExecuteNonQuery();
            }
            using (var touch = _conn.CreateCommand())
            {
                touch.Transaction = tx;
                touch.CommandText = "UPDATE conversations SET updated_at = $updated WHERE id = $cid";
                touch.Parameters.AddWithValue("$updated", now);
                touch.Parameters.AddWithValue("$cid", cid);
                touch.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<string> ConversationIds()
    {
        lock (_gate)
        {
            var result = new List<string>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM conversations";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    public List<SearchHit> Search(string keyword, int limit = 10)
    {
        var escaped = keyword.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        limit = Math.Clamp(limit, 1, 50);
        var rows = new List<(string Title, string Cid, string Payload, double Created)>();
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText =
                "SELECT c.title, c.id, m.payload, m.created_at FROM messages m " +
                "JOIN conversations c ON c.id = m.conversation_id " +
                "WHERE m.kind = 'transcript' AND m.payload LIKE $pattern ESCAPE '\\' " +
                "ORDER BY m.id DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$pattern", "%" + escaped + "%");
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3)));
            }
        }
        var result = new List<SearchHit>();
        foreach (var row in rows)
        {
            var payload = JsonUtil.TryParseObject(row.Payload);
            if (payload is null) continue;
            result.Add(new SearchHit
            {
                Title = row.Title, Cid = row.Cid, Payload = payload, CreatedAt = row.Created,
            });
        }
        return result;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                _conn.Close();
                _conn.Dispose();
            }
            catch
            {
                // 忽略关闭异常
            }
        }
    }
}
