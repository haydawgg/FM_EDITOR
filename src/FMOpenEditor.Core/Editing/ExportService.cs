using System.Text;
using System.Text.Json;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>Exports any entity list (search results, squad, shortlist, youth intake) to CSV or JSON.</summary>
public static class ExportService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ToCsv(EditorSession session, IReadOnlyList<Entity> entities, IReadOnlyList<(string Key, string Header)> columns)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", columns.Select(c => EscapeCsv(c.Header))));
        foreach (var e in entities)
        {
            var values = new string[columns.Count];
            for (var i = 0; i < columns.Count; i++)
                values[i] = EscapeCsv(session.Format(e, columns[i].Key));
            sb.AppendLine(string.Join(",", values));
        }
        return sb.ToString();
    }

    public static string ToJson(EditorSession session, IReadOnlyList<Entity> entities, IReadOnlyList<(string Key, string Header)> columns)
    {
        var rows = new List<Dictionary<string, string>>(entities.Count);
        foreach (var e in entities)
        {
            var row = new Dictionary<string, string>(columns.Count + 1)
            {
                ["Id"] = e.Id.ToString(),
            };
            foreach (var (key, header) in columns)
                row[header] = session.Format(e, key);
            rows.Add(row);
        }
        return JsonSerializer.Serialize(rows, JsonOptions);
    }

    public static string DefaultExportFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FMOpenEditor", "exports");

    public static string SaveFile(string content, string baseName, string extension)
    {
        Directory.CreateDirectory(DefaultExportFolder);
        var safe = string.Concat(baseName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        if (string.IsNullOrWhiteSpace(safe)) safe = "export";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var path = Path.Combine(DefaultExportFolder, $"{safe}-{stamp}.{extension}");
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value == "—") return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }
}
