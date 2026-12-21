using System.Diagnostics;

namespace HamptonHawksPlantSales.Infrastructure.Services;

/// <summary>
/// Failed admin-PIN attempts per client address, shared by <c>AdminPinActionFilter</c>
/// (PIN-gated routes) and <see cref="AdminPinGuard"/> (X-Admin-Pin override headers), so
/// one client's total guessing is capped across both paths while another station's
/// correct PIN is never blocked by it. The window runs on a monotonic clock, so a wall
/// clock change cannot lengthen or cut short a lockout.
/// </summary>
public static class AdminPinFailures
{
    public const int MaxFailuresPerWindow = 30;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int PruneAbove = 1024;

    private sealed class Entry
    {
        public long StartedAt;
        public int Count;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new();

    /// <summary>Monotonic time source; tests replace it.</summary>
    public static Func<TimeSpan> Elapsed { get; set; } = () => Stopwatch.GetElapsedTime(0);

    private static long NowTicks() => Elapsed().Ticks;

    public static bool IsLockedOut(string clientKey)
    {
        lock (Gate)
        {
            return Live(clientKey, out var entry) && entry.Count >= MaxFailuresPerWindow;
        }
    }

    public static void RecordFailure(string clientKey)
    {
        lock (Gate)
        {
            if (Entries.Count > PruneAbove)
            {
                var now = NowTicks();
                foreach (var key in Entries.Where(e => now - e.Value.StartedAt >= Window.Ticks).Select(e => e.Key).ToList())
                    Entries.Remove(key);
            }

            if (!Live(clientKey, out var entry))
            {
                entry = new Entry { StartedAt = NowTicks() };
                Entries[clientKey] = entry;
            }
            entry.Count++;
        }
    }

    private static bool Live(string clientKey, out Entry entry)
    {
        if (Entries.TryGetValue(clientKey, out entry!))
        {
            if (NowTicks() - entry.StartedAt < Window.Ticks)
                return true;
            Entries.Remove(clientKey);
        }
        return false;
    }

    public static void ResetForTests()
    {
        lock (Gate)
        {
            Entries.Clear();
            Elapsed = () => Stopwatch.GetElapsedTime(0);
        }
    }
}
