using System.Text;
using System.Text.Json.Nodes;

namespace EplanMcp.Server;

/// <summary>追加式审计日志：每行一个 JSON 对象。写入失败只报 stderr，不中断工具调用。</summary>
public sealed class AuditLog
{
    private readonly string _path;
    private readonly object _lock = new();

    public AuditLog(string path) => _path = path;

    public void Write(JsonObject entry)
    {
        try
        {
            lock (_lock)
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                // 无 BOM UTF-8：JSONL 首行带 BOM 会让严格 JSON 解析器报错。
                File.AppendAllText(_path, entry.ToJsonString() + "\n", new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[eplan-mcp] 审计日志写入失败：{ex.Message}");
        }
    }
}
