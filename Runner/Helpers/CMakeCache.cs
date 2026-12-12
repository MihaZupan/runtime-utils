using System.Formats.Tar;
using System.IO.Compression;

namespace Runner.Helpers;

/// <summary>
/// Captures and applies the CMake configure state (cached check results and compiler detection) of runtime builds.
/// Configuring from scratch takes ~1 minute across the CoreCLR Release/Checked, native libraries and corehost builds,
/// while reconfiguring with an existing cache takes ~1 second per build directory.
/// <para>
/// Only the configure state is captured, never build outputs. It is only applied when the build path, CMake, the compilers
/// and the compiler launcher (e.g. sccache) match the ones that produced it. The runtime's gen-buildsys.sh additionally
/// reconfigures from scratch if its compiler inputs changed. Transport is handled by <see cref="BuildCache"/>.
/// </para>
/// </summary>
internal static partial class CMakeCache
{
    private const string ObjDirectory = "runtime/artifacts/obj";
    private const string ManifestName = "cmake-cache-manifest.json";
    private const string CacheFileName = "CMakeCache.txt";

    private sealed record Manifest(string RuntimeDirectory, string Commit, DateTime CreatedAt, Dictionary<string, string> Toolchain);

    /// <summary>Applies a previously captured configure state, extracted into <paramref name="extractedDirectory"/>.</summary>
    public static async Task ApplyAsync(JobBase job, string extractedDirectory)
    {
        try
        {
            Manifest manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(Path.Combine(extractedDirectory, ManifestName), job.JobTimeout))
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
            foreach (string cacheFile in Directory.GetFiles(extractedDirectory, CacheFileName, SearchOption.AllDirectories).OrderBy(f => f.Length))
            {
                string sourceDirectory = Path.GetDirectoryName(cacheFile)!;
                string destinationDirectory = Path.Combine(ObjDirectory, Path.GetRelativePath(extractedDirectory, sourceDirectory));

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
            await job.LogAsync($"[CMake cache] Failed to apply the cache: {ex}");
        }
    }

    /// <summary>
    /// Captures the current configure state into a zstd-compressed tarball.
    /// Must be called before anything else (e.g. a PR build) reconfigures the same build directories.
    /// </summary>
    /// <returns>Whether any configure state was captured.</returns>
    public static async Task<bool> TryCreateArchiveAsync(JobBase job, string archivePath)
    {
        List<string> files = [];
        HashSet<string> tools = ["cmake"];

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

            // The compilers and any compiler launcher (e.g. sccache) recorded in the cache must be available and unchanged
            // wherever it is applied: CMake keeps using the cached values instead of detecting them again.
            foreach (string line in File.ReadLines(cacheFile))
            {
                if (CompilerCacheEntryRegex().Match(line) is { Success: true } match)
                {
                    tools.Add(match.Groups[1].Value.Trim());
                }
            }
        }

        if (files.Count == 0)
        {
            return false;
        }

        var manifest = new Manifest(
            Path.GetFullPath("runtime"),
            await GitHelper.GetCurrentCommitAsync(job, "runtime"),
            DateTime.UtcNow,
            await GetToolchainAsync(job, tools));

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

        await job.LogAsync($"[CMake cache] Captured {files.Count} files");

        return true;
    }

    /// <summary>Maps each tool (cmake, a compiler path, or a compiler launcher) to the first line of its --version output.</summary>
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

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex CMakeVersionDirectoryRegex();

    [GeneratedRegex(@"^CMAKE_(?:C|CXX)_COMPILER(?:_LAUNCHER)?:[A-Z]+=(\S.*)$")]
    private static partial Regex CompilerCacheEntryRegex();
}
