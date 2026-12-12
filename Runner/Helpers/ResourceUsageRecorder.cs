namespace Runner.Helpers;

/// <summary>
/// Records a per-second timeline of system resource usage over the lifetime of a job, together with the processes that
/// were running at the time, so that bottlenecks can be analyzed across many jobs.
/// On Linux, the data is read directly from /proc; elsewhere only CPU and memory usage from Hardware.Info are recorded.
/// </summary>
internal sealed class ResourceUsageRecorder
{
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(1);

    public sealed record Sample(
        DateTime Timestamp,
        double CpuPercent,
        double? IoWaitPercent,
        int[] CoreCpuPercent,
        double MemoryUsedGB,
        double? SharedMemoryGB,
        double? DiskReadMBps,
        double? DiskWriteMBps,
        double? NetworkReceiveMBps,
        double? NetworkSendMBps,
        int? ProcessesRunning,
        int? ProcessesBlocked,
        Dictionary<string, int> ActiveProcesses)
    {
        /// <summary>Seconds since the job was started by the host (which includes VM provisioning), matching log timestamps.</summary>
        public double ElapsedSeconds { get; init; }
    }

    private readonly JobBase _job;
    private readonly List<Sample> _samples = [];
    private readonly CancellationTokenSource _cts = new();
    private Task? _samplingTask;

    public double MemoryTotalGB { get; private set; }

    public ResourceUsageRecorder(JobBase job)
    {
        _job = job;
    }

    public void Start()
    {
        _samplingTask = Task.Run(SampleAsync);
    }

    public async Task<List<Sample>> StopAsync()
    {
        await _cts.CancelAsync();

        if (_samplingTask is not null)
        {
            try { await _samplingTask; } catch { }
        }

        lock (_samples)
        {
            return [.. _samples];
        }
    }

    private async Task SampleAsync()
    {
        using var timer = new PeriodicTimer(SampleInterval);

        ProcSnapshot? previous = null;
        Stopwatch sinceLastSample = Stopwatch.StartNew();
        int failures = 0;

        while (await timer.WaitForNextTickAsync(_cts.Token))
        {
            try
            {
                Sample? sample;

                if (OperatingSystem.IsLinux())
                {
                    ProcSnapshot current = ProcSnapshot.Read();
                    double seconds = sinceLastSample.Elapsed.TotalSeconds;
                    sinceLastSample.Restart();

                    sample = previous is null ? null : CreateSample(previous, current, seconds);
                    previous = current;
                }
                else
                {
                    sample = CreateSampleFromHardwareInfo();
                }

                if (sample is not null)
                {
                    lock (_samples)
                    {
                        _samples.Add(sample);
                    }
                }
            }
            catch (Exception ex) when (!_cts.IsCancellationRequested)
            {
                if (++failures <= 3)
                {
                    await _job.LogAsync($"Failed to sample resource usage: {ex.Message}");
                }
            }
        }
    }

    private Sample CreateSample(ProcSnapshot previous, ProcSnapshot current, double seconds)
    {
        MemoryTotalGB = Round(current.MemoryTotalKB / 1024.0 / 1024);

        return new Sample(
            DateTime.UtcNow,
            CpuPercent: current.Cpu.BusyPercentSince(previous.Cpu),
            IoWaitPercent: current.Cpu.IoWaitPercentSince(previous.Cpu),
            CoreCpuPercent: current.Cores.Zip(previous.Cores, (c, p) => (int)Math.Round(c.BusyPercentSince(p))).ToArray(),
            MemoryUsedGB: Round((current.MemoryTotalKB - current.MemoryAvailableKB) / 1024.0 / 1024),
            SharedMemoryGB: Round(current.SharedMemoryKB / 1024.0 / 1024),
            DiskReadMBps: Rate(current.DiskReadBytes, previous.DiskReadBytes, seconds),
            DiskWriteMBps: Rate(current.DiskWriteBytes, previous.DiskWriteBytes, seconds),
            NetworkReceiveMBps: Rate(current.NetworkReceiveBytes, previous.NetworkReceiveBytes, seconds),
            NetworkSendMBps: Rate(current.NetworkSendBytes, previous.NetworkSendBytes, seconds),
            ProcessesRunning: current.ProcessesRunning,
            ProcessesBlocked: current.ProcessesBlocked,
            ActiveProcesses: GetActiveProcesses());

        static double Rate(long current, long previous, double seconds) =>
            Round(Math.Max(0, current - previous) / 1024.0 / 1024 / seconds);
    }

