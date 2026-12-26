namespace Ithaca.Executor;

public record AppUse(double Cpu, int MemoryMb);
public record AppSeries(double?[] Cpu, double CpuNow, int MemoryMb, string? Up);

/// CPU and memory of the VM and of each app for the last hour. Kept in memory only: a restart starts a new chart.
public class Metrics
{
    const int Minutes = 60;
    record Sample(DateTimeOffset At, double Cpu, Dictionary<long, AppUse> Apps);
    readonly Lock gate = new();
    readonly List<Sample> samples = [];
    Dictionary<long, string> up = [];
    (long Busy, long Total)? last;

    public static int MemTotalMb => Meminfo("MemTotal:");
    static int Meminfo(string key) => File.Exists("/proc/meminfo") && File.ReadLines("/proc/meminfo").FirstOrDefault(l => l.StartsWith(key)) is { } l
        ? (int)(long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024) : 0;

    /// Share of all cores in use since the previous call. /proc/stat shows the whole VM, also from inside a container.
    double HostCpu()
    {
        if (!File.Exists("/proc/stat")) return 0;
        // user nice system idle iowait irq softirq steal
        var v = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(long.Parse).ToArray();
        long total = v.Sum(), busy = total - v[3] - v[4]; var before = last; last = (busy, total);
        return before is { } b && total > b.Total ? Math.Clamp(100.0 * (busy - b.Busy) / (total - b.Total), 0, 100) : 0;
    }

    public void Add(Dictionary<long, AppUse> apps, Dictionary<long, string> uptimes)
    {
        lock (gate)
        {
            var first = last is null; var cpu = HostCpu(); up = uptimes; if (first) return;
            var now = DateTimeOffset.UtcNow; samples.Add(new(now, cpu, apps)); samples.RemoveAll(s => s.At < now.AddMinutes(-Minutes));
        }
    }

    public object Read()
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            // One average per minute, oldest first. Minutes without samples stay empty instead of showing a zero.
            double?[] Series(Func<Sample, double?> f)
            {
                var r = new double?[Minutes];
                foreach (var g in samples.GroupBy(s => Minutes - 1 - (int)(now - s.At).TotalMinutes).Where(g => g.Key is >= 0 and < Minutes))
                    r[g.Key] = g.Select(f).Average() is { } a ? Math.Round(a, 1) : null;
                return r;
            }
            var recent = samples.LastOrDefault();
            return new
            {
                cpu = Series(s => s.Cpu), cpuNow = Math.Round(recent?.Cpu ?? 0, 1), memTotalMb = MemTotalMb, memUsedMb = MemTotalMb - Meminfo("MemAvailable:"),
                apps = (recent?.Apps ?? []).ToDictionary(a => a.Key, a => new AppSeries(Series(s => s.Apps.TryGetValue(a.Key, out var u) ? u.Cpu : null), Math.Round(a.Value.Cpu, 1), a.Value.MemoryMb, up.GetValueOrDefault(a.Key)))
            };
        }
    }
}
