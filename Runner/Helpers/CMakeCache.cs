using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO.Compression;

namespace Runner.Helpers;

/// <summary>
/// Persists the CMake configure state (cached check results and compiler detection) of runtime builds between jobs.
/// Configuring from scratch takes ~1 minute across the CoreCLR Release/Checked, native libraries and corehost builds,
/// while reconfiguring with an existing cache takes ~1 second per build directory.
/// <para>
/// Only the configure state is cached, never build outputs, so a fresh clone still builds everything.
/// The cache is only reused when the build path, CMake and the compilers match the ones that produced it.
/// The runtime's gen-buildsys.sh additionally reconfigures from scratch if its compiler inputs changed.
/// </para>
/// </summary>
internal static partial class CMakeCache
{
    private const string MetadataKey = "RunnerCacheSasUri";
    private const string ObjDirectory = "runtime/artifacts/obj";
    private const string ManifestName = "cmake-cache-manifest.json";
    private const string CacheFileName = "CMakeCache.txt";

    private static string BlobName => $"cmake-cache-linux-{JobBase.Arch}.tar.zst";

    private sealed record Manifest(string RuntimeDirectory, string Commit, DateTime CreatedAt, Dictionary<string, string> Toolchain);

    /// <summary>
    /// The cache is produced from, and only applied to, baseline builds of unmodified dotnet/runtime main.
    /// Other branches and older commits may configure differently, and may predate gen-buildsys.sh reconfiguring
    /// from scratch when the compiler changes.
    /// </summary>
    private static bool TryGetContainerSasUri(JobBase job, [NotNullWhen(true)] out string? containerSasUri)
    {
        containerSasUri = null;

        return OperatingSystem.IsLinux() &&
            job.BaseRepo.Equals("dotnet/runtime", StringComparison.OrdinalIgnoreCase) &&
            job.BaseBranch == "main" &&
            job.BaseCommit is null &&
            !job.Metadata.ContainsKey("dependsOn") &&
            job.Metadata.TryGetValue(MetadataKey, out containerSasUri);
    }

    public static async Task TryRestoreAsync(JobBase job)
    {
        if (!TryGetContainerSasUri(job, out string? containerSasUri))
        {
            return;
        }

        string extractDirectory = Path.GetFullPath("cmake-cache-restore");

        try
        {
            using (HttpResponseMessage response = await job.HttpClient.GetAsync(GetBlobUrl(containerSasUri), HttpCompletionOption.ResponseHeadersRead, job.JobTimeout))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    await job.LogAsync("[CMake cache] No cache available");
                    return;
                }

                response.EnsureSuccessStatusCode();

                DeleteDirectory(extractDirectory);
                Directory.CreateDirectory(extractDirectory);

                await using Stream content = await response.Content.ReadAsStreamAsync(job.JobTimeout);
                await using var zstd = new ZstandardStream(content, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(zstd, extractDirectory, overwriteFiles: true, job.JobTimeout);
            }

            Manifest manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(Path.Combine(extractDirectory, ManifestName), job.JobTimeout))
                ?? throw new InvalidDataException("Missing manifest");

            if (manifest.RuntimeDirectory != Path.GetFullPath("runtime"))
            {
                await job.LogAsync($"[CMake cache] Not using the cache: it was created in '{manifest.RuntimeDirectory}', not '{Path.GetFullPath("runtime")}'");
                return;
            }

            Dictionary<string, string> toolchain = await GetToolchainAsync(job, manifest.Toolchain.Keys);

            foreach ((string tool, string version) in manifest.Toolchain)
            {
                if (toolchain[tool] != version)
                {
                    await job.LogAsync($"[CMake cache] Not using the cache: '{tool}' changed from '{version}' to '{toolchain[tool]}'");
                    return;
                }
            }

            int restored = 0;

            // Shortest paths first so that a nested build directory is restored together with its parent.
            foreach (string cacheFile in Directory.GetFiles(extractDirectory, CacheFileName, SearchOption.AllDirectories).OrderBy(f => f.Length))
            {
                string sourceDirectory = Path.GetDirectoryName(cacheFile)!;
                string destinationDirectory = Path.Combine(ObjDirectory, Path.GetRelativePath(extractDirectory, sourceDirectory));

                // Never replace the state of a directory that has already been configured.
                if (File.Exists(Path.Combine(destinationDirectory, CacheFileName)))
                {
                    continue;
                }

                foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
                {
                    string destination = Path.Combine(destinationDirectory, Path.GetRelativePath(sourceDirectory, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(file, destination, overwrite: true);
                }

                restored++;
            }

            await job.LogAsync($"[CMake cache] Restored {restored} build directories from commit {manifest.Commit} ({manifest.CreatedAt:u})");
        }
        catch (Exception ex) when (!job.JobTimeout.IsCancellationRequested)
        {
            await job.LogAsync($"[CMake cache] Failed to restore the cache: {ex}");
        }
        finally
        {
            DeleteDirectory(extractDirectory);
        }
    }

