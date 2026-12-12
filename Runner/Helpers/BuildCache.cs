using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Runner.Helpers;

/// <summary>
/// Shares build state of dotnet/runtime builds between jobs through the server-provided Azure Blob container:
/// <list type="bullet">
/// <item>The CMake configure state (see <see cref="CMakeCache"/>).</item>
/// <item>The native compiler cache (sccache), which the runtime's native build uses when USE_SCCACHE is set.</item>
/// <item>The Roslyn compiler cache, which the compiler uses when ROSLYN_CACHE_PATH is set.</item>
/// </list>
/// Caches are downloaded while the runtime is being cloned, applied right before the baseline build, and captured after a
/// full baseline build (before a PR build modifies them). Larger caches are only re-uploaded once they become stale.
/// <para>
/// Caches are only used for baseline builds of dotnet/runtime main. Other branches and older commits may configure
/// differently, may not support the caches, and may predate gen-buildsys.sh reconfiguring from scratch when the compiler
/// changes. Baselines with other PRs merged in (dependsOn) use the caches, but don't publish their CMake configure state:
/// unlike the content-keyed compiler caches, it could carry results of the merged-in changes over to unrelated jobs.
/// </para>
/// </summary>
internal sealed class BuildCache
{
    private const string MetadataKey = "RunnerCacheSasUri";
    private const string SccacheVersion = "0.15.0";
    private const string SccacheCacheSize = "5G";
    private const string LogPrefix = "Build cache";

    /// <summary>The native and Roslyn caches are large, so they are only refreshed once they are this old.</summary>
    private static readonly TimeSpan s_refreshInterval = TimeSpan.FromHours(6);

    private static readonly StorageTransferOptions s_transferOptions = new()
    {
        MaximumConcurrency = 16,
        InitialTransferSize = 16 * 1024 * 1024,
        MaximumTransferSize = 16 * 1024 * 1024,
    };

    private readonly JobBase _job;

    private BlobContainerClient? _container;
    private string _root = null!;
    private Task? _restoreTask;
    private bool _applied;
    private DateTime _baselineBuildStartTime;

    private string? _sccachePath;
    private DateTimeOffset? _cmakeLastModified;
    private DateTimeOffset? _nativeLastModified;
    private DateTimeOffset? _roslynLastModified;

    private static string BlobPrefix => $"linux-{JobBase.Arch}";
    private static string CMakeBlobName => $"{BlobPrefix}/cmake.tar.zst";
    private static string NativeBlobName => $"{BlobPrefix}/sccache.tar"; // sccache entries are already compressed.
    private static string RoslynBlobName => $"{BlobPrefix}/roslyn.tar.zst";

    private string CMakeDirectory => Path.Combine(_root, "cmake");
    private string SccacheDirectory => Path.Combine(_root, "sccache");
    private string RoslynDirectory => Path.Combine(_root, "roslyn");

    public BuildCache(JobBase job)
    {
        _job = job;
    }

    private bool IsEligible([NotNullWhen(true)] out string? containerSasUri)
    {
        containerSasUri = null;

        return OperatingSystem.IsLinux() &&
            _job.Metadata.TryGetValue(nameof(JobBase.BaseRepo), out string? baseRepo) &&
            baseRepo.Equals("dotnet/runtime", StringComparison.OrdinalIgnoreCase) &&
            _job.Metadata.GetValueOrDefault(nameof(JobBase.BaseBranch)) == "main" &&
            _job.BaseCommit is null &&
            _job.Metadata.TryGetValue(MetadataKey, out containerSasUri);
    }

    private bool HasMergedInChanges => _job.Metadata.ContainsKey("dependsOn");

    /// <summary>Starts downloading the caches in the background. Call once the working directory is final.</summary>
    public void StartRestore()
    {
        if (_restoreTask is not null || !IsEligible(out string? containerSasUri))
        {
            return;
        }

        _container = new BlobContainerClient(new Uri(containerSasUri));
        _root = Path.GetFullPath("build-cache");
        _restoreTask = Task.Run(RestoreAsync);
    }

    private async Task RestoreAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        DeleteDirectory(_root);
        Directory.CreateDirectory(_root);

        Stopwatch stopwatch = Stopwatch.StartNew();

        await Task.WhenAll(
            InstallSccacheAsync(),
            Task.Run(async () => _cmakeLastModified = await DownloadAsync(CMakeBlobName, CMakeDirectory, compressed: true)),
            Task.Run(async () => _nativeLastModified = await DownloadAsync(NativeBlobName, SccacheDirectory, compressed: false)),
            Task.Run(async () => _roslynLastModified = await DownloadAsync(RoslynBlobName, RoslynDirectory, compressed: true)));

