using Hardware.Info;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Runner;

public abstract class JobBase
{
    public static bool IsArm => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    public static string Arch = IsArm ? "arm64" : "x64";
    public static string Os => OperatingSystem.IsWindows() ? "windows" : "linux";

    public string JobId { get; private set; }

    private readonly string? _preparedRunnerId;
    private readonly string? _preparedRunnerToken;
    public bool Live { get; private set; }
    public bool UsingPreparedRunner => _preparedRunnerId is not null;

    private readonly CancellationTokenSource _jobCts = new();
    private readonly Channel<string> _channel;
    private readonly Stopwatch _lastLogEntry = new();
    private volatile bool _completed;
    private readonly List<(string, string)> _sharedEnvVars = [];
    private static long s_processTrackingId;
    private readonly ConcurrentDictionary<long, string> _activeProcesses = new();
    private BuildCache? _buildCache;

    /// <summary>Build state (CMake configure state, native and Roslyn compiler caches) shared between jobs.</summary>
    internal BuildCache BuildCache => _buildCache ??= new BuildCache(this);

    /// <summary>Labels of the processes started through <see cref="RunProcessAsync"/> that are currently running.</summary>
    public string[] GetActiveProcessLabels() => _activeProcesses.Values.ToArray();

    public HardwareInfo? HardwareInfo { get; private set; }

    private DateTime _maxEndTime;
    protected DateTime StartTime { get; private set; }
    protected internal CancellationToken JobTimeout => _jobCts.Token;
    protected TimeSpan MaxRemainingTime => _maxEndTime - DateTime.UtcNow;

    protected internal readonly HttpClient HttpClient;
    public Dictionary<string, string> Metadata { get; private set; }
    public readonly string OriginalWorkingDirectory = Environment.CurrentDirectory;

    public TimeSpan ElapsedTime => DateTime.UtcNow - StartTime;

    public string? LastProgressSummary { get; set; }

    public readonly ConcurrentQueue<Task> PendingTasks = new();

    public string CustomArguments => Metadata.TryGetValue(nameof(CustomArguments), out string? args) ? args : string.Empty;
    public string BaseRepo => Metadata[nameof(BaseRepo)];
    public string BaseBranch => Metadata[nameof(BaseBranch)];
    public string? BaseCommit => Metadata.GetValueOrDefault(nameof(BaseCommit));
    public string BaselineRef => BaseCommit is null ? BaseBranch : "baseline";
    public string PrRepo => Metadata[nameof(PrRepo)];
    public string PrBranch => Metadata[nameof(PrBranch)];
    public bool HasPatch => Metadata.ContainsKey(nameof(HasPatch));

    public bool TryGetFlag(string name) => CustomArguments.Contains($"-{name}", StringComparison.OrdinalIgnoreCase);

    public string GetArgument(string argument, string @default)
    {
        return TryGetArgument(argument, out string? value)
            ? value
            : @default;
    }

