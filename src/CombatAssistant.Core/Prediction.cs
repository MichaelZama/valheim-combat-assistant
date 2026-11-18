namespace CombatAssistant.Core;

/// <summary>Minimal double-precision vector, so the prediction math does not depend on Unity.</summary>
public readonly record struct Vector3d(double X, double Y, double Z)
{
    public bool Finite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    public double LengthSquared => X * X + Y * Y + Z * Z;

    public static Vector3d operator +(Vector3d a, Vector3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vector3d operator -(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vector3d operator *(Vector3d a, double scale) => new(a.X * scale, a.Y * scale, a.Z * scale);
    public static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
}

/// <summary>
/// When will a projectile touch the player? Positions and velocities are relative to the player,
/// and the player is approximated by a sphere. A null result means "no contact proven by this model".
/// </summary>
public static class ProjectilePrediction
{
    /// <summary>First time a point moving in a straight line enters a sphere of <paramref name="radius"/> around the origin.</summary>
    /// <param name="position">Projectile position relative to the player.</param>
    /// <param name="velocity">Projectile velocity relative to the player.</param>
    /// <param name="horizon">Look no further than this many seconds ahead.</param>
    public static double? Linear(Vector3d position, Vector3d velocity, double radius, double horizon)
    {
        if (!position.Finite || !velocity.Finite
            || !double.IsFinite(radius) || radius < 0
            || !double.IsFinite(horizon) || horizon < 0)
            return null;

        // Solve |position + velocity * t|^2 = radius^2, i.e. a*t^2 + b*t + c = 0.
        double c = position.LengthSquared - radius * radius;
        double a = velocity.LengthSquared;
        double b = 2 * Vector3d.Dot(position, velocity);
        if (!double.IsFinite(c) || !double.IsFinite(a) || !double.IsFinite(b))
            return null;

        if (c <= 0)
            return 0; // already touching
        if (a <= 1e-20 || b >= 0)
            return null; // not moving, or moving away

        double discriminant = b * b - 4 * a * c;
        if (discriminant < 0 || !double.IsFinite(discriminant))
            return null; // passes by

        // Numerically stable form of the smaller root: avoids cancellation for fast, near-miss projectiles.
        double q = -0.5 * (b - Math.Sqrt(discriminant));
        double firstContact = c / q;
        return double.IsFinite(firstContact) && firstContact >= 0 && firstContact <= horizon ? firstContact : null;
    }

    /// <summary>
    /// First possible contact for a projectile under constant acceleration (gravity).
    /// The arc is split into straight chords and each chord is tested against a sphere grown by the
    /// largest possible gap between arc and chord, so a real contact is never missed (it may report
    /// a contact slightly early). This is not an exact swept-capsule collision.
    /// </summary>
    /// <param name="tolerance">Largest allowed gap between the arc and its chords, in meters.</param>
    public static double? Ballistic(Vector3d position, Vector3d velocity, Vector3d acceleration, double radius, double horizon, double tolerance = .001)
    {
        if (!position.Finite || !velocity.Finite || !acceleration.Finite
            || !double.IsFinite(radius) || radius < 0
            || !double.IsFinite(horizon) || horizon < 0
            || !double.IsFinite(tolerance) || tolerance <= 0)
            return null;

        double accelerationLength = Math.Sqrt(acceleration.LengthSquared);
        if (!double.IsFinite(accelerationLength))
            return null;
        if (accelerationLength <= 1e-12)
            return Linear(position, velocity, radius, horizon);

        // The gap between a parabola and its chord over dt is at most |acceleration| * dt^2 / 8.
        double step = Math.Sqrt(8 * tolerance / accelerationLength);
        double segmentsNeeded = Math.Ceiling(horizon / step);
        if (segmentsNeeded > 4096)
            return null; // too expensive; the caller treats the threat as not covered

        int segments = Math.Max(1, (int)segmentsNeeded);
        step = horizon / segments;
        if (step == 0)
            return Linear(position, velocity, radius, 0);

        double chordGap = accelerationLength * step * step / 8;
        for (int i = 0; i < segments; i++)
        {
            double start = i * step;
            double end = start + step;
            Vector3d from = PositionAt(position, velocity, acceleration, start);
            Vector3d to = PositionAt(position, velocity, acceleration, end);

            double? contact = Linear(from, (to - from) * (1 / step), radius + chordGap, step);
            if (contact.HasValue)
                return start + contact.Value;
        }
        return null;
    }

    private static Vector3d PositionAt(Vector3d position, Vector3d velocity, Vector3d acceleration, double time) =>
        position + velocity * time + acceleration * (.5 * time * time);
}

/// <summary>
/// Keeps the incoming hits, one entry per <see cref="ThreatKey"/> (so the same hit is never counted twice).
/// When it is full or receives bad data it marks coverage as incomplete, which stops new actions.
/// </summary>
public sealed class ThreatTracker
{
    private readonly int capacity;
    private readonly Dictionary<ThreatKey, Threat> threats = new();

    public ThreatTracker(int capacity = 64)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    /// <summary>False once a threat was dropped; stays false until <see cref="Reset"/>.</summary>
    public bool CoverageComplete { get; private set; } = true;

    public void Add(Threat threat)
    {
        if (!SnapshotGuard.ThreatValid(threat))
        {
            CoverageComplete = false;
            return;
        }
        if (!threats.ContainsKey(threat.Key) && threats.Count >= capacity)
        {
            CoverageComplete = false;
            return;
        }
        threats[threat.Key] = threat;
    }

    public void Invalidate(ThreatKey key) => threats.Remove(key);

    /// <summary>Drops threats from other epochs or already over, and returns the rest in a stable order.</summary>
    public Threat[] Capture(long epoch, double now)
    {
        if (epoch < 0 || !double.IsFinite(now) || now < 0)
        {
            CoverageComplete = false;
            return [];
        }

        var expired = threats
            .Where(entry => entry.Key.Epoch != epoch || entry.Value.Late < now)
            .Select(entry => entry.Key)
            .ToArray();
        foreach (ThreatKey key in expired)
            threats.Remove(key);

        return threats.Values
            .OrderBy(threat => threat.Early)
            .ThenBy(threat => threat.Key.SourceId, StringComparer.Ordinal)
            .ThenBy(threat => threat.Key.Generation)
            .ThenBy(threat => threat.Key.AttackSequence)
            .ThenBy(threat => threat.Key.HitIndex)
            .ToArray();
    }

    public void Reset()
    {
        threats.Clear();
        CoverageComplete = true;
    }
}