    /// <summary>
    /// Captures the current CMake configure state and uploads it in the background.
    /// Must be called before anything else (e.g. a PR build) reconfigures the same build directories.
    /// </summary>
    public static async Task TrySaveAsync(JobBase job)
    {
        if (!TryGetContainerSasUri(job, out string? containerSasUri))
        {
            return;
        }

        string archivePath = Path.GetFullPath(BlobName);

        try
        {
            List<string> files = [];
            HashSet<string> compilers = [];

            foreach (string cacheFile in Directory.EnumerateFiles(ObjDirectory, CacheFileName, SearchOption.AllDirectories))
            {
                string buildDirectory = Path.GetDirectoryName(cacheFile)!;

                files.Add(cacheFile);

                string compilerInputs = Path.Combine(buildDirectory, "cmake_compiler_inputs.txt");
                if (File.Exists(compilerInputs))
                {
                    files.Add(compilerInputs);
                }

                // CMakeFiles/<cmake version>/ holds the compiler and system detection results.
                string cmakeFiles = Path.Combine(buildDirectory, "CMakeFiles");
                if (Directory.Exists(cmakeFiles))
                {
                    foreach (string versionDirectory in Directory.GetDirectories(cmakeFiles).Where(d => CMakeVersionDirectoryRegex().IsMatch(Path.GetFileName(d))))
                    {
                        files.AddRange(Directory.EnumerateFiles(versionDirectory, "*", SearchOption.AllDirectories));
                    }
                }

                foreach (string line in File.ReadLines(cacheFile))
                {
                    if (CompilerCacheEntryRegex().Match(line) is { Success: true } match)
                    {
                        compilers.Add(match.Groups[1].Value.Trim());
                    }
                }
            }

            if (files.Count == 0)
            {
                return;
            }

            var manifest = new Manifest(
                Path.GetFullPath("runtime"),
                await GitHelper.GetCurrentCommitAsync(job, "runtime"),
                DateTime.UtcNow,
                await GetToolchainAsync(job, ["cmake", .. compilers]));

            await using (FileStream fs = File.Create(archivePath))
            await using (var zstd = new ZstandardStream(fs, CompressionLevel.Optimal))
            await using (var writer = new TarWriter(zstd))
            {
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, ManifestName)
                {
                    DataStream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest)),
                }, job.JobTimeout);

                foreach (string file in files)
                {
                    await writer.WriteEntryAsync(file, Path.GetRelativePath(ObjDirectory, file).Replace('\\', '/'), job.JobTimeout);
                }
            }

            await job.LogAsync($"[CMake cache] Captured {files.Count} files ({new FileInfo(archivePath).Length / 1024} KB)");

            job.PendingTasks.Enqueue(UploadAsync(job, GetBlobUrl(containerSasUri), archivePath));
        }
        catch (Exception ex) when (!job.JobTimeout.IsCancellationRequested)
        {
            await job.LogAsync($"[CMake cache] Failed to capture the cache: {ex}");
            try { File.Delete(archivePath); } catch { }
        }
    }

    private static async Task UploadAsync(JobBase job, string url, string archivePath)
    {
        try
        {
            await using FileStream fs = File.OpenRead(archivePath);
            using var content = new StreamContent(fs);
            using HttpResponseMessage response = await job.HttpClient.PostAsync(url, content, job.JobTimeout);

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                await job.LogAsync("[CMake cache] Another job is uploading the cache, skipping");
                return;
            }

            response.EnsureSuccessStatusCode();

            await job.LogAsync("[CMake cache] Uploaded the cache");
        }
        catch (Exception ex) when (!job.JobTimeout.IsCancellationRequested)
        {
            await job.LogAsync($"[CMake cache] Failed to upload the cache: {ex}");
        }
        finally
        {
            try { File.Delete(archivePath); } catch { }
        }
    }

    /// <summary>Maps each tool (cmake, or a compiler path) to the first line of its --version output.</summary>
    private static async Task<Dictionary<string, string>> GetToolchainAsync(JobBase job, IEnumerable<string> tools)
    {
        Dictionary<string, string> versions = [];

        foreach (string tool in tools)
        {
            try
            {
                List<string> output = [];
                int exitCode = await job.RunProcessAsync(tool, "--version", output, logPrefix: "CMake cache", checkExitCode: false, suppressOutputLogs: true, suppressStartingLog: true);

                versions[tool] = exitCode == 0 && output.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) is { } line
                    ? line.Trim()
                    : $"<exit code {exitCode}>";
            }
            catch (Exception ex) when (!job.JobTimeout.IsCancellationRequested)
            {
                versions[tool] = $"<unavailable: {ex.Message}>";
            }
        }

        return versions;
    }

    private static string GetBlobUrl(string containerSasUri)
    {
        int queryOffset = containerSasUri.IndexOf('?');
        return $"{containerSasUri.AsSpan(0, queryOffset)}/{BlobName}{containerSasUri.AsSpan(queryOffset)}";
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

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex CMakeVersionDirectoryRegex();

    [GeneratedRegex(@"^CMAKE_(?:C|CXX)_COMPILER:[A-Z]+=(/.+)$")]
    private static partial Regex CompilerCacheEntryRegex();
}
