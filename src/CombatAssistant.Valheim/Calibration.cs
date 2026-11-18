using System.IO;
using CombatAssistant.Core;
using System.Globalization;
using System.Text;

namespace CombatAssistant.Valheim;

// CAL records gathered while playing. Nothing here changes the game: samples come from observed requests,
// observed invincibility flags and observed damage RPCs on the local player.
[Serializable]
internal sealed class AttackSamples
{
    public string key = "";
    public int starts;      // resolved attempts aimed at the local player (hit, or miss while still in reach)
    public int hits;        // of which a correlated damage RPC reached the local player
    public int dodgeableHits;
    public float maxDamage;  // largest HP loss actually observed from this attack (after armor, block, resistances)
    public List<float> delays = new();
}

[Serializable]
internal sealed class DodgeSamples
{
    public List<float> latency = new();   // request -> first invincible observation
    public List<float> invincible = new(); // duration of observed invincibility
    public List<float> distance = new();   // horizontal displacement during the dodge
}

[Serializable]
internal sealed class ProfileFile
{
    public int schemaVersion = 1;
    public string buildKey = "";
    public List<AttackSamples> attacks = new();
    public DodgeSamples dodge = new();
}

internal readonly struct AttackProfile
{
    public readonly double Early, Late, Confidence;
    public readonly bool Dodgeable;
    public AttackProfile(double early, double late, double confidence, bool dodgeable)
    {
        Early = early;
        Late = late;
        Confidence = confidence;
        Dodgeable = dodgeable;
    }
}

internal sealed class CalibrationStore
{
    private const int MaxSamples = 400, MaxProfiles = 256;
    private readonly string path;
    private readonly ProfileFile data;
    private readonly Dictionary<string, AttackSamples> byKey = new(StringComparer.Ordinal);
    private readonly List<string> recent = new();
    private bool dirty;
    public int MinSamples { get; set; } = 10;
    public int MinAttempts { get; set; } = 5;
    public double MinConfidence { get; set; } = 0.85;
    public Action<string>? Log { get; set; }
    public double Margin { get; set; } = 0.02;
    // A dodge that waited in the vanilla queue (requested during an attack, in the air...) is not request latency.
    public const float QueuedLatency = 0.1f;

