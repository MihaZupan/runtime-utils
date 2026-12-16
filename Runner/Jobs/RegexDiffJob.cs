using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Serialization;

namespace Runner.Jobs;

internal sealed class RegexDiffJob : JobBase
{
    private const string KnownPatternsPath = "KnownPatterns.json";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        IncludeFields = true
    };

    private string _lastBuiltMainCommit = "none";
    private KnownPattern[]? _cachedKnownPatterns;
    private Dictionary<KnownPattern, string>? _mainSources;

    public RegexDiffJob(HttpClient client, Dictionary<string, string> metadata) : base(client, metadata) { }
    public RegexDiffJob(HttpClient client, string runnerId, string runnerToken) : base(client, runnerId, runnerToken) { }

    public override async Task RunPreparedRunnerAsync()
    {
        Metadata[nameof(BaseRepo)] = Metadata[nameof(PrRepo)] = "dotnet/runtime";
        Metadata[nameof(BaseBranch)] = Metadata[nameof(PrBranch)] = "main";

        await AptHelper.RunAptGetAsync(this, "update");

        int failedBuilds = 0;

        while (true)
        {
            await WaitForPendingTasksAsync();

            await JitDiffJob.CloneRuntimeAndSetupToolsAsync(this);

            if (await GitHelper.GetCurrentCommitAsync(this, "runtime") != _lastBuiltMainCommit)
            {
                try
                {
                    await JitDiffJob.BuildAndCopyRuntimeBranchBitsAsync(this, "main", uploadArtifacts: false, buildChecked: true);
                    failedBuilds = 0;
                }
                catch when (failedBuilds <= 10)
                {
                    failedBuilds++;

                    await LogAsync("Build failed. Retrying ...");
                    await Task.Delay(TimeSpan.FromMinutes(1) * Math.Pow(2, failedBuilds));

                    if (await RunProcessAsync("git", "clean -fdx", workDir: "runtime", checkExitCode: false) != 0)
                    {
                        await Task.Delay(10_000);
                        await RunProcessAsync("git", "clean -fdx", workDir: "runtime", checkExitCode: false);
                    }

                    continue;
                }

                await RuntimeHelpers.InstallRuntimeDotnetSdkAsync(this);

                _lastBuiltMainCommit = await GitHelper.GetCurrentCommitAsync(this, "runtime");

                _cachedKnownPatterns ??= await DownloadKnownPatternsAsync();
                _mainSources = await RunSourceGeneratorOnKnownPatternsAsync("main");
            }

            await WaitForPendingTasksAsync();

            Stopwatch timeSinceLastBuild = Stopwatch.StartNew();

            while (timeSinceLastBuild.Elapsed.TotalMinutes < 30)
            {
                if (await TryAnnounceAndSwitchToLiveJobAsync())
                {
                    return;
                }
            }
        }
    }

    protected override async Task RunJobCoreAsync()
    {
        bool runJitDiff = TryGetFlag("JitDiff");

        if (!UsingPreparedRunner)
        {
            await ChangeWorkingDirectoryToRamOrFastestDiskAsync();
        }

        KnownPattern[] knownPatterns = _cachedKnownPatterns ?? await DownloadKnownPatternsAsync();

        await JitDiffJob.CloneRuntimeAndSetupToolsAsync(this);

        bool mainAlreadyBuilt = await GitHelper.GetCurrentCommitAsync(this, "runtime") == _lastBuiltMainCommit;

        if (!mainAlreadyBuilt)
        {
            await JitDiffJob.BuildAndCopyRuntimeBranchBitsAsync(this, "main", uploadArtifacts: false, buildChecked: runJitDiff);

            _mainSources = await RunSourceGeneratorOnKnownPatternsAsync("main");
        }

        await RunProcessAsync("git", "switch pr", workDir: "runtime");

        await JitDiffJob.BuildAndCopyRuntimeBranchBitsAsync(this, "pr", uploadArtifacts: false, buildChecked: runJitDiff);

        var prSources = await RunSourceGeneratorOnKnownPatternsAsync("pr");

        var entries = await CreateRegexEntriesAsync(_mainSources!, prSources);

        await DiffRegexSourcesAsync(entries);

        await ExtractSearchValuesInfoAsync(entries);

        await UploadSourceGeneratorResultsAsync(entries);

        if (runJitDiff)
        {
            if (!UsingPreparedRunner)
            {
                await RuntimeHelpers.InstallRuntimeDotnetSdkAsync(this);
            }

            await RunJitDiffAsync(knownPatterns, entries);
        }
    }

    private async Task<KnownPattern[]> DownloadKnownPatternsAsync()
    {
        KnownPattern[]? knownPatterns = await HttpClient.GetFromJsonAsync<KnownPattern[]>(
            "https://raw.githubusercontent.com/dotnet/runtime-assets/main/src/System.Text.RegularExpressions.TestData/Regex_RealWorldPatterns.json",
            s_jsonOptions);

        ArgumentNullException.ThrowIfNull(knownPatterns);
        ArgumentOutOfRangeException.ThrowIfZero(knownPatterns.Length);

        await LogAsync($"Downloaded {knownPatterns.Length} patterns");

        knownPatterns = knownPatterns
            .Distinct()
            .ToArray();

        await LogAsync($"Using {knownPatterns.Length} distinct patterns");

        // 'Compiled' doesn't matter for the source generator.
        knownPatterns = knownPatterns
            .GroupBy(pattern => new KnownPattern(pattern.Pattern, pattern.Options & ~RegexOptions.Compiled, pattern.Count))
            .Select(g => new KnownPattern(g.Key.Pattern, g.Key.Options, g.Sum(p => p.Count)))
            .ToArray();

        await LogAsync($"Using {knownPatterns.Length} distinct patterns after removing 'RegexOptions.Compiled'");

        knownPatterns = knownPatterns
            .OrderByDescending(p => p.Count)
            .ThenBy(p => p.Pattern, StringComparer.Ordinal)
            .ThenBy(p => p.Options)
            .ToArray();

        File.WriteAllText(KnownPatternsPath, JsonSerializer.Serialize(knownPatterns, s_jsonOptions));

        return knownPatterns;
    }

    private async Task<Dictionary<KnownPattern, string>> RunSourceGeneratorOnKnownPatternsAsync(string branch)
    {
        await LogAsync($"Generating {branch} Regex sources ...");

        const string TestFilePath = "src/libraries/System.Text.RegularExpressions/tests/FunctionalTests/RegexGeneratorParserTests.cs";

        string resultsPath = Path.GetFullPath($"results-{branch}.json");

        string patchSource =
            $$$""""
            public class InjectedGenerateAllSourcesTestClass
            {
                private record RegexEntry(string Pattern, RegexOptions Options, int Count);
                private record EntryWithGeneratedSource(string Pattern, RegexOptions Options, int Count, string OutputSource);

                [Fact]
                public async Task GenerateAllSourcesAsync()
                {
                    if (System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription.Contains("Framework", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    const string JsonPath = @"{{{Path.GetFullPath(KnownPatternsPath)}}}";
                    var regexEntries = System.Text.Json.JsonSerializer.Deserialize<RegexEntry[]>(System.IO.File.ReadAllText(JsonPath));
                    int entriesProcessed = 0;

                    List<EntryWithGeneratedSource> sources = new();

                    await Parallel.ForAsync(0, regexEntries.Length, async (i, _) =>
                    {
                        RegexEntry entry = regexEntries[i];
                        string program =
                            $$"""
                            using System.Text.RegularExpressions;
                            partial class C{{i}}
                            {
                                [GeneratedRegex({{SymbolDisplay.FormatLiteral(entry.Pattern, quote: true)}}, (RegexOptions){{(int)entry.Options}})]
                                public static partial Regex KnownRegex_{{i}}();
                            }
                            """;

                        try
                        {
                            string actual = await RegexGeneratorHelper.GenerateSourceText(program, allowUnsafe: true, checkOverflow: false);

                            lock (sources)
                            {
                                sources.Add(new EntryWithGeneratedSource(entry.Pattern, entry.Options, entry.Count, actual));
                            }
                        }
                        catch (Exception ex) when (ex.ToString().Contains("info SYSLIB1044", StringComparison.Ordinal)) { }

                        int currentProcessed = System.Threading.Interlocked.Increment(ref entriesProcessed);
                        if (currentProcessed % 1_000 == 0)
                        {
                            System.Console.WriteLine($"Processed {currentProcessed} out of {regexEntries.Length} patterns");
                        }
                    });

                    System.IO.File.WriteAllText(@"{{{resultsPath}}}", System.Text.Json.JsonSerializer.Serialize(sources));
                }
            }
            """";
        patchSource = string.Join('\n', patchSource.ReplaceLineEndings("\n").Split('\n').Select(l => $"    {l}"));

        await LogAsync($"Injecting test source patch:\n{TestFilePath}\n{patchSource}");
        string testSource = File.ReadAllText($"runtime/{TestFilePath}");
        int offset = testSource.IndexOf('{') + 1;
        testSource = $"{testSource.AsSpan(0, offset)}\n{patchSource}{testSource.AsSpan(offset)}";
        File.WriteAllText($"runtime/{TestFilePath}", testSource);

        const string RegexTestsPath = "src/libraries/System.Text.RegularExpressions/tests/FunctionalTests";
        const string XUnitMethodName = "System.Text.RegularExpressions.Tests.InjectedGenerateAllSourcesTestClass.GenerateAllSourcesAsync";
        await RunProcessAsync("bash", $"dotnet.sh build {RegexTestsPath} /t:Test -c Release /p:XUnitMethodName={XUnitMethodName}",
            logPrefix: $"Generating sources for {branch}", workDir: "runtime", envVars: RuntimeHelpers.RuntimeBuildEnvVars);

        await RunProcessAsync("git", $"checkout {TestFilePath}", workDir: "runtime");

        EntryWithGeneratedSource[] generatedSources = JsonSerializer.Deserialize<EntryWithGeneratedSource[]>(File.ReadAllText(resultsPath), s_jsonOptions)!;

        return generatedSources.ToDictionary(s => new KnownPattern(s.Pattern, s.Options, s.Count), s => s.OutputSource);
    }

    private async Task<RegexEntry[]> CreateRegexEntriesAsync(Dictionary<KnownPattern, string> mainSources, Dictionary<KnownPattern, string> prSources)
    {
        RegexEntry[] entries = mainSources
            .Where(main => prSources.ContainsKey(main.Key))
            .Select(main => new RegexEntry
            {
                Regex = main.Key,
                MainSource = main.Value,
                PrSource = prSources[main.Key]
            })
            .OrderByDescending(r => r.Regex.Count)
            .ThenBy(r => r.Regex.Pattern, StringComparer.Ordinal)
            .ThenBy(r => r.Regex.Options)
            .ToArray();

        await LogAsync($"Combined {mainSources.Count} main sources and {prSources.Count} pr sources into {entries.Length} entries");

        return entries;
    }

    private async Task DiffRegexSourcesAsync(RegexEntry[] entries)
    {
        await LogAsync("Calculating diffs in generated sources ...");

        int entriesProcessed = 0;

        await Parallel.ForAsync(0, entries.Length, async (i, _) =>
        {
            RegexEntry entry = entries[i];
            string mainSource = entry.MainSource;
            string prSource = entry.PrSource;

            if (mainSource != prSource)
            {
                string mainFile = $"main-{i}.cs";
                string prFile = $"pr-{i}.cs";

                File.WriteAllText(mainFile, mainSource);
                File.WriteAllText(prFile, prSource);

                List<string> shortDiffLines = await GitHelper.DiffAsync(this, mainFile, prFile);
                List<string> fullDiffLines = await GitHelper.DiffAsync(this, mainFile, prFile, fullContext: true);

                File.Delete(mainFile);
                File.Delete(prFile);

                TrimExcessLeadingWhiteSpace(shortDiffLines);

                entry.ShortDiff = string.Join('\n', shortDiffLines);
                entry.FullDiff = string.Join('\n', fullDiffLines);
            }

            int currentProcessed = Interlocked.Increment(ref entriesProcessed);
            if (currentProcessed % 1_000 == 0)
            {
                await LogAsync($"Generated diffs for {currentProcessed} out of {entries.Length} patterns");
            }
        });

        static void TrimExcessLeadingWhiteSpace(List<string> lines)
        {
            if (lines.Count == 0)
                return;

            if (lines[0].AsSpan().TrimEnd().Length == 0)
            {
                lines.RemoveAt(0);
            }

            if (lines.Count == 0)
                return;

            if (lines[^1].AsSpan().TrimEnd().Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            if (lines.Count == 0)
                return;

            int minOffset = lines.Where(l => l.Length > 0).Min(CountWhiteSpace);

            if (minOffset <= 3)
                return;

            minOffset -= 2;

            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                if (line.Length > 0)
                {
                    lines[i] = line[0] is '+' or '-'
                        ? $"{line[0]}{line.AsSpan(minOffset - 1)}"
                        : line.Substring(minOffset);
                }
            }

            static int CountWhiteSpace(string line)
            {
                int i = 0;
                if (line.StartsWith('+') || line.StartsWith('-'))
                {
                    i++;
                }

                while (i < line.Length && char.IsWhiteSpace(line[i]))
                {
                    i++;
                }

                return i;
            }
        }
    }

    private async Task ExtractSearchValuesInfoAsync(RegexEntry[] entries)
    {
        await LogAsync("Extracting SearchValues constructors from generated sources ...");

        await Parallel.ForEachAsync(entries, async (entry, _) =>
        {
            try
            {
                ExtractSearchValuesInfo(entry);
            }
            catch (Exception ex)
            {
                await LogAsync($"Failed to extract SearchValues: {ex}\n\n{entry.PrSource}");
            }
        });

        static void ExtractSearchValuesInfo(RegexEntry entry)
        {
            string source = entry.PrSource;

            List<(string, string)> searchValuesOfChar = [];
            List<(string[], StringComparison)> searchValuesOfString = [];

            int utilitiesOffset = source.IndexOf("file static class Utilities", StringComparison.Ordinal);
            if (utilitiesOffset >= 0)
            {
                ReadOnlySpan<char> utilities = source.AsSpan(utilitiesOffset);

                foreach (var line in utilities.EnumerateLines())
                {
                    var trimmed = line.TrimStart(' ');

                    if (trimmed.StartsWith("internal static readonly SearchValues<char>", StringComparison.Ordinal))
                    {
                        trimmed = trimmed.Slice("internal static readonly SearchValues<char>".Length + 1);

                        string name = trimmed.Slice(0, trimmed.IndexOf(' ')).Trim().ToString();

                        int startOffset = trimmed.IndexOf("SearchValues.Create(", StringComparison.Ordinal);
                        trimmed = trimmed.Slice(startOffset + "SearchValues.Create(".Length);
                        int endOffset = trimmed.LastIndexOf(");", StringComparison.Ordinal);
                        trimmed = trimmed.Slice(0, endOffset);

                        if (trimmed == "\"\"") continue;

                        searchValuesOfChar.Add((name, ParseCSharpLiteral(trimmed, out _)));
                    }
                    else if (trimmed.StartsWith("internal static readonly SearchValues<string>", StringComparison.Ordinal))
                    {
                        // SearchValues.Create(["foo", "bar"], StringComparison.SomeType);
                        int startOffset = trimmed.IndexOf("SearchValues.Create([", StringComparison.Ordinal);
                        trimmed = trimmed.Slice(startOffset + "SearchValues.Create([".Length);
                        int endOffset = trimmed.LastIndexOf(");", StringComparison.Ordinal);
                        trimmed = trimmed.Slice(0, endOffset);
                        // "foo", "bar"], StringComparison.SomeType

                        StringComparison comparisonType = Enum.Parse<StringComparison>(trimmed.Slice(trimmed.LastIndexOf('.') + 1));

                        trimmed = trimmed.Slice(0, trimmed.LastIndexOf(']'));
                        // "foo", "bar"

                        ArgumentOutOfRangeException.ThrowIfZero(trimmed.Length);

                        List<string> values = [];

                        while (!trimmed.IsEmpty)
                        {
                            if (trimmed.StartsWith(", ", StringComparison.Ordinal))
                            {
                                trimmed = trimmed.Slice(2);
                            }

                            values.Add(ParseCSharpLiteral(trimmed, out int indexOfEndingQuote));

                            trimmed = trimmed.Slice(indexOfEndingQuote + 1);
                        }

                        searchValuesOfString.Add((values.ToArray(), comparisonType));
                    }
                }
            }

            if (searchValuesOfChar.Count > 0)
            {
                entry.SearchValuesOfChar = searchValuesOfChar.ToArray();
            }

            if (searchValuesOfString.Count > 0)
            {
                entry.SearchValuesOfString = searchValuesOfString.ToArray();
            }
        }

        static string ParseCSharpLiteral(ReadOnlySpan<char> literal, out int indexOfEndingQuote)
        {
            ArgumentOutOfRangeException.ThrowIfZero(literal.Length);
            ArgumentOutOfRangeException.ThrowIfNotEqual(literal[0], '"');

            indexOfEndingQuote = -1;
            StringBuilder sb = new();

            for (int i = 1; i < literal.Length; i++)
            {
                if (literal[i] == '\\' && i + 1 < literal.Length)
                {
                    if (literal[i + 1] == 'u' && i + 5 < literal.Length)
                    {
                        char unicode = (char)ushort.Parse(literal.Slice(i + 2, 4), NumberStyles.HexNumber);
                        sb.Append(unicode);
                        i += 5;
                        continue;
                    }

                    char replacement = literal[i + 1] switch
                    {
                        '\"' => '\"',
                        'a' => '\a',
                        'b' => '\b',
                        'v' => '\v',
                        't' => '\t',
                        'n' => '\n',
                        'f' => '\f',
                        'r' => '\r',
                        'e' => (char)27,
                        '\\' => '\\',
                        '0' => '\0',
                        _ => throw new NotImplementedException(literal[i + 1].ToString())
                    };
                    sb.Append(replacement);
                    i++;
                }
                else if (literal[i] == '"')
                {
                    indexOfEndingQuote = i;
                    break;
                }
                else
                {
                    sb.Append(literal[i]);
                }
            }

            ArgumentOutOfRangeException.ThrowIfNegative(indexOfEndingQuote);
            return sb.ToString();
        }
    }

    private async Task UploadSourceGeneratorResultsAsync(RegexEntry[] entries)
    {
        PendingTasks.Enqueue(Task.Run(async () =>
        {
            using (ZipArchive archive = ZipFile.Open("Results.zip", ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("Results.json", CompressionLevel.Optimal);
                using Stream jsonEntryStream = entry.Open();
                JsonSerializer.Serialize(jsonEntryStream, entries, s_jsonOptions);
            }

            await UploadArtifactAsync("Results.zip");
        }));

        int patternsWithDiffs = entries.Count(e => e.ShortDiff is not null);

        // MihuBot looks for this exact string in logs
        await LogAsync($"NOTE: {patternsWithDiffs} out of {entries.Length} patterns have generated source code changes.");

        DiffExamples sourceExamples = new()
        {
            Summary = $"{patternsWithDiffs:N0} out of {entries.Length:N0} patterns have generated source code changes."
        };
        RegexEntry[] changedEntries = entries.Where(e => e.FullDiff is not null).Take(DiffExamples.MaxEntries).ToArray();
        int diffLimit = Math.Min(DiffExamples.MaxDiffLength, DiffExamples.TotalDiffLength / Math.Max(1, changedEntries.Length));
        foreach (RegexEntry entry in changedEntries)
        {
            string fullDiff = entry.FullDiff!;
            bool compact = fullDiff.Length > diffLimit;
            string text = DiffExamples.LimitDiff(compact ? entry.ShortDiff! : fullDiff, diffLimit, out bool truncated);
            sourceExamples.Entries.Add(new(
                "GeneratedRegex", SymbolDisplay.FormatLiteral(entry.Regex.Pattern, quote: true), "source",
                $"{entry.Regex.Count:N0} uses; options: {entry.Regex.Options}", GetGeneratedRegexCodeBlock(entry.Regex),
                text, compact || truncated));
        }
        if (patternsWithDiffs > changedEntries.Length)
        {
            sourceExamples.Notes.Add($"Showing {changedEntries.Length:N0} source examples; all patterns and full diffs are available in Results.zip.");
        }
        if (sourceExamples.Entries.Any(e => e.Truncated))
        {
            sourceExamples.Notes.Add("Large examples use reduced context or omit their middle; untruncated source diffs are available in Results.zip.");
        }
        await UploadTextArtifactAsync("RegexSourceDiffExamples.json", JsonSerializer.Serialize(sourceExamples));
    }

    private async Task RunJitDiffAsync(KnownPattern[] knownPatterns, RegexEntry[] entries)
    {
        string[] mainAssemblies = await GenerateRegexAssembliesAsync(baseline: true);
        string[] prAssemblies = await GenerateRegexAssembliesAsync(baseline: false);

        await Task.WhenAll(
            JitDiffUtils.RunJitDiffOnAssembliesAsync(this, "artifacts-main", "clr-checked-main", JitDiffJob.DiffsMainDirectory, mainAssemblies),
            JitDiffUtils.RunJitDiffOnAssembliesAsync(this, "artifacts-pr", "clr-checked-pr", JitDiffJob.DiffsPrDirectory, prAssemblies));

        PendingTasks.Enqueue(ZipAndUploadArtifactAsync("jit-diffs", JitDiffJob.DiffsDirectory));

        Task<string> summaryTask = JitDiffUtils.RunJitAnalyzeAsync(this,
            $"{JitDiffJob.DiffsMainDirectory}/{JitDiffJob.DasmSubdirectory}",
            $"{JitDiffJob.DiffsPrDirectory}/{JitDiffJob.DasmSubdirectory}",
            count: 100);
        Task<DiffExamples> examplesTask = DiffExamples.CreateJitAsync(this,
            $"{JitDiffJob.DiffsMainDirectory}/{JitDiffJob.DasmSubdirectory}",
            $"{JitDiffJob.DiffsPrDirectory}/{JitDiffJob.DasmSubdirectory}",
            TryGetExtraInfo, ReplaceDiffName);

        await Task.WhenAll(summaryTask, examplesTask);
        string shortAnalyzeSummary = await summaryTask;
        await UploadTextArtifactAsync("JitAnalyzeSummary.txt", shortAnalyzeSummary);
        DiffExamples examples = await examplesTask;
        examples.Summary += $"\n\n{shortAnalyzeSummary}";
        await UploadTextArtifactAsync("JitDiffExamples.json", JsonSerializer.Serialize(examples));

        async Task<string[]> GenerateRegexAssembliesAsync(bool baseline)
        {
            string suffix = baseline ? "Main" : "Pr";
            string projectsDirectory = $"KnownPatternsProjects{suffix}";
            Directory.CreateDirectory(projectsDirectory);

            List<string> assemblyPaths = [];

            await Parallel.ForAsync(0, Environment.ProcessorCount, async (processorId, _) =>
            {
                string idString = processorId.ToString().PadLeft(Environment.ProcessorCount.ToString().Length, '0');
                string projectName = $"KnownPatterns_{idString}";

                string directory = $"{projectsDirectory}/{projectName}";
                Directory.CreateDirectory(directory);

                File.WriteAllText($"{directory}/{projectName}.csproj",
                    $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <OutputType>Library</OutputType>
                        <TargetFramework>net{DotnetHelpers.GetDotnetVersion()}.0</TargetFramework>
                        <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                      </PropertyGroup>
                    </Project>
                    """);

                Parallel.For(0, entries.Length, i =>
                {
                    if (i % Environment.ProcessorCount != processorId)
                    {
                        return;
                    }

                    RegexEntry entry = entries[i];

                    const string Namespace = "namespace System.Text.RegularExpressions.Generated";

                    string source = baseline ? entry.MainSource : entry.PrSource;

                    int offsetOfPartialClass = source.IndexOf("partial class C", StringComparison.Ordinal);
                    int offsetOfNamespace = source.AsSpan(offsetOfPartialClass).IndexOf(Namespace, StringComparison.Ordinal);

                    ArgumentOutOfRangeException.ThrowIfNotEqual(TryExtractKnownPatternIndex(source, out int index), true);

                    source = source.Remove(offsetOfPartialClass, offsetOfNamespace);
                    source = source.Replace(Namespace, $"namespace Generated_{index}", StringComparison.Ordinal);

                    source = source.Replace("file sealed class", "public sealed class", StringComparison.Ordinal);
                    source = source.Replace("file static class", "internal static class", StringComparison.Ordinal);

                    File.WriteAllText($"{directory}/Regex{index}.cs", source);
                });

                if (TryGetFlag("UploadTestAssemblies"))
                {
                    await ZipAndUploadArtifactAsync($"Project{suffix}_{idString}", directory);
                }

                await RunProcessAsync("bash", "dotnet.sh publish -o artifacts", workDir: directory);

                string artifactsPath = $"{directory}/artifacts";

                if (TryGetFlag("UploadTestAssemblies"))
                {
                    await ZipAndUploadArtifactAsync($"Artifacts{suffix}_{idString}", artifactsPath);
                }

                lock (assemblyPaths)
                {
                    assemblyPaths.Add($"{artifactsPath}/{projectName}.dll");
                }
            });

            return assemblyPaths.ToArray();
        }

        string? TryGetExtraInfo(string name)
        {
            if (TryExtractKnownPatternIndex(name, out int index))
            {
                return GetGeneratedRegexCodeBlock(knownPatterns[index]);
            }

            return null;
        }

        string ReplaceDiffName(string name)
        {
            // Generated_11132.KnownRegex_11132_0+RunnerFactory+Runner:Scan(System.ReadOnlySpan`1[ushort]):this
            // Generated_7625.KnownRegex_7625_0+RunnerFactory+Runner:TryMatchAtCurrentPosition(System.ReadOnlySpan`1[ushort]):ubyte:this
            if (TryExtractKnownPatternIndex(name, out int index))
            {
                int offset = name.IndexOf("+Runner:", StringComparison.Ordinal);
                if (offset >= 0)
                {
                    name = name.Substring(offset + "+Runner:".Length);

                    offset = name.IndexOf('(');
                    if (offset >= 0)
                    {
                        name = name.Substring(0, offset);

                        // KnownRegex_7625_0:TryMatchAtCurrentPosition
                        return $"KnownRegex_{index}:{name}";
                    }
                }
            }

            return name;
        }

        static bool TryExtractKnownPatternIndex(string text, out int index)
        {
            // sealed class KnownRegex_12323_0 : Regex
            // Generated_10533.KnownRegex_10533_0+RunnerFactory+Runner:TryMatchAtCurrentPosition(System.ReadOnlySpan`1[ushort]):ubyte:this
            int offset = text.IndexOf("KnownRegex_", StringComparison.Ordinal);

            if (offset >= 0)
            {
                ReadOnlySpan<char> number = text.AsSpan(offset + "KnownRegex_".Length);
                int numberLength = number.IndexOfAnyExceptInRange('0', '9');
                if (numberLength > 0 && int.TryParse(number.Slice(0, numberLength), out index))
                {
                    return true;
                }
            }

            index = -1;
            return false;
        }
    }

    private static string GetGeneratedRegexCodeBlock(KnownPattern regex)
    {
        string options = string.Empty;

        if (regex.Options != RegexOptions.None)
        {
            options = regex.Options.ToString();
            options = int.TryParse(options, out _)
                ? $"(RegexOptions){(int)regex.Options}"
                : string.Join(" | ", options.Split(", ").Select(opt => $"{nameof(RegexOptions)}.{opt}"));
            options = $", {options}";
        }

        return
            $"""
            ```c#
            [GeneratedRegex({SymbolDisplay.FormatLiteral(regex.Pattern, quote: true)}{options})]
            ```
            """;
    }

    private record KnownPattern(string Pattern, RegexOptions Options, int Count);

    private record EntryWithGeneratedSource(string Pattern, RegexOptions Options, int Count, string OutputSource);

    private sealed class RegexEntry
    {
        public required KnownPattern Regex { get; set; }
        public required string MainSource { get; set; }
        public required string PrSource { get; set; }
        public string? FullDiff { get; set; }
        public string? ShortDiff { get; set; }
        public (string Name, string Values)[]? SearchValuesOfChar { get; set; }
        public (string[] Values, StringComparison ComparisonType)[]? SearchValuesOfString { get; set; }
    }
}