        await _job.LogAsync($"[{LogPrefix}] Restore finished in {stopwatch.Elapsed.TotalSeconds:N1} s");
    }

    /// <summary>Applies the restored caches. Call right before the baseline build.</summary>
    public async Task ApplyAsync()
    {
        StartRestore();

        if (_restoreTask is null || _applied)
        {
            return;
        }

        _applied = true;

        Stopwatch stopwatch = Stopwatch.StartNew();
        await _restoreTask;

        if (stopwatch.Elapsed.TotalSeconds >= 1)
        {
            await _job.LogAsync($"[{LogPrefix}] Waited {stopwatch.Elapsed.TotalSeconds:N1} s for the caches to download");
        }

        // The environment is inherited by the build and any compiler servers it starts, for both the baseline and the PR builds.
        if (_sccachePath is not null)
        {
            Directory.CreateDirectory(SccacheDirectory);

            Environment.SetEnvironmentVariable("PATH", $"{Path.GetDirectoryName(_sccachePath)}:{Environment.GetEnvironmentVariable("PATH")}");
            Environment.SetEnvironmentVariable("USE_SCCACHE", "true");
            Environment.SetEnvironmentVariable("SCCACHE_DIR", SccacheDirectory);
            Environment.SetEnvironmentVariable("SCCACHE_CACHE_SIZE", SccacheCacheSize);
            Environment.SetEnvironmentVariable("SCCACHE_IDLE_TIMEOUT", "0");
        }

        Directory.CreateDirectory(RoslynDirectory);
        Environment.SetEnvironmentVariable("ROSLYN_CACHE_PATH", RoslynDirectory);

        // After the environment is set up, as the configure state must match the compiler launcher (sccache) in use.
        if (_cmakeLastModified is not null)
        {
            await CMakeCache.ApplyAsync(_job, CMakeDirectory);
        }

        _baselineBuildStartTime = DateTime.UtcNow;
    }

    /// <summary>
    /// Captures the caches after a full baseline build and uploads them in the background.
    /// Must be called before a PR build modifies the same caches.
    /// </summary>
    public async Task SaveAsync()
    {
        if (!_applied || _container is null)
        {
            return;
        }

        try
        {
            if (_sccachePath is not null)
            {
                // Stopping the server flushes the cache and logs its hit statistics. The PR build starts a new server.
                await _job.RunProcessAsync(_sccachePath, "--stop-server", logPrefix: "sccache", checkExitCode: false);

                if (IsStale(_nativeLastModified))
                {
                    await CaptureAndUploadAsync(NativeBlobName, SccacheDirectory, compressed: false);
                }
            }

            if (await PruneRoslynCacheAsync() && IsStale(_roslynLastModified))
            {
                await CaptureAndUploadAsync(RoslynBlobName, RoslynDirectory, compressed: true);
            }

            // The configure state is tiny, so it's always refreshed, unless the baseline isn't plain main.
            string cmakeArchive = Path.Combine(_root, "cmake-upload.tar.zst");
            if (!HasMergedInChanges && await CMakeCache.TryCreateArchiveAsync(_job, cmakeArchive))
            {
                _job.PendingTasks.Enqueue(UploadAsync(CMakeBlobName, cmakeArchive));
            }
        }
        catch (Exception ex) when (!_job.JobTimeout.IsCancellationRequested)
        {
            await _job.LogAsync($"[{LogPrefix}] Failed to capture the caches: {ex}");
        }

        static bool IsStale(DateTimeOffset? lastModified) =>
            lastModified is null || DateTimeOffset.UtcNow - lastModified.Value > s_refreshInterval;
    }

    [SupportedOSPlatform("linux")]
    private async Task InstallSccacheAsync()
    {
        string target = $"{(JobBase.IsArm ? "aarch64" : "x86_64")}-unknown-linux-musl";
        string url = $"https://github.com/mozilla/sccache/releases/download/v{SccacheVersion}/sccache-v{SccacheVersion}-{target}.tar.gz";
        string directory = Path.Combine(_root, "sccache-bin");

        try
        {
            Directory.CreateDirectory(directory);

            await using (Stream content = await _job.HttpClient.GetStreamAsync(url, _job.JobTimeout))
            await using (var gzip = new GZipStream(content, CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(gzip, directory, overwriteFiles: true, _job.JobTimeout);
            }

            string path = Path.Combine(directory, $"sccache-v{SccacheVersion}-{target}", "sccache");
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);

            await _job.RunProcessAsync(path, "--version", logPrefix: "sccache");

            _sccachePath = path;
        }
        catch (Exception ex) when (!_job.JobTimeout.IsCancellationRequested)
        {
            await _job.LogAsync($"[{LogPrefix}] Failed to install sccache, the native build won't be cached: {ex.Message}");
        }
    }

    /// <summary>Downloads and extracts a cache, returning when it was last uploaded, or null if it isn't available.</summary>
    private async Task<DateTimeOffset?> DownloadAsync(string blobName, string destination, bool compressed)
    {
        BlobClient blob = _container!.GetBlobClient(blobName);
        string archivePath = Path.Combine(_root, $"{Path.GetFileName(blobName)}.download");

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();

            BlobProperties properties;
            try
            {
                properties = await blob.GetPropertiesAsync(cancellationToken: _job.JobTimeout);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                await _job.LogAsync($"[{LogPrefix}] No '{blobName}' cache available");
                return null;
            }

            await blob.DownloadToAsync(archivePath, new BlobDownloadToOptions { TransferOptions = s_transferOptions }, _job.JobTimeout);
            TimeSpan downloadTime = stopwatch.Elapsed;

            Directory.CreateDirectory(destination);

            await using (FileStream fs = File.OpenRead(archivePath))
            await using (Stream stream = compressed ? new ZstandardStream(fs, CompressionMode.Decompress) : fs)
            {
                await TarFile.ExtractToDirectoryAsync(stream, destination, overwriteFiles: true, _job.JobTimeout);
            }

            TimeSpan age = DateTimeOffset.UtcNow - properties.LastModified;
            await _job.LogAsync($"[{LogPrefix}] Restored '{blobName}' ({properties.ContentLength / 1024 / 1024} MB, {age.TotalHours:N1} hours old): " +
                $"downloaded in {downloadTime.TotalSeconds:N1} s, extracted in {(stopwatch.Elapsed - downloadTime).TotalSeconds:N1} s");

            return properties.LastModified;
        }
        catch (Exception ex) when (!_job.JobTimeout.IsCancellationRequested)
        {
            await _job.LogAsync($"[{LogPrefix}] Failed to restore '{blobName}': {ex.Message}");

            // Don't leave a partially extracted cache behind.
            DeleteDirectory(destination);
            return null;
        }
        finally
        {
            TryDeleteFile(archivePath);
        }
    }

    /// <summary>
    /// Drops entries that the baseline build didn't use, so that the cache doesn't grow with every commit.
    /// Uses the compiler server from the runtime's own SDK, like the runtime's CI does.
    /// </summary>
    /// <returns>Whether the cache was pruned successfully and can be uploaded.</returns>
    private async Task<bool> PruneRoslynCacheAsync()
    {
        try
        {
            string dotnet = Path.GetFullPath("runtime/.dotnet/dotnet");

            List<string> versionOutput = [];
            await _job.RunProcessAsync(dotnet, "--version", versionOutput, workDir: "runtime", logPrefix: "Roslyn cache", suppressOutputLogs: true);
            string sdkVersion = versionOutput.Last(l => !string.IsNullOrWhiteSpace(l)).Trim();

            string compilerServer = Path.GetFullPath($"runtime/.dotnet/sdk/{sdkVersion}/Roslyn/bincore/VBCSCompiler.dll");

            if (!File.Exists(compilerServer))
            {
                await _job.LogAsync($"[{LogPrefix}] '{compilerServer}' not found, not uploading the Roslyn cache");
                return false;
            }

            List<string> output = [];
            int exitCode = await _job.RunProcessAsync(dotnet,
                $"\"{compilerServer}\" -purgecache:{_baselineBuildStartTime:yyyy-MM-ddTHH:mm:ssZ} -cachepath:\"{RoslynDirectory}\"",
                output, logPrefix: "Roslyn cache", checkExitCode: false);

            return exitCode == 0 && output.Any(l => l.TrimEnd().EndsWith("Errors: 0", StringComparison.Ordinal));
        }
        catch (Exception ex) when (!_job.JobTimeout.IsCancellationRequested)
        {
            await _job.LogAsync($"[{LogPrefix}] Failed to prune the Roslyn cache, not uploading it: {ex.Message}");
            return false;
        }
    }

    /// <summary>Archives a cache synchronously (before it is modified again) and uploads it in the background.</summary>
    private async Task CaptureAndUploadAsync(string blobName, string directory, bool compressed)
    {
        string archivePath = Path.Combine(_root, $"{Path.GetFileName(blobName)}.upload");

        try
        {
            await using (FileStream fs = File.Create(archivePath))
            await using (Stream stream = compressed ? new ZstandardStream(fs, CompressionLevel.Fastest) : fs)
            {
                await TarFile.CreateFromDirectoryAsync(directory, stream, includeBaseDirectory: false, _job.JobTimeout);
            }
        }
        catch
        {
            TryDeleteFile(archivePath);
            throw;
        }

        _job.PendingTasks.Enqueue(UploadAsync(blobName, archivePath));
    }

    private async Task UploadAsync(string blobName, string archivePath)
    {
        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            long size = new FileInfo(archivePath).Length;

            await _container!.GetBlobClient(blobName).UploadAsync(archivePath, new BlobUploadOptions { TransferOptions = s_transferOptions }, _job.JobTimeout);

            await _job.LogAsync($"[{LogPrefix}] Uploaded '{blobName}' ({size / 1024 / 1024} MB) in {stopwatch.Elapsed.TotalSeconds:N1} s");
        }
        catch (Exception ex) when (!_job.JobTimeout.IsCancellationRequested)
        {
            await _job.LogAsync($"[{LogPrefix}] Failed to upload '{blobName}': {ex.Message}");
        }
        finally
        {
            TryDeleteFile(archivePath);
        }
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
