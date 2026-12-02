using System.Globalization;

namespace SimsOnline.DedicatedServer.Mirroring;

/// <summary>A frozen driver history and the live cursor it actually covers.</summary>
internal sealed class PresentationHistory : List<string>
{
    private sealed record Coverage(long Cursor, string[] Acquire);
    private readonly Dictionary<uint, Coverage> _covered = new();
    internal bool HasCoverage => _covered.Count > 0;
    internal long MaxCursor => _covered.Count == 0 ? -1 : _covered.Values.Max(c => c.Cursor);
    internal IReadOnlyCollection<uint> CoveredDrivers => _covered.Keys;

    public void Append(PresentationHistory other)
    {
        AddRange(other);
        foreach (var pair in other._covered) _covered[pair.Key] = pair.Value;
    }

    public void Cover(uint driver, long cursor, IReadOnlyList<string> history)
    {
        string[]? acquire = history.Select(line => line.Split('|')).FirstOrDefault(f =>
            f.Length >= 8 && f[0] == "0" && f[1] == "A"
            && uint.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint handle) && handle == driver
            && ulong.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && uint.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && uint.TryParse(f[5], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && ulong.TryParse(f[6], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && int.TryParse(f[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        if (acquire != null) _covered[driver] = new(cursor, acquire);
    }

    public List<string> FollowedBy(IReadOnlyList<string> held)
    {
        List<string> result = new(this);
        Dictionary<uint, Coverage> active = new(_covered);
        foreach (string line in held)
        {
            string[] f = line.Split('|');
            if (f.Length < 3 || !IsDriverKind(f[1])
                || !uint.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint driver)
                || !long.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out long seq)
                || !active.TryGetValue(driver, out Coverage? coverage))
            {
                result.Add(line);
                continue;
            }

            if ((seq > coverage.Cursor && f[1] == "A")
                || (seq == 0 && f[1] == "A" && !SameAcquire(coverage.Acquire, f)))
            {
                active.Remove(driver); // A new lifetime is never covered by the earlier snapshot.
                result.Add(line);
            }
            else if (seq > coverage.Cursor)
            {
                result.Add(line);
            }
            // Covered history already supplies seq-zero setup and the calls through its cursor.
        }
        return result;
    }

    private static bool SameAcquire(string[] left, string[] right) =>
        right.Length >= 8 && Enumerable.Range(2, 6).All(i => left[i] == right[i]);

    private static bool IsDriverKind(string kind) => kind is
        "A" or "AS" or "S" or "P" or "Ps" or "Pn" or "Ph" or "E" or "R" or "X" or "AW";
}