    public CalibrationStore(string directory, string buildKey)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, buildKey + ".json");
        data = new ProfileFile { buildKey = buildKey };
        try
        {
            if (File.Exists(path))
            {
                var loaded = ProfileJson.Read(File.ReadAllText(path));
                // A profile for another build is never reused.
                if (loaded is { schemaVersion: 1 } && loaded.buildKey == buildKey) data = loaded;
            }
        }
        catch (Exception) { /* corrupt file: start empty, keep the old file untouched until next save */ }
        data.attacks ??= new();
        data.dodge ??= new();
        foreach (var a in data.attacks) if (!string.IsNullOrEmpty(a.key) && a.delays is not null) byKey[a.key] = a;
    }

    public string FilePath => path;
    public int ProfileCount => byKey.Count;
    public int DodgeSampleCount => Math.Min(data.dodge.latency.Count, data.dodge.invincible.Count);

    private AttackSamples? Get(string key, bool create)
    {
        if (byKey.TryGetValue(key, out var s)) return s;
        if (!create || byKey.Count >= MaxProfiles) return null;
        s = new AttackSamples { key = key };
        byKey[key] = s;
        data.attacks.Add(s);
        return s;
    }

    private static void Push(List<float> list, float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value)) return;
        if (list.Count >= MaxSamples) list.RemoveAt(0);
        list.Add(value);
    }

    private void Touch(string key)
    {
        recent.Remove(key);
        recent.Insert(0, key);
        if (recent.Count > 8) recent.RemoveAt(recent.Count - 1);
    }

    public void RecordStart(string key) { var s = Get(key, true); if (s is null) return; s.starts++; Touch(key); dirty = true; }
    // Timing sample. Melee: Attack.Start -> Attack.OnAttackTrigger (every attack, hit or miss).
    // Projectiles: residual of the observed hit against the predicted contact (may be negative).
    public void RecordTiming(string key, float delay)
    {
        var s = Get(key, true);
        if (s is null || delay < -2 || delay > 10) return;
        Push(s.delays, delay);
        Touch(key);
        dirty = true;
        LogProgress(s);
    }

    public void RecordHit(string key, bool dodgeable)
    {
        var s = Get(key, true);
        if (s is null) return;
        s.hits++;
        if (dodgeable) s.dodgeableHits++;
        Touch(key);
        dirty = true;
        LogProgress(s);
    }

    private void LogProgress(AttackSamples s)
    {
        bool counted = s.delays.Count >= MinSamples && s.starts >= MinAttempts;
        double rate = s.starts > 0 ? (double)s.hits / s.starts : 0;
        var verdict = !counted ? ""
            : rate >= MinConfidence ? $" -> ready ({rate:P0})"
            : $" -> precision {rate:P0} below {MinConfidence:P0}: not dodged";
        Log?.Invoke($"Calibration {s.key}: timing {Math.Min(s.delays.Count, MinSamples)}/{MinSamples}, "
            + $"attempts {Math.Min(s.starts, MinAttempts)}/{MinAttempts}, hits {s.hits}/{s.starts}" + verdict);
    }
    public void RecordDamage(string key, float damage)
    {
        var s = Get(key, false);
        if (s is null || !(damage > s.maxDamage) || float.IsInfinity(damage)) return;
        s.maxDamage = damage;
        dirty = true;
    }

    public float MaxDamage(string key) => byKey.TryGetValue(key, out var s) ? s.maxDamage : 0;

    // Remote attackers (simulated by another client): the start is the replicated animation trigger, the end the
    // damage RPC. Their delay = locally calibrated attack delay + network skew; the skew is attack-independent and
    // is pooled under one key.
    public const string NetworkKey = "net|remote";

    public double? Median(string key) => byKey.TryGetValue(key, out var s) && s.delays.Count >= MinSamples ? Quantile(s.delays, .5) : null;

    public void RecordNetwork(float residual)
    {
        var s = Get(NetworkKey, true);
        if (s is null || residual < -1 || residual > 2) return;
        Push(s.delays, residual);
        dirty = true;
        Log?.Invoke($"Network calibration (enemies of other clients): {Math.Min(s.delays.Count, MinSamples)}/{MinSamples} "
            + $"(offset {residual:+0.000;-0.000}s)");
    }

    public bool TryNetwork(out double early, out double late)
    {
        early = late = 0;
        if (!byKey.TryGetValue(NetworkKey, out var s) || s.delays.Count < MinSamples) return false;
        early = Quantile(s.delays, .02) - Margin;
        late = Quantile(s.delays, .98) + Margin;
        return true;
    }

    public int NetworkSamples => byKey.TryGetValue(NetworkKey, out var s) ? s.delays.Count : 0;

    public void RecordDodge(float latency, float invincible, float distance)
    {
        if (latency < 0 || latency > QueuedLatency || invincible <= 0 || invincible > 2) return;
        Push(data.dodge.latency, latency);
        Push(data.dodge.invincible, invincible);
        if (distance > 0 && distance < 20) Push(data.dodge.distance, distance);
        dirty = true;
        if (DodgeSampleCount == MinSamples)
            Log?.Invoke($"Dodge calibration complete ({DodgeSampleCount} samples)");
    }

    private static double Quantile(List<float> values, double q)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return double.NaN;
        var pos = q * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    // Statistical bounds (p02/p98 widened by Margin); not a guarantee. Starts are counted only when aimed at the
    // local player, so confidence = observed hit rate of comparable starts.
    public bool TryAttack(string key, out AttackProfile profile, out string reason)
    {
        profile = default;
        if (!byKey.TryGetValue(key, out var s)) { reason = "NoSamples"; return false; }
        if (s.delays.Count < MinSamples || s.starts < MinAttempts)
        {
            reason = $"Calibrating {s.delays.Count}/{MinSamples} {s.starts}/{MinAttempts}";
            return false;
        }
        double confidence = s.starts <= 0 ? 0 : Math.Min(1.0, (double)s.hits / s.starts);
        profile = new AttackProfile(Quantile(s.delays, .02) - Margin, Quantile(s.delays, .98) + Margin, confidence,
            s.dodgeableHits == s.hits);
        reason = "Calibrated";
        return true;
    }

    // Timing window for one attack. Projectiles without enough own samples fall back to the residuals pooled over all
    // projectile types (same physical prediction model). Confidence is 0 while the attack's precision is unknown:
    // such a threat can only be dodged through the heavy/lethal override.
    public bool TryWindow(string key, out AttackProfile profile)
    {
        profile = default;
        byKey.TryGetValue(key, out var s);
        List<float>? source = s is not null && s.delays.Count >= MinSamples ? s.delays : null;
        if (source is null && key.StartsWith("proj|", StringComparison.Ordinal))
        {
            var pooled = byKey.Values.Where(a => a.key.StartsWith("proj|", StringComparison.Ordinal)).SelectMany(a => a.delays).ToList();
            if (pooled.Count >= MinSamples) source = pooled;
        }
        if (source is null) return false;
        double confidence = s is not null && s.starts >= MinAttempts ? Math.Min(1.0, (double)s.hits / s.starts) : 0;
        bool dodgeable = s is null || s.hits == 0 || s.dodgeableHits == s.hits;
        profile = new AttackProfile(Quantile(source, .02) - Margin, Quantile(source, .98) + Margin, confidence, dodgeable);
        return true;
    }

    // Most recently seen attack keys first, for the overlay and the log.
    public IEnumerable<(string Key, int Samples, int Hits, int Starts)> Recent(int count) =>
        recent.Take(count).Select(k => byKey.TryGetValue(k, out var s) ? (k, s.delays.Count, s.hits, s.starts) : (k, 0, 0, 0));

    public (int Samples, int Hits, int Starts) Stats(string key) =>
        byKey.TryGetValue(key, out var s) ? (s.delays.Count, s.hits, s.starts) : (0, 0, 0);

    // Conservative: latency min/max are the observed extremes, invincibility end is the shortest observed duration.
    public Timing? DodgeTiming(double margin)
    {
        var d = data.dodge;
        var latency = d.latency.Where(x => x <= QueuedLatency).ToList();
        if (latency.Count < MinSamples || d.invincible.Count < MinSamples) return null;
        return new Timing(Math.Max(0, latency.Min()), latency.Max(), 0, d.invincible.Min(), margin, true);
    }

    public double? DodgeDistance() => data.dodge.distance.Count >= Math.Min(10, MinSamples) ? Quantile(data.dodge.distance, .9) : null;

    public void SaveIfDirty()
    {
        if (!dirty) return;
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, ProfileJson.Write(data));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            dirty = false;
        }
        catch (Exception) { /* retried on the next save; never throws into the game loop */ }
    }
}

