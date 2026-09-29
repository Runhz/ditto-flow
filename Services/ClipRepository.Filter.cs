using Microsoft.Data.Sqlite;
using DittoFlow.Models;

namespace DittoFlow.Services;

public sealed partial class ClipRepository
{
    /// <summary>列表查询与计数共用同一个 WHERE 构造，避免两份条件逻辑漂移。</summary>
    private sealed class FilterQuery
    {
        public List<string> Clauses { get; } = [];
        public Dictionary<string, object> Parameters { get; } = [];
        public string Where => Clauses.Count == 0 ? "1 = 1" : string.Join(" AND ", Clauses);

        public void Bind(SqliteCommand command)
        {
            foreach (var (name, value) in Parameters) command.Parameters.AddWithValue(name, value);
        }
    }

    private FilterQuery BuildFilter(string searchText, string filter)
    {
        var query = new FilterQuery();
        var keywords = searchText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < keywords.Length; i++)
        {
            var keyword = keywords[i];
            var name = $"$search_{i}";
            if (keyword.StartsWith('@') && keyword.Length > 1)
            {
                query.Clauses.Add($"c.source_app LIKE {name} ESCAPE '\\' COLLATE NOCASE");
                query.Parameters[name] = ToLikePattern(keyword[1..]);
            }
            else if (FullTextSearchEnabled && keyword.EnumerateRunes().Count() >= 3)
            {
                // trigram 索引覆盖正文、拼音、OCR 文字、来源和片段标题；整体加引号按字面短语匹配
                query.Clauses.Add($"c.id IN (SELECT rowid FROM clips_fts WHERE clips_fts MATCH {name})");
                query.Parameters[name] = "\"" + keyword.Replace("\"", "\"\"") + "\"";
            }
            else
            {
                // trigram 无法索引 1~2 个字符（如"微信""wx"），这类短词退回 LIKE
                query.Clauses.Add(
                    $"(c.text LIKE {name} ESCAPE '\\' COLLATE NOCASE OR c.source_app LIKE {name} ESCAPE '\\' COLLATE NOCASE" +
                    $" OR c.pinyin LIKE {name} ESCAPE '\\' COLLATE NOCASE OR c.ocr_text LIKE {name} ESCAPE '\\' COLLATE NOCASE" +
                    $" OR c.title LIKE {name} ESCAPE '\\' COLLATE NOCASE)");
                query.Parameters[name] = ToLikePattern(keyword);
            }
        }

        query.Clauses.Add(filter switch
        {
            "text" => "c.kind NOT IN ('image', 'file', 'snippet')",
            "image" => "c.kind = 'image'",
            "file" => "c.kind = 'file'",
            "favorite" => "c.is_favorite = 1 AND c.kind <> 'snippet'",
            "pinned" => "c.is_pinned = 1 AND c.kind <> 'snippet'",
            "snippet" => "c.kind = 'snippet'",
            _ => "c.kind <> 'snippet'"
        });
        return query;
    }

    private static string ToLikePattern(string keyword) =>
        "%" + keyword.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private static ClipItem ReadItem(SqliteDataReader reader)
    {
        var source = reader.GetString(3);
        return new ClipItem
        {
            Id = reader.GetInt64(0),
            Text = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            Kind = StorageToKind(reader.GetString(2)),
            SourceApp = string.IsNullOrWhiteSpace(source) ? "本机" : source,
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
            IsFavorite = reader.GetInt64(5) == 1,
            IsPinned = reader.GetInt64(6) == 1,
            TextLength = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
            ImageWidth = reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
            ImageHeight = reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
            Title = reader.IsDBNull(10) ? string.Empty : reader.GetString(10)
        };
    }

    private static string KindToStorage(ClipKind kind) => kind switch
    {
        ClipKind.Image => "image",
        ClipKind.File => "file",
        ClipKind.Code => "code",
        ClipKind.Link => "link",
        ClipKind.Color => "color",
        ClipKind.Snippet => "snippet",
        _ => "text"
    };

    private static ClipKind StorageToKind(string kind) => kind switch
    {
        "image" => ClipKind.Image,
        "file" => ClipKind.File,
        "code" => ClipKind.Code,
        "link" => ClipKind.Link,
        "color" => ClipKind.Color,
        "snippet" => ClipKind.Snippet,
        _ => ClipKind.Text
    };
}