    public bool TryGetArgument(string argument, out int value)
    {
        if (TryGetArgument(argument, out string? stringValue) &&
            int.TryParse(stringValue, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    public bool TryGetArgument(string argument, [NotNullWhen(true)] out string? value)
    {
        value = null;

        ReadOnlySpan<char> arguments = CustomArguments;
        argument = $"-{argument} ";

        int offset = arguments.IndexOf(argument, StringComparison.OrdinalIgnoreCase);
        if (offset < 0) return false;

        arguments = arguments.Slice(offset + argument.Length);

        int length = arguments.IndexOf(' ');
        if (length >= 0)
        {
            arguments = arguments.Slice(0, length);
        }

        value = arguments.Trim().ToString();
        return value.Length > 0;
    }

    protected Task<HttpResponseMessage> GetPersistentStateAsync(string fileName)
    {
        var uri = new UriBuilder(Metadata["PersistentStateSasUri"]);
        uri.Path = $"{uri.Path.TrimEnd('/')}/{Uri.EscapeDataString(fileName)}";
        return HttpClient.GetAsync(uri.Uri, HttpCompletionOption.ResponseHeadersRead, JobTimeout);
    }

    public JobBase(HttpClient client)
    {
        HttpClient = client;
        Metadata = [];
        JobId = "<unassigned>";

        StartTime = DateTime.UtcNow;

        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(100_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
    }

    public JobBase(HttpClient client, string runnerId, string runnerToken) : this(client)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runnerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runnerToken);

        _preparedRunnerId = runnerId;
        _preparedRunnerToken = runnerToken;
    }

    public JobBase(HttpClient client, Dictionary<string, string> metadata) : this(client)
    {
        InitFromMetadata(metadata);
    }

    protected void InitFromMetadata(Dictionary<string, string> metadata)
    {
        Metadata = metadata;
        JobId = metadata["JobId"];
        StartTime = new DateTime(long.Parse(Metadata["JobStartTime"]), DateTimeKind.Utc);
        _maxEndTime = new DateTime(long.Parse(Metadata["JobMaxEndTime"]), DateTimeKind.Utc);

        _jobCts.CancelAfter(MaxRemainingTime - TimeSpan.FromMinutes(3));

        if (StartTime >= DateTime.UtcNow)
        {
            _channel.Writer.TryWrite($"Start time ({StartTime.Ticks}) is after current time ({DateTime.UtcNow.Ticks})?");
            StartTime = DateTime.UtcNow;
        }

        Live = true;
    }

    public virtual Task RunPreparedRunnerAsync() => throw new NotImplementedException();

    public virtual (string JobType, string Os, string Architecture, string BaseRepo, string BaseBranch) GetPreparedRunnerCapabilities()
        => (GetType().Name, Os, Arch, Metadata.GetValueOrDefault(nameof(BaseRepo), ""), Metadata.GetValueOrDefault(nameof(BaseBranch), ""));

    protected abstract Task RunJobCoreAsync();

    public async Task RunJobAsync()
    {
        _lastLogEntry.Start();

        Task channelReaderTask = Task.Run(() => ReadChannelAsync());
        Task systemUsageTask = Task.Run(() => StreamSystemHardwareInfoAsync());

        var resourceUsage = new ResourceUsageRecorder(this);
        resourceUsage.Start();

        _ = channelReaderTask.ContinueWith(_ => _jobCts.Cancel());

        try
        {
            await LogAsync($"{nameof(CustomArguments)}={CustomArguments}");
            await LogAsync($"{nameof(Environment.ProcessorCount)}={Environment.ProcessorCount}");
            await LogAsync($"{nameof(Environment.CurrentDirectory)}={Environment.CurrentDirectory}");
            await LogAsync($"{nameof(RuntimeInformation.FrameworkDescription)}={RuntimeInformation.FrameworkDescription}");
            await LogAsync($"{nameof(RuntimeInformation.RuntimeIdentifier)}={RuntimeInformation.RuntimeIdentifier}");

            if (Metadata.ContainsKey(nameof(BaseRepo)))
            {
                await LogAsync($"{nameof(BaseRepo)}={BaseRepo}");
                await LogAsync($"{nameof(BaseBranch)}={BaseBranch}");
                await LogAsync($"{nameof(PrRepo)}={PrRepo}");
                await LogAsync($"{nameof(PrBranch)}={PrBranch}");
            }

            Console.WriteLine($"Starting {Metadata["JobType"]} ({Metadata["ExternalId"]}) ...");

            await RunJobCoreAsync();

            await WaitForPendingTasksAsync();

            await UploadResourceUsageAsync(resourceUsage);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Something went wrong: {ex}");

            try
            {
                if (!PendingTasks.IsEmpty)
                {
                    await LogAsync($"Waiting for {PendingTasks.Count} pending tasks before aborting.");
                    await WaitForPendingTasksAsync().WaitAsync(TimeSpan.FromMinutes(5));
                }
            }
            catch { }

            await UploadResourceUsageAsync(resourceUsage);

            await ErrorAsync(ex.ToString());
        }

        _completed = true;

        try
        {
            await systemUsageTask.WaitAsync(JobTimeout);
        }
        catch { }

        try
        {
            _channel.Writer.TryComplete();
            await channelReaderTask.WaitAsync(JobTimeout);
        }
        catch { }

        await HttpClient.GetStringAsync($"Jobs/Complete?jobId={JobId}", CancellationToken.None);
    }

    protected async Task WaitForPendingTasksAsync(int count = int.MaxValue)
    {
        while (--count >= 0 && PendingTasks.TryDequeue(out Task? task))
        {
            await task;
        }
    }

    public const string ResourceUsageArtifactFileName = "ResourceUsage.json";

    private bool _resourceUsageUploaded;

    private async Task UploadResourceUsageAsync(ResourceUsageRecorder recorder)
    {
        if (_resourceUsageUploaded)
        {
            return;
        }

        _resourceUsageUploaded = true;

        try
        {
            List<ResourceUsageRecorder.Sample> samples = await recorder.StopAsync();

            if (!Live || samples.Count == 0)
            {
                return;
            }

            var report = new
            {
                Version = 1,
                JobType = Metadata["JobType"],
                ExternalId = Metadata["ExternalId"],
                Os,
                Architecture = Arch,
                CpuCores = Environment.ProcessorCount,
                recorder.MemoryTotalGB,
                JobStartTime = StartTime,
                SampleIntervalSeconds = ResourceUsageRecorder.SampleInterval.TotalSeconds,
                Samples = samples.Select(s => s with { ElapsedSeconds = Math.Round((s.Timestamp - StartTime).TotalSeconds, 1) }),
            };

            await UploadTextArtifactAsync(ResourceUsageArtifactFileName, JsonSerializer.Serialize(report, s_resourceUsageJsonOptions));
        }
        catch (Exception ex)
        {
            await LogAsync($"Failed to upload resource usage: {ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions s_resourceUsageJsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task ZipAndUploadArtifactAsync(string zipFileName, string folderPath, bool maxCompression = false)
    {
        if (!Live)
        {
            return;
        }

        zipFileName = $"{zipFileName}.zip";
        string zipFilePath = Path.GetFullPath(zipFileName);

        if (OperatingSystem.IsWindows())
        {
            await LogAsync($"[{zipFileName}] Compressing {folderPath}");
            try
            {
                ZipFile.CreateFromDirectory(folderPath, zipFilePath, CompressionLevel.Optimal, includeBaseDirectory: false);
            }
            catch (Exception ex)
            {
                await LogAsync($"[{zipFileName}] Failed to zip {folderPath}: {ex}");
                return;
            }
        }
        else
        {
            folderPath = Path.GetFullPath(folderPath);

            await RunProcessAsync("zip", $"-{(maxCompression ? 6 : 3)} -r {zipFilePath} .", logPrefix: zipFileName, workDir: folderPath, suppressOutputLogs: true);
        }

        await UploadArtifactAsync(zipFilePath);

        File.Delete(zipFilePath);
    }

    public async Task SevenZipAndUploadArtifactAsync(string archiveFileName, string folderPath, bool maxCompression = false, int parallelism = 1)
    {
        if (!Live)
        {
            return;
        }

        archiveFileName = $"{archiveFileName}.7z";
        string archiveFilePath = Path.GetFullPath(archiveFileName);

        folderPath = Path.GetFullPath(folderPath);

        await LogAsync($"[{archiveFileName}] Compressing {folderPath}");

        await RunProcessAsync("7z", $"a -mx{(maxCompression ? 5 : 4)} -mmt{parallelism} {archiveFilePath} .", logPrefix: archiveFileName, workDir: folderPath, suppressOutputLogs: true);

        await UploadArtifactAsync(archiveFilePath);

        File.Delete(archiveFilePath);
    }

    public async Task LogAsync(string message)
    {
        message = $"[{FormatElapsedTime(ElapsedTime)}] {message}";

        if (!Live)
        {
            lock (Console.Out)
            {
                Console.WriteLine(message);
            }
            return;
        }

        lock (_lastLogEntry)
        {
            _lastLogEntry.Restart();
        }

        try
        {
            await _channel.Writer.WriteAsync(message, JobTimeout);
        }
        catch { }
    }

    protected static string FormatElapsedTime(TimeSpan elapsed)
    {
        int hours = elapsed.Hours;
        int minutes = elapsed.Minutes;
        int seconds = elapsed.Seconds;
        return $"{hours:D2}:{minutes:D2}:{seconds:D2}";
    }

    private async Task ErrorAsync(string message)
    {
        try
        {
            try
            {
                await PostJobsJsonAsync("Logs", new string[] { $"ERROR: {message}" });
            }
            finally
            {
                _channel.Writer.TryComplete(new Exception(message));
            }
        }
        catch { }
    }

    private async Task ReadChannelAsync()
    {
        bool completed = false;

        Task heartbeatTask = Task.Run(async () =>
        {
            try
            {
                TimeSpan lastElapsed = TimeSpan.Zero;

                while (!Volatile.Read(ref completed))
                {
                    await Task.Delay(100, JobTimeout);

                    TimeSpan elapsed;
                    lock (_lastLogEntry)
                    {
                        elapsed = _lastLogEntry.Elapsed;
                    }

                    if (elapsed.TotalSeconds > 30 && elapsed > lastElapsed + TimeSpan.FromSeconds(30))
                    {
                        Console.WriteLine($"Idle for {elapsed.TotalSeconds} seconds");
                        lastElapsed = elapsed;
                    }

                    if (elapsed.TotalSeconds < 2 * 60)
                    {
                        continue;
                    }

                    await LogAsync("Heartbeat - I'm still here");
                }
            }
            catch { }
        });

        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
        }
        catch { }

        try
        {
            ChannelReader<string> reader = _channel.Reader;
            List<string> messages = new();

            while (await reader.WaitToReadAsync(JobTimeout))
            {
                while (reader.TryRead(out var message))
                {
                    messages.Add(message);
                }

                await PostJobsJsonAsync("Logs", messages);
                messages.Clear();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Logger failure: {ex}");
            throw;
        }
        finally
        {
            Volatile.Write(ref completed, true);

            if (!JobTimeout.IsCancellationRequested)
            {
                await heartbeatTask.WaitAsync(JobTimeout);
            }
        }
    }

    public async Task<int> RunProcessAsync(
        string fileName, string arguments,
        List<string>? output = null,
        string? logPrefix = null,
        string? workDir = null,
        bool checkExitCode = true,
        Func<string, string>? processLogs = null,
        bool suppressOutputLogs = false,
        bool suppressStartingLog = false,
        ProcessPriorityClass priority = ProcessPriorityClass.Normal,
        List<(string, string)>? envVars = null,
        CancellationToken cancellationToken = default)
    {
        processLogs ??= i => i;

        // Identifies the process in the resource usage timeline. Arguments are intentionally excluded as they may contain secrets.
        string processLabel = logPrefix ?? Path.GetFileName(fileName);

        var originalLogsCallback = processLogs;
        processLogs = line =>
        {
            line = line.Replace(JobId, "<REDACTED>", StringComparison.OrdinalIgnoreCase);
            line = originalLogsCallback(line);
            return line;
        };

        if (logPrefix is not null)
        {
            logPrefix = $"[{logPrefix}] ";
        }

        if (suppressOutputLogs && checkExitCode)
        {
            output ??= [];
        }

        if (!suppressStartingLog)
        {
            string workDirLog = workDir is null ? "" : $" from '{workDir}'";

            string envVarsLog = envVars is null || envVars.Count == 0
                ? ""
                : " using env vars: " + string.Join(", ", envVars.Select(e => $"{e.Item1}={e.Item2}"));

            await LogAsync($"{logPrefix}{processLogs($"Running '{fileName} {arguments}'{workDirLog}{envVarsLog}")}");
        }

        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = workDir ?? string.Empty,
        };

        // dotnet run can leak its SDK paths; child builds must resolve their own SDK.
        startInfo.Environment.Remove("MSBuildSDKsPath");
        startInfo.Environment.Remove("MSBuildExtensionsPath");

        envVars = [.. _sharedEnvVars, .. envVars ?? []];

        foreach ((string key, string value) in envVars)
        {
            // Assign rather than Add so that callers can override variables we inherited from the environment.
            startInfo.EnvironmentVariables[key] = value;
        }

        using var process = new Process
        {
            StartInfo = startInfo
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(JobTimeout, cancellationToken);
        cancellationToken = cts.Token;

        process.Start();

        long processTrackingId = Interlocked.Increment(ref s_processTrackingId);
        _activeProcesses[processTrackingId] = processLabel;

        try
        {
            process.PriorityClass = priority;
        }
        catch (Exception ex)
        {
            if (!process.HasExited)
            {
                await LogAsync($"{logPrefix}{processLogs($"Failed to set process priority: {ex}")}");
            }
        }

        try
        {
            await Task.WhenAll(
                Task.Run(() => ReadOutputStreamAsync(process.StandardOutput), CancellationToken.None),
                Task.Run(() => ReadOutputStreamAsync(process.StandardError), CancellationToken.None),
                Task.Run(async () =>
                {
                    try
                    {
                        await process.WaitForExitAsync(cts.Token);
                    }
                    catch
                    {
                        process.Kill(true);
                        throw;
                    }
                }, CancellationToken.None));
        }
        finally
        {
            _activeProcesses.TryRemove(processTrackingId, out _);
        }

        if (checkExitCode && process.ExitCode != 0)
        {
            string message = processLogs($"{fileName} {arguments} failed with exit code {process.ExitCode}");

            if (suppressOutputLogs)
            {
                await LogAsync($"{logPrefix}{message}");
                await LogAsync($"{logPrefix}Process output:\n{string.Join('\n', output!)}");
            }

            throw new Exception(message);
        }

        return process.ExitCode;

        async Task ReadOutputStreamAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(cancellationToken) is string line)
            {
                if (output is not null)
                {
                    lock (output)
                    {
                        output.Add(line);
                    }
                }

                if (!suppressOutputLogs)
                {
                    await LogAsync($"{logPrefix}{processLogs(line)}");
                }
            }
        }
    }

    public async Task UploadTextArtifactAsync(string fileName, string contents)
    {
        string filePath = Path.Combine(Path.GetTempPath(), fileName);
        try
        {
            await File.WriteAllTextAsync(filePath, contents);

            await UploadArtifactAsync(filePath);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    // Well-known artifact used to tell the host about a problem that should be surfaced to the user even
    // though the job as a whole succeeded (see ReportUserVisibleErrorAsync). Content is plain Markdown -
    // the host owns the presentation (alert block, comment references, ...). Summary is always shown;
    // Details (if any) is appended in the tracking issue only; a comment is posted when PostComment is set.
    public const string UserVisibleErrorArtifactFileName = "UserVisibleError.json";

    public sealed record UserVisibleError(string Summary, string? Details, bool PostComment);

    /// <summary>
    /// Reports an error that should be surfaced to the user even when the job as a whole succeeds. Use this
    /// for problems that don't fail the job but that the user should still be told about (e.g. part of the
    /// work failing in a way that likely indicates a bug in the change being tested). Unlike a fatal error,
    /// this does not terminate the job. Pass plain Markdown and leave presentation to the host:
    /// <paramref name="summary"/> is always surfaced; <paramref name="details"/> is only added to the
    /// tracking issue (keep it out of anything that may be posted as a comment); set
    /// <paramref name="postComment"/> when the problem is likely actionable (e.g. caused by the change under
    /// test) so the host also posts a comment.
    /// </summary>
    public async Task ReportUserVisibleErrorAsync(string summary, string? details = null, bool postComment = false)
    {
        await LogAsync($"Surfacing user-visible error to the host (postComment: {postComment}):\n{summary}");

        await UploadTextArtifactAsync(UserVisibleErrorArtifactFileName, JsonSerializer.Serialize(new UserVisibleError(summary, details, postComment)));
    }

    public async Task UploadArtifactAsync(string path, string? fileName = null)
    {
        string name = fileName ?? Path.GetFileName(path);

        await LogAsync($"Uploading '{name}'");

        await using FileStream fs = File.OpenRead(path);
        using StreamContent content = new(fs);

        using var response = await HttpClient.PostAsync(
            $"Jobs/Artifact?jobId={JobId}&fileName={Uri.EscapeDataString(name)}",
            content,
            JobTimeout);
    }

    public async Task<T> SendAsyncCore<T>(HttpMethod method, string uri, HttpContent? content = null, Func<HttpResponseMessage, Task<T>>? responseFunc = null)
    {
        int delayMs = 1_000;
        int attemptsRemaining = 4;

        while (true)
        {
            try
            {
                var request = new HttpRequestMessage(method, uri)
                {
                    Content = content,
                };

                using HttpResponseMessage response = await HttpClient.SendAsync(request, JobTimeout);

                if (response.Headers.Contains("X-Job-Completed"))
                {
                    _jobCts.Cancel();
                }

                response.EnsureSuccessStatusCode();

                return responseFunc is null
                    ? default!
                    : await responseFunc(response);
            }
            catch (Exception ex) when (!JobTimeout.IsCancellationRequested)
            {
                await LogAsync($"Failed to {method.Method} resource '{uri}': {ex}");

                attemptsRemaining--;

                if (attemptsRemaining == 0)
                {
                    throw;
                }

                await Task.Delay(delayMs, JobTimeout);
                delayMs *= 2;
            }
        }
    }

    private async Task PostJobsJsonAsync(string path, object? value, string? queryArgs = null)
    {
        if (!string.IsNullOrEmpty(queryArgs))
        {
            queryArgs = $"&{queryArgs}";
        }

        await SendAsyncCore<object>(HttpMethod.Post, $"Jobs/{path}?jobId={JobId}{queryArgs}", JsonContent.Create(value));
    }

    protected int GetTotalSystemMemoryGB()
    {
        var memory = HardwareInfo?.MemoryStatus;

        if (memory is null)
        {
            return 1;
        }

        return (int)(memory.TotalPhysical / 1024 / 1024 / 1024);
    }

    protected int GetRemainingSystemMemoryGB()
    {
        var memory = HardwareInfo?.MemoryStatus;

        if (memory is null)
        {
            return 1;
        }

        return (int)(memory.AvailablePhysical / 1024 / 1024 / 1024);
    }

    protected static bool OnRamDisk => Environment.CurrentDirectory.StartsWith("/ramdisk", StringComparison.Ordinal);

    protected async Task ChangeWorkingDirectoryToRamOrFastestDiskAsync(bool allowRamDisk = true)
    {
        string? newLocation = await ChangeWorkingDirectoryToRamOrFastestDiskAsyncCore(allowRamDisk);
        if (newLocation is not null)
        {
            string cachePath = Path.Combine(newLocation, "NuGetPackagesCache");
            Directory.CreateDirectory(cachePath);
            _sharedEnvVars.Add(("NUGET_PACKAGES", cachePath));
        }
    }

    private async Task<string?> ChangeWorkingDirectoryToRamOrFastestDiskAsyncCore(bool allowRamDisk)
    {
        // Running on a shared environment, don't mess it up for future jobs
        if (TryGetFlag("helix") || Metadata.ContainsKey("HelixQueue"))
        {
            return null;
        }

        Stopwatch s = Stopwatch.StartNew();

        do
        {
            if (HardwareInfo is not null)
            {
                break;
            }

            await Task.Delay(10);
        }
        while (s.Elapsed.TotalSeconds < 10);

        int availableRamGB = GetTotalSystemMemoryGB();

        if (OperatingSystem.IsLinux() && availableRamGB >= 30 && allowRamDisk)
        {
            try
            {
                const string NewWorkDir = "/ramdisk";
                const string LogPrefix = "Prepare RAM disk";

                int ramDiskSize = Math.Min(128, 2 * availableRamGB);
                await RunProcessAsync("mkdir", NewWorkDir, logPrefix: LogPrefix);
                await RunProcessAsync("mount", $"-t tmpfs -o size={ramDiskSize}G tmpfs {NewWorkDir}", logPrefix: LogPrefix);

                Environment.CurrentDirectory = NewWorkDir;

                await LogAsync($"Changed working directory from {OriginalWorkingDirectory} to {NewWorkDir}");

                return NewWorkDir;
            }
            catch (Exception ex)
            {
                await LogAsync($"Failed to apply new working directory: {ex}");
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                const string LogPrefix = "Prepare NVME";

                List<string> output = [];
                await RunProcessAsync("nvme", "list", output, LogPrefix);

                if (output.LastOrDefault(line => line.StartsWith("/dev/nvme", StringComparison.OrdinalIgnoreCase)) is { } nvmeLine)
                {
                    string nvmeDevicePath = nvmeLine.Split([], 2)[0];
                    const string NewWorkDir = "/mnt/runner-nvme";

                    await RunProcessAsync("mkfs", $"-t xfs {nvmeDevicePath}", logPrefix: LogPrefix);
                    await RunProcessAsync("mkdir", NewWorkDir, logPrefix: LogPrefix);
                    await RunProcessAsync("mount", $"{nvmeDevicePath} {NewWorkDir}", logPrefix: LogPrefix);

                    Environment.CurrentDirectory = NewWorkDir;

                    await LogAsync($"Changed working directory from {OriginalWorkingDirectory} to {NewWorkDir}");

                    return NewWorkDir;
                }
            }
            catch (Exception ex)
            {
                await LogAsync($"Failed to apply new working directory: {ex}");
            }
        }

        try
        {
            DriveInfo[] drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .ToArray();

            await LogAsync($"Drives available:\n{string.Join("\n", drives.Select(
                d => $"AvailableGB={d.AvailableFreeSpace >> 30} Path={d.RootDirectory.FullName}"))}");

            if (drives.Length > 1)
            {
                DriveInfo drive = drives.MaxBy(d => d.AvailableFreeSpace)!;

                string newWorkDir = Path.Combine(drive.RootDirectory.FullName, "runner");
                Directory.CreateDirectory(newWorkDir);

                Environment.CurrentDirectory = newWorkDir;

                await LogAsync($"Changed working directory from {OriginalWorkingDirectory} to {newWorkDir}");

                return newWorkDir;
            }
        }
        catch (Exception ex)
        {
            await LogAsync($"Failed to apply new working directory: {ex}");
        }

        return null;
    }

    private async Task StreamSystemHardwareInfoAsync()
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(0.1));

        int failureMessages = 0;

        List<(TimeSpan Elapsed, double CpuUsage, double MemoryUsage)> usageHistory = new();

        while (!_completed && await timer.WaitForNextTickAsync(JobTimeout))
        {
            try
            {
                var info = HardwareInfo ?? new HardwareInfo();
                info.RefreshMemoryStatus();
                info.RefreshCPUList(includePercentProcessorTime: true);
                HardwareInfo = info;
            }
            catch (Exception ex)
            {
                failureMessages++;
                if (failureMessages <= 10)
                {
                    await LogAsync($"Failed to obtain hardware info: {ex}");
                }

                await Task.Delay(5_000, JobTimeout);
                continue;
            }

            var elapsed = stopwatch.Elapsed;
            stopwatch.Restart();

            var cores = HardwareInfo.CpuList.First().CpuCoreList;
            var totalCpuUsage = cores.Sum(c => (double)c.PercentProcessorTime) / 100;
            var coreCount = cores.Count;

            var memory = HardwareInfo.MemoryStatus;
            var availableGB = (double)memory.AvailablePhysical / 1024 / 1024 / 1024;
            var totalGB = (double)memory.TotalPhysical / 1024 / 1024 / 1024;
            var usedGB = totalGB - availableGB;

            usageHistory.Add((elapsed, totalCpuUsage / coreCount, usedGB / totalGB));

            if (usageHistory.Count == 1)
            {
                await LogAsync($"First hardware info: CpuCoresAvailable={coreCount} MemoryAvailableGB={totalGB}");
            }

            await PostJobsJsonAsync("SystemInfo", new
            {
                CpuUsage = totalCpuUsage,
                CpuCoresAvailable = coreCount,
                MemoryUsageGB = usedGB,
                MemoryAvailableGB = totalGB,
            }, LastProgressSummary is { } summary ? $"progressSummary={Uri.EscapeDataString(summary)}" : null);
        }

        if (failureMessages == 0 && usageHistory.Count > 0)
        {
            long durationTicks = usageHistory.Sum(h => h.Elapsed.Ticks);
            double averageCpuUsage = usageHistory.Sum(h => h.CpuUsage * h.Elapsed.Ticks) / durationTicks;
            double averageMemoryUsage = usageHistory.Sum(h => h.MemoryUsage * h.Elapsed.Ticks) / durationTicks;
            averageCpuUsage *= 100;
            averageMemoryUsage *= 100;

            await LogAsync($"Average overall CPU usage estimate: {(int)averageCpuUsage} %");
            await LogAsync($"Average overall memory usage estimate: {(int)averageMemoryUsage} %");
        }
    }

    protected async Task<bool> TryAnnounceAndSwitchToLiveJobAsync()
    {
        ArgumentNullException.ThrowIfNull(_preparedRunnerId);

        await LogAsync($"Announcing prepared runner '{_preparedRunnerId}' ...");

        var (jobType, os, architecture, baseRepo, baseBranch) = GetPreparedRunnerCapabilities();

        var request = new HttpRequestMessage(HttpMethod.Get,
            $"Jobs/AnnounceRunner?jobType={Uri.EscapeDataString(jobType)}" +
            $"&runnerId={Uri.EscapeDataString(_preparedRunnerId)}" +
            $"&os={Uri.EscapeDataString(os)}" +
            $"&architecture={Uri.EscapeDataString(architecture)}" +
            $"&baseRepo={Uri.EscapeDataString(baseRepo)}" +
            $"&baseBranch={Uri.EscapeDataString(baseBranch)}");
        request.Headers.Add("X-Runner-Announce-Token", _preparedRunnerToken);

        try
        {
            using HttpResponseMessage response = await HttpClient.SendAsync(request, JobTimeout);
            response.EnsureSuccessStatusCode();

            string? jobId = await response.Content.ReadFromJsonAsync<string>(JobTimeout);

            if (string.IsNullOrEmpty(jobId))
            {
                return false;
            }

            Metadata = await GetMetadataAsync(HttpClient, jobId);
        }
        catch
        {
            return false;
        }

        InitFromMetadata(Metadata);
        await RunJobAsync();
        return true;
    }

    public static async Task<Dictionary<string, string>> GetMetadataAsync(HttpClient client, string jobId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"Jobs/Metadata?jobId={jobId}");

        if (Environment.GetEnvironmentVariable("RUNTIME_UTILS_TOKEN") is { Length: > 0 } authToken)
        {
            request.Headers.Add("X-Runtime-Utils-Token", authToken);
        }

        using var response = await client.SendAsync(request);

        var metadata = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>() ?? throw new Exception("Null response");
        metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);

        return metadata;
    }
}