// Hand-written codec: Unity's JsonUtility silently drops nested lists/classes declared in a plugin assembly
// (observed in game on 2026-11-17: only schemaVersion and buildKey were written).
internal static class ProfileJson
{
    private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);
    private static string Arr(List<float> v) => "[" + string.Join(",", v.Select(F)) + "]";
    private static string Str(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Write(ProfileFile d)
    {
        const string nl = "\n";
        var sb = new StringBuilder();
        sb.Append("{").Append(nl).Append("  \"schemaVersion\": ").Append(d.schemaVersion).Append(",").Append(nl)
          .Append("  \"buildKey\": ").Append(Str(d.buildKey)).Append(",").Append(nl)
          .Append("  \"dodge\": {\"latency\": ").Append(Arr(d.dodge.latency)).Append(", \"invincible\": ").Append(Arr(d.dodge.invincible))
          .Append(", \"distance\": ").Append(Arr(d.dodge.distance)).Append("},").Append(nl).Append("  \"attacks\": [");
        for (int i = 0; i < d.attacks.Count; i++)
        {
            var a = d.attacks[i];
            sb.Append(i == 0 ? "" : ",").Append(nl).Append("    {\"key\": ").Append(Str(a.key)).Append(", \"starts\": ").Append(a.starts)
              .Append(", \"hits\": ").Append(a.hits)
              .Append(", \"dodgeableHits\": ").Append(a.dodgeableHits)
              .Append(", \"maxDamage\": ").Append(F(a.maxDamage))
              .Append(", \"delays\": ").Append(Arr(a.delays)).Append('}');
        }
        return sb.Append(nl).Append("  ]").Append(nl).Append("}").Append(nl).ToString();
    }

    public static ProfileFile? Read(string text)
    {
        int i = 0;
        if (Parse(text, ref i) is not Dictionary<string, object?> root) return null;
        var d = new ProfileFile
        {
            schemaVersion = (int)(root.TryGetValue("schemaVersion", out var v) && v is double n ? n : 0),
            buildKey = root.TryGetValue("buildKey", out var k) && k is string bk ? bk : ""
        };
        List<float> Floats(object? o) => o is List<object?> l ? l.OfType<double>().Select(x => (float)x).ToList() : new();
        if (root.TryGetValue("dodge", out var dg) && dg is Dictionary<string, object?> dodge)
        {
            dodge.TryGetValue("latency", out var la); dodge.TryGetValue("invincible", out var iv); dodge.TryGetValue("distance", out var di);
            d.dodge = new DodgeSamples { latency = Floats(la), invincible = Floats(iv), distance = Floats(di) };
        }
        if (root.TryGetValue("attacks", out var at) && at is List<object?> attacks)
            foreach (var o in attacks.OfType<Dictionary<string, object?>>())
            {
                int I(string name) => o.TryGetValue(name, out var x) && x is double dv ? (int)dv : 0;
                o.TryGetValue("delays", out var dl);
                d.attacks.Add(new AttackSamples
                {
                    key = o.TryGetValue("key", out var kk) && kk is string ks ? ks : "",
                    starts = I("starts"),
                    hits = I("hits"),
                    dodgeableHits = I("dodgeableHits"),
                    maxDamage = o.TryGetValue("maxDamage", out var md) && md is double mdd ? (float)mdd : 0,
                    delays = Floats(dl),
                });
            }
        return d;
    }

    private static void Ws(string t, ref int i) { while (i < t.Length && char.IsWhiteSpace(t[i])) i++; }

    private static object? Parse(string t, ref int i)
    {
        Ws(t, ref i);
        if (i >= t.Length) throw new FormatException("eof");
        char c = t[i];
        if (c == '{')
        {
            var obj = new Dictionary<string, object?>(StringComparer.Ordinal); i++;
            Ws(t, ref i);
            if (t[i] == '}') { i++; return obj; }
            while (true)
            {
                Ws(t, ref i);
                var key = (string)Parse(t, ref i)!;
                Ws(t, ref i); if (t[i++] != ':') throw new FormatException(":");
                obj[key] = Parse(t, ref i);
                Ws(t, ref i);
                if (t[i] == ',') { i++; continue; }
                if (t[i++] == '}') return obj;
                throw new FormatException("}");
            }
        }
        if (c == '[')
        {
            var list = new List<object?>(); i++;
            Ws(t, ref i);
            if (t[i] == ']') { i++; return list; }
            while (true)
            {
                list.Add(Parse(t, ref i));
                Ws(t, ref i);
                if (t[i] == ',') { i++; continue; }
                if (t[i++] == ']') return list;
                throw new FormatException("]");
            }
        }
        if (c == '"')
        {
            var sb = new StringBuilder(); i++;
            while (t[i] != '"') { if (t[i] == '\\') i++; sb.Append(t[i++]); }
            i++;
            return sb.ToString();
        }
        int start = i;
        while (i < t.Length && "+-0123456789.eE".IndexOf(t[i]) >= 0) i++;
        if (i == start)
        {
            foreach (var lit in new[] { "true", "false", "null" })
                if (string.CompareOrdinal(t, i, lit, 0, lit.Length) == 0) { i += lit.Length; return lit == "null" ? null : lit == "true"; }
            throw new FormatException("token");
        }
        return double.Parse(t.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
