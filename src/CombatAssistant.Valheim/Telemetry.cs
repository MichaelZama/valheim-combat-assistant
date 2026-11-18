using System.Globalization;
using System.IO;
using System.Text;

namespace CombatAssistant.Valheim;

// Opt-in local JSONL log. Anonymous session id, no names, chat, IP or world positions. No network.
internal sealed class Telemetry : IDisposable
{
    private readonly string directory;
    private readonly long maxBytes;
    private readonly string session = Guid.NewGuid().ToString("N").Substring(0, 12);
    private StreamWriter? writer;
    private long written;
    public bool Enabled { get; }

    public Telemetry(string directory, bool enabled, int maxMegabytes)
    {
        this.directory = directory;
        Enabled = enabled && maxMegabytes > 0;
        maxBytes = Math.Max(1, maxMegabytes) * 1024L * 1024L / 2; // two files: current + rotated
    }

    private void Open()
    {
        Directory.CreateDirectory(directory);
        var current = Path.Combine(directory, "telemetry.jsonl");
        if (File.Exists(current) && new FileInfo(current).Length >= maxBytes)
        {
            var old = Path.Combine(directory, "telemetry.1.jsonl");
            if (File.Exists(old)) File.Delete(old);
            File.Move(current, old);
        }
        writer = new StreamWriter(current, append: true, Encoding.UTF8) { AutoFlush = false };
        written = File.Exists(current) ? new FileInfo(current).Length : 0;
    }

    private static string Json(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        double d => double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("0.####", CultureInfo.InvariantCulture),
        float f => Json((double)f),
        int or long => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        _ => "\"" + value.ToString()!.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
    };

    public void Write(string kind, long epoch, params object?[] values)
    {
        if (!Enabled) return;
        try
        {
            if (writer is null || written >= maxBytes) { writer?.Dispose(); writer = null; Open(); }
            var line = "{\"schema\":1,\"session\":\"" + session + "\",\"kind\":" + Json(kind) + ",\"epoch\":" + epoch +
                ",\"t\":" + Json(UnityEngine.Time.timeAsDouble) + ",\"v\":[" + string.Join(",", values.Select(Json)) + "]}";
            writer!.WriteLine(line);
            written += line.Length + 2;
        }
        catch (Exception) { /* telemetry never affects the game */ }
    }

    public void Flush() { try { writer?.Flush(); } catch (Exception) { } }
    public void Dispose() { try { writer?.Dispose(); } catch (Exception) { } writer = null; }
}
