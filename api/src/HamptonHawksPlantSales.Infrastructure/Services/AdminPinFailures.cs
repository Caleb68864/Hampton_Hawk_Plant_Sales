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

    /// <summary>
    /// The lockout bucket for a client address. An IPv4-mapped IPv6 address
    /// (::ffff:a.b.c.d) is the same client as a.b.c.d, and an IPv6 client owns a whole
    /// /64, so rotating the low 64 bits must not hand out a fresh budget per guess.
    /// </summary>
    public static string KeyFor(System.Net.IPAddress? address)
    {
        if (address == null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes).ToString() + "/64";
    }

    private static long NowTicks() => Elapsed().Ticks;

    public static bool IsLockedOut(string clientKey)
    {
        lock (Gate)
        {
            return Live(clientKey, out var entry) && entry.Count >= MaxFailuresPerWindow;
        }
    }

    /// <summary>
    /// Counts one attempt against the client's budget before its PIN is compared, in a
    /// single step, so a burst of concurrent guesses cannot all slip past the limit.
    /// Returns false (and counts nothing) when the client is already locked out. A
    /// correct PIN must call <see cref="Refund"/> so only failures end up counted.
    /// </summary>
    public static bool TryReserve(string clientKey)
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
            if (entry.Count >= MaxFailuresPerWindow)
                return false;
            entry.Count++;
            return true;
        }
    }

    /// <summary>Gives back a reservation after the PIN turned out to be correct.</summary>
    public static void Refund(string clientKey)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(clientKey, out var entry) && entry.Count > 0)
            {
                entry.Count--;
                if (entry.Count == 0)
                    Entries.Remove(clientKey);
            }
        }
    }

    public static void RecordFailure(string clientKey)
    {
        lock (Gate)
        {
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