    private Sample? CreateSampleFromHardwareInfo()
    {
        if (_job.HardwareInfo is not { } info)
        {
            return null;
        }

        int[] cores = info.CpuList.First().CpuCoreList.Select(c => (int)c.PercentProcessorTime).ToArray();
        MemoryTotalGB = Round(info.MemoryStatus.TotalPhysical / 1024.0 / 1024 / 1024);

        return new Sample(
            DateTime.UtcNow,
            CpuPercent: cores.Length == 0 ? 0 : Round(cores.Average()),
            IoWaitPercent: null,
            CoreCpuPercent: cores,
            MemoryUsedGB: Round((info.MemoryStatus.TotalPhysical - info.MemoryStatus.AvailablePhysical) / 1024.0 / 1024 / 1024),
            SharedMemoryGB: null,
            DiskReadMBps: null,
            DiskWriteMBps: null,
            NetworkReceiveMBps: null,
            NetworkSendMBps: null,
            ProcessesRunning: null,
            ProcessesBlocked: null,
            ActiveProcesses: GetActiveProcesses());
    }

    private Dictionary<string, int> GetActiveProcesses() =>
        _job.GetActiveProcessLabels()
            .GroupBy(label => label, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static double Round(double value) => Math.Round(value, 2);

    private readonly record struct CpuTimes(long Busy, long IoWait, long Total)
    {
        // Fields: user nice system idle iowait irq softirq steal (guest time is already included in user/nice).
        public static CpuTimes Parse(string line)
        {
            long[] values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(long.Parse).ToArray();
            long total = values.Sum();
            long idle = values[3] + values[4];
            return new CpuTimes(total - idle, values[4], total);
        }

        public double BusyPercentSince(CpuTimes previous) => Percent(Busy - previous.Busy, Total - previous.Total);

        public double IoWaitPercentSince(CpuTimes previous) => Percent(IoWait - previous.IoWait, Total - previous.Total);

        private static double Percent(long part, long total) => total <= 0 ? 0 : Round(100.0 * part / total);
    }

    private sealed record ProcSnapshot(
        CpuTimes Cpu,
        CpuTimes[] Cores,
        int ProcessesRunning,
        int ProcessesBlocked,
        long MemoryTotalKB,
        long MemoryAvailableKB,
        long SharedMemoryKB,
        long DiskReadBytes,
        long DiskWriteBytes,
        long NetworkReceiveBytes,
        long NetworkSendBytes)
    {
        public static ProcSnapshot Read()
        {
            CpuTimes cpu = default;
            List<CpuTimes> cores = [];
            int running = 0, blocked = 0;

            foreach (string line in File.ReadLines("/proc/stat"))
            {
                if (line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    cpu = CpuTimes.Parse(line);
                }
                else if (line.StartsWith("cpu", StringComparison.Ordinal))
                {
                    cores.Add(CpuTimes.Parse(line));
                }
                else if (line.StartsWith("procs_running ", StringComparison.Ordinal))
                {
                    running = int.Parse(line.AsSpan("procs_running ".Length));
                }
                else if (line.StartsWith("procs_blocked ", StringComparison.Ordinal))
                {
                    blocked = int.Parse(line.AsSpan("procs_blocked ".Length));
                }
            }

            long memTotal = 0, memAvailable = 0, shmem = 0;

            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                switch (parts[0])
                {
                    case "MemTotal:": memTotal = long.Parse(parts[1]); break;
                    case "MemAvailable:": memAvailable = long.Parse(parts[1]); break;
                    case "Shmem:": shmem = long.Parse(parts[1]); break; // Includes tmpfs, e.g. the RAM disk.
                }
            }

            long diskRead = 0, diskWrite = 0;

            foreach (string line in File.ReadLines("/proc/diskstats"))
            {
                // Fields: major minor name reads merged sectorsRead msReading writes merged sectorsWritten ...
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string name = parts[2];

                // Only count whole physical disks: partitions and virtual devices would double-count the same I/O.
                if (!Directory.Exists($"/sys/block/{name}") || name.StartsWith("loop", StringComparison.Ordinal) ||
                    name.StartsWith("ram", StringComparison.Ordinal) || name.StartsWith("zram", StringComparison.Ordinal) ||
                    name.StartsWith("dm-", StringComparison.Ordinal) || name.StartsWith("md", StringComparison.Ordinal))
                {
                    continue;
                }

                diskRead += long.Parse(parts[5]) * 512;
                diskWrite += long.Parse(parts[9]) * 512;
            }

            long netReceive = 0, netSend = 0;

            foreach (string line in File.ReadLines("/proc/net/dev"))
            {
                int colon = line.IndexOf(':');
                if (colon < 0 || line.AsSpan(0, colon).Trim() is "lo")
                {
                    continue;
                }

                // Fields: rxBytes rxPackets rxErrs rxDrop rxFifo rxFrame rxCompressed rxMulticast txBytes ...
                string[] parts = line.Substring(colon + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                netReceive += long.Parse(parts[0]);
                netSend += long.Parse(parts[8]);
            }

            return new ProcSnapshot(cpu, [.. cores], running, blocked, memTotal, memAvailable, shmem, diskRead, diskWrite, netReceive, netSend);
        }
    }
}
