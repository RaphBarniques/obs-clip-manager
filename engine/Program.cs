using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:17394");
builder.Services.AddSingleton<ClipLibrary>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ClipLibrary>());
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/state", (ClipLibrary lib) => lib.State());
app.MapPost("/api/clips/{id}/toggle", async (string id, ClipLibrary lib) => await lib.Toggle(id));
app.MapPost("/api/clips/{id}/trim", async (string id, TrimRequest trim, ClipLibrary lib) => await lib.Trim(id, trim));
app.MapPost("/api/export", async (ExportRequest req, ClipLibrary lib) => await lib.Export(req));
app.MapGet("/api/export/status", (ClipLibrary lib) => lib.ExportStatus());
app.MapPost("/api/export/mute", async (MuteRequest req, ClipLibrary lib) => await lib.SetMute(req.Muted));
app.MapPost("/api/rescan", async (ClipLibrary lib) => { await lib.Scan(); return Results.Ok(); });
app.MapGet("/api/settings", (ClipLibrary lib) => lib.GetSettings());
app.MapPost("/api/settings", async (DockSettings value, ClipLibrary lib) => await lib.SetSettings(value));
app.MapGet("/api/encoders/test", async (string? encoder, ClipLibrary lib) => await lib.TestEncoders(encoder));
app.MapGet("/media/{id}", (string id, ClipLibrary lib) => lib.Media(id));
app.MapGet("/thumb/{id}", (string id, ClipLibrary lib) => lib.Thumb(id));
app.Run();

record TrimRequest(double In, double Out);
record ExportRequest(string Transition = "", double TransitionDuration = .45);
record MuteRequest(bool Muted);
record DockSettings(string Transition, List<string> WatchFolders, string OutputPath = "", string VideoEncoder = "auto", bool MuteExport = false, bool LowImpact = false, string PerformanceMode = "");
record ClipItem(string Id, string Name, string Path, double Duration, double In, double Out, bool Selected, bool Modified, DateTime CreatedUtc, string Thumb, int Number = 0);
record VideoEncoder(string Id, string Label, string PixelFormat, string[] Arguments);
record EncoderTest(string Id, string Label, bool Available, string Reason = "", double FramesPerSecond = 0);
record VideoShape(int Width, int Height, double FramesPerSecond);

sealed class ClipLibrary : BackgroundService
{
    readonly string root = FindDataRoot();
    readonly ConcurrentDictionary<string, ClipItem> clips = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly SemaphoreSlim encoderTestGate = new(1, 1);
    readonly object progressGate = new();
    double exportProgress;
    string exportPhase = "Prêt";
    bool exporting;
    readonly JsonSerializerOptions json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    readonly List<FileSystemWatcher> watchers = [];
    readonly HashSet<string> lastExported = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, VideoShape> videoShapes = new(StringComparer.OrdinalIgnoreCase);
    VideoEncoder? cachedAutoEncoder;
    IReadOnlyList<EncoderTest> cachedAutoTests = [];
    DateTime cachedAutoTestedUtc;
    string ClipDir => Path.Combine(root, "clips");
    string OutputDir => Path.Combine(root, "output");
    string ThumbDir => Path.Combine(ClipDir, "thumbnails-clip-manager");
    string DbPath => Path.Combine(ClipDir, "clips-clip-manager.json");
    string ConfigPath => Path.Combine(root, "clip-manager-settings.json");
    string LastExportPath => Path.Combine(root, "clip-manager-last-export.json");
    string Ffmpeg => FindFfmpeg();
    DockSettings config = new("fade", [], "", "auto", false, false);
    string OutputFile => string.IsNullOrWhiteSpace(config.OutputPath) ? Path.Combine(OutputDir, "output.mkv") : Path.GetFullPath(config.OutputPath);

    static string FindDataRoot()
    {
        var configured = Environment.GetEnvironmentVariable("CLIP_MANAGER_DATA")
            ?? Environment.GetEnvironmentVariable("OBS_CLIP_MANAGER_DATA");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);

        var pluginConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio", "plugin_config");
        var current = Path.Combine(pluginConfig, "clip-manager");
        var legacy = Path.Combine(pluginConfig, "obs-clip-manager");
        if (Directory.Exists(legacy)) CopyMissing(legacy, current);
        return current;
    }

    static void CopyMissing(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            if (!File.Exists(target)) File.Copy(file, target);
        }
    }
    static string FindFfmpeg()
    {
        var packaged = Path.Combine(AppContext.BaseDirectory, "bin", "ffmpeg.exe");
        if (File.Exists(packaged)) return packaged;
        var candidates = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory }
            .SelectMany(start => { var values = new List<string>(); for (var d = new DirectoryInfo(start); d != null; d = d.Parent) values.Add(d.FullName); return values; });
        return candidates.Select(x => Path.Combine(x, "bin", "ffmpeg.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("FFmpeg est introuvable dans le paquet Clip Manager.");
    }

    public ClipLibrary()
    {
        Directory.CreateDirectory(ClipDir); Directory.CreateDirectory(OutputDir); Directory.CreateDirectory(ThumbDir);
        MigrateFile(Path.Combine(root, "clipmaster-obs-settings.json"), ConfigPath);
        MigrateFile(Path.Combine(root, "clipmaster-last-export.json"), LastExportPath);
        MigrateFile(Path.Combine(ClipDir, "clips-obs.json"), DbPath);
        config = LoadSettings();
        if (File.Exists(LastExportPath)) foreach (var id in JsonSerializer.Deserialize<List<string>>(File.ReadAllText(LastExportPath), json) ?? []) lastExported.Add(id);
        if (File.Exists(DbPath))
        {
            var loaded = JsonSerializer.Deserialize<List<ClipItem>>(File.ReadAllText(DbPath), json) ?? [];
            foreach (var item in loaded) clips[item.Id] = item;
            var changed = false;
            var nextNumber = clips.Values.Select(item => item.Number).DefaultIfEmpty(0).Max() + 1;
            foreach (var item in clips.Values.Where(x => x.Number <= 0).OrderBy(x => x.CreatedUtc).ToList()) { clips[item.Id] = item with { Number = nextNumber++ }; changed = true; }
            if (changed) File.WriteAllText(DbPath, JsonSerializer.Serialize(clips.Values, json));
        }
    }

    static void MigrateFile(string legacy, string current)
    {
        if (!File.Exists(current) && File.Exists(legacy)) File.Copy(legacy, current);
    }

    public object State()
    {
        var list = clips.Values.Where(IsAvailable).OrderByDescending(x => x.CreatedUtc).ToArray();
        var items = list.Select(x => new { x.Id, x.Name, x.Path, x.Duration, x.In, x.Out, x.Selected, x.Modified, x.CreatedUtc, x.Thumb, x.Number, Exported = lastExported.Contains(x.Id) });
        return new { clips = items, selectedDuration = list.Where(x => x.Selected).Sum(x => x.Out - x.In), selectedCount = list.Count(x => x.Selected), output = OutputFile, muteExport = config.MuteExport };
    }
    public object ExportStatus() { lock (progressGate) return new { progress = exportProgress, phase = exportPhase, exporting }; }
    void SetProgress(double value, string phase, bool? active = null) { lock (progressGate) { exportProgress = Math.Clamp(value, 0, 100); exportPhase = phase; if (active.HasValue) exporting = active.Value; } }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Scan();
        ConfigureWatchers();
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
    DockSettings LoadSettings()
    {
        if (File.Exists(ConfigPath)) return JsonSerializer.Deserialize<DockSettings>(File.ReadAllText(ConfigPath), json) ?? new("fade", [], "", "auto");
        var folders = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) }; var legacy = Path.Combine(root, "settings.json");
        if (File.Exists(legacy)) { using var doc = JsonDocument.Parse(File.ReadAllText(legacy)); if (doc.RootElement.TryGetProperty("ReplayWatcherPaths", out var paths)) foreach (var item in paths.EnumerateArray()) if (item.TryGetProperty("Path", out var value) && value.GetString() is { } p) folders.Add(p); }
        return new("fade", folders, Path.Combine(OutputDir, "output.mkv"), "auto");
    }
    void ConfigureWatchers()
    {
        foreach (var old in watchers) old.Dispose(); watchers.Clear();
        foreach (var folder in LibraryFolders())
        {
            var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = false, EnableRaisingEvents = true };
            watcher.Created += (_, e) => _ = AddWhenReady(e.FullPath);
            watcher.Renamed += (_, e) => _ = AddWhenReady(e.FullPath);
            watchers.Add(watcher);
        }
    }
    public DockSettings GetSettings() => config;
    public async Task<IResult> SetMute(bool muted)
    {
        config = config with { MuteExport = muted };
        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(config, json));
        return Results.Ok(new { muteExport = config.MuteExport });
    }
    public async Task<IResult> SetSettings(DockSettings value)
    {
        var output = string.IsNullOrWhiteSpace(value.OutputPath) ? Path.Combine(OutputDir, "output.mkv") : Path.GetFullPath(value.OutputPath);
        var performanceMode = SafePerformanceMode(value.PerformanceMode, value.LowImpact);
        config = new(SafeTransition(value.Transition), value.WatchFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), output, SafeEncoder(value.VideoEncoder), value.MuteExport, false, performanceMode);
        cachedAutoEncoder = null; cachedAutoTests = []; cachedAutoTestedUtc = default;
        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(config, json)); ConfigureWatchers(); return Results.Ok(config);
    }

    static bool IsReplayVideo(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        const string prefix = "Replay";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            (name.Length == prefix.Length || name[prefix.Length] is ' ' or '_' or '-') &&
            Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".mp4" or ".mov" or ".avi" or ".webm" or ".ts" or ".m4v";
    }

    bool IsAvailable(ClipItem clip) => IsReplayVideo(clip.Path) && IsInLibraryFolder(clip.Path) && File.Exists(clip.Path);
    bool IsInLibraryFolder(string path) => config.WatchFolders.Append(ClipDir)
        .Contains(Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase);

    IEnumerable<string> LibraryFolders() => config.WatchFolders.Append(ClipDir)
        .Where(Directory.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase);

    // Call under gate so watcher arrivals and manual refresh cannot relink the same entry twice.
    bool TryRelink(string filename)
    {
        var known = clips.Values.Where(clip => string.Equals(Path.GetFileName(clip.Path), filename,
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (known.Length != 1 || IsAvailable(known[0])) return false;

        var matches = LibraryFolders().Select(folder => Path.Combine(folder, filename))
            .Where(path => IsReplayVideo(path) && File.Exists(path)).Take(2).ToArray();
        if (matches.Length != 1) return false;

        var clip = known[0];
        clips[clip.Id] = clip with { Path = matches[0] };
        videoShapes.TryRemove(clip.Path, out _);
        videoShapes.TryRemove(matches[0], out _);
        return true;
    }

    public async Task Scan()
    {
        await gate.WaitAsync();
        try
        {
            bool relinked = false;
            var knownNames = clips.Values.Where(clip => IsReplayVideo(clip.Path) && !IsAvailable(clip))
                .Select(clip => Path.GetFileName(clip.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var name in knownNames) relinked |= TryRelink(name);
            var missingSelection = clips.Values.Where(clip => clip.Selected && !IsAvailable(clip)).ToArray();
            foreach (var clip in missingSelection) clips[clip.Id] = clip with { Selected = false };
            if (relinked || missingSelection.Length > 0) await Save();
        }
        finally { gate.Release(); }

        // Watched folders may be general-purpose video directories. Discover
        // their arrivals through watcher events, without importing the backlog.
        foreach (var path in Directory.EnumerateFiles(ClipDir, "*", new EnumerationOptions { IgnoreInaccessible = true }))
            await Add(path);
    }
    async Task AddWhenReady(string path)
    {
        if (!IsReplayVideo(path)) return;
        for (var i = 0; i < 30; i++) { try { using var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); break; } catch { await Task.Delay(1000); } }
        await Add(path);
    }
    async Task Add(string path)
    {
        path = Path.GetFullPath(path);
        var output = OutputFile;
        if (!IsReplayVideo(path) || string.Equals(path, output, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, TemporaryOutput(output), StringComparison.OrdinalIgnoreCase)) return;
        await gate.WaitAsync();
        try
        {
            if (!IsInLibraryFolder(path) || !File.Exists(path)) return;
            if (TryRelink(Path.GetFileName(path))) await Save();
            if (clips.Values.Any(clip => string.Equals(clip.Path, path, StringComparison.OrdinalIgnoreCase))) return;
            var size = FileSize(path);
            if (size is null || clips.Values.Any(clip => IsReplayVideo(clip.Path) && FileSize(clip.Path) == size)) return;
            var duration = await Probe(path); if (duration <= 0) return;
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path))).ToLowerInvariant()[..16];
            var thumb = Path.Combine(ThumbDir, id + ".jpg");
            await Run(Ffmpeg, ["-y", "-ss", Math.Min(duration / 2, 5).ToString(CultureInfo.InvariantCulture), "-i", path, "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "3", thumb]);
            var number = clips.IsEmpty ? 1 : clips.Values.Max(x => x.Number) + 1;
            clips[id] = new(id, Path.GetFileName(path), path, duration, 0, duration, false, false, File.GetCreationTimeUtc(path), thumb, number);
            await Save();
        }
        finally { gate.Release(); }
    }
    static long? FileSize(string path)
    {
        var file = new FileInfo(path);
        try { return file.Length; }
        catch (IOException) when (!file.Exists) { return null; }
    }
    async Task<double> Probe(string path)
    {
        var output = await Run(Ffmpeg, ["-i", path], true);
        var m = System.Text.RegularExpressions.Regex.Match(output, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        return m.Success ? int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
    }
    async Task<VideoShape?> ProbeShape(string path)
    {
        if (videoShapes.TryGetValue(path, out var cached)) return cached;
        var output = await Run(Ffmpeg, ["-i", path], true);
        var match = System.Text.RegularExpressions.Regex.Match(output,
            @"Video:[^\r\n]*?\b(\d{2,5})x(\d{2,5})\b[^\r\n]*?\b(\d+(?:\.\d+)?)\s+fps\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var shape = new VideoShape(
            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
        videoShapes[path] = shape;
        return shape;
    }
    public async Task<IResult> Toggle(string id)
    {
        await gate.WaitAsync();
        try
        {
            if (!clips.TryGetValue(id, out var clip) || !IsAvailable(clip)) return Results.NotFound();
            clips[id] = clip with { Selected = !clip.Selected };
            await Save();
            return Results.Ok(State());
        }
        finally { gate.Release(); }
    }
    public async Task<IResult> Trim(string id, TrimRequest t)
    {
        await gate.WaitAsync();
        try
        {
            if (!clips.TryGetValue(id, out var clip) || !IsAvailable(clip)) return Results.NotFound();
            var start = Math.Clamp(t.In, 0, Math.Max(0, clip.Duration - .05));
            var end = Math.Clamp(t.Out, Math.Min(start + .05, clip.Duration), clip.Duration);
            clips[id] = clip with { In = start, Out = end, Modified = start > .01 || end < clip.Duration - .01 };
            await Save();
            return Results.Ok(State());
        }
        finally { gate.Release(); }
    }
    public IResult Media(string id) => clips.TryGetValue(id, out var c) ? Results.File(c.Path, enableRangeProcessing: true) : Results.NotFound();
    public IResult Thumb(string id) => clips.TryGetValue(id, out var c) && File.Exists(c.Thumb) ? Results.File(c.Thumb, "image/jpeg") : Results.NotFound();
    public async Task<IResult> Export(ExportRequest req)
    {
        await gate.WaitAsync();
        var selected = clips.Values.Where(clip => clip.Selected && IsAvailable(clip)).OrderBy(clip => clip.CreatedUtc).ToList();
        if (selected.Count == 0)
        {
            gate.Release();
            return Results.BadRequest("Aucun clip sélectionné.");
        }
        SetProgress(0, "Préparation…", true);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var outputFile = OutputFile;
            var destinationDirectory = Path.GetDirectoryName(outputFile)!;
            Directory.CreateDirectory(destinationDirectory);
            var finalTmp = TemporaryOutput(outputFile);
            var transition = string.IsNullOrWhiteSpace(req.Transition) ? config.Transition : SafeTransition(req.Transition);
            double overlap = selected.Count > 1 && transition != "none" ? Math.Clamp(req.TransitionDuration, .1, 2) : 0;
            bool copied = await TryCopyReplays(selected, transition, finalTmp, config.MuteExport);
            bool hybrid = !copied && await TrySmartRender(selected, transition, overlap, finalTmp, config.MuteExport);
            if (!copied && !hybrid)
                await EncodeExport(selected, req, transition, finalTmp);

            File.Move(finalTmp, outputFile, true);
            lastExported.Clear(); foreach (var clip in selected) lastExported.Add(clip.Id);
            await File.WriteAllTextAsync(LastExportPath, JsonSerializer.Serialize(lastExported, json));
            foreach (var clip in selected) clips[clip.Id] = clip with { Selected = false };
            await Save();
            stopwatch.Stop();
            string method = hybrid ? " · Hybrid" : copied ? " · Stream copy" : HybridRequested ? " · Full encode" : "";
            SetProgress(100, $"Terminé · {FormatElapsed(stopwatch.Elapsed)}{method}", false);
            return Results.Ok(new { path = outputFile, strategy = copied ? "copy" : hybrid ? "hybrid" : "encode" });
        }
        catch (Exception ex) { SetProgress(exportProgress, "Erreur", false); return Results.Problem(ex.Message); }
        finally { gate.Release(); }
    }

    static string TemporaryOutput(string path) => Path.Combine(Path.GetDirectoryName(path)!,
        $".{Path.GetFileNameWithoutExtension(path)}.new{Path.GetExtension(path)}");

    async Task<bool> TryCopyReplays(List<ClipItem> selected, string transition, string output, bool mute)
    {
        if (!HybridRequested ||
            transition != "none" || !Path.GetExtension(output).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
            selected.Any(clip => clip.In != 0 || clip.Out != clip.Duration ||
                !Path.GetExtension(clip.Path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                clip.Path.IndexOfAny(['\r', '\n']) >= 0))
            return false;

        var manifest = Path.GetTempFileName();
        try
        {
            string[]? signature = null;
            foreach (var clip in selected)
            {
                var probe = await Run(Ffmpeg, ["-hide_banner", "-i", clip.Path], true);
                var streams = System.Text.RegularExpressions.Regex.Matches(probe, @"(?m)^\s*Stream #0:\d+(?:\([^\r\n]*?\))?: ([^\r\n]+)")
                    .Select(match => match.Groups[1].Value.Trim()).ToArray();
                if (streams.Length != 2 || !streams[0].StartsWith("Video: h264 ") ||
                    !streams[1].StartsWith("Audio: aac ") || (signature is not null && !signature.SequenceEqual(streams)))
                    return false;
                signature = streams;
            }

            var paths = selected.Select(clip => clip.Path.Replace('\\', '/').Replace("'", "'\\''"));
            await File.WriteAllLinesAsync(manifest, paths.Select(path => $"file 'file:{path}'"));
            var args = new List<string> { "-y", "-xerror", "-f", "concat", "-safe", "0",
                "-protocol_whitelist", "file", "-i", manifest, "-map", "0:v:0" };
            if (!mute) args.AddRange(["-map", "0:a:0"]);
            args.AddRange(["-c", "copy", "-progress", "pipe:1", "-nostats", output]);
            await RunProgress(Ffmpeg, args, selected.Sum(clip => clip.Duration),
                fraction => SetProgress(2 + 96 * fraction, "Stream copy"));
            return true;
        }
        catch (InvalidOperationException)
        {
            SetProgress(0, "Préparation…");
            return false;
        }
        finally { File.Delete(manifest); }
    }

    async Task<bool> TrySmartRender(List<ClipItem> clips, string transition, double overlap, string output, bool mute)
    {
        if (!HybridRequested ||
            !Path.GetExtension(output).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
            (overlap == 0 && clips.All(c => c.In == 0 && c.Out == c.Duration)))
            return false;

        var directory = Directory.CreateTempSubdirectory("clip-manager-hybrid-");
        var stageTimes = new Dictionary<string, (int Calls, TimeSpan Total)>();
        try
        {
            var shapes = await Task.WhenAll(clips.Select(clip => ProbeShape(clip.Path)));
            var shape = shapes[0];
            if (shape is null || shapes.Any(candidate => candidate != shape) ||
                shape.Width % 2 != 0 || shape.Height % 2 != 0) return false;

            double fps = shape.FramesPerSecond;
            long Frame(double time) => (long)Math.Round(time * fps);
            string Time(long frame) => (frame / fps).ToString("0.#########", CultureInfo.InvariantCulture);
            long blend = Frame(overlap);
            var cuts = clips.Select(clip => (Start: Frame(clip.In), End: Frame(clip.Out))).ToArray();
            if (cuts.Any(cut => cut.End - cut.Start <= 2 * blend)) return false;

            var segments = new List<(string Path, long Frames, int[]? PresentationOrder)>();
            long copiedFrames = 0;
            SetProgress(2, "Hybrid export · analysing keyframes");
            for (int i = 0; i < clips.Count; i++)
            {
                string input = clips[i].Path;
                var probe = await TimedRun("Input format probes", ["-hide_banner", "-i", input], true);
                if (!System.Text.RegularExpressions.Regex.IsMatch(probe, @"Video: h264 \([^)]*\).*\byuv420p\b"))
                    return false;

                long start = cuts[i].Start + (i == 0 ? 0 : blend);
                long end = cuts[i].End - (i == clips.Count - 1 ? 0 : blend);
                var list = Path.Combine(directory.FullName, $"gop-{i}.csv");
                await TimedRun("GOP segmentation", ["-v", "error", "-xerror", "-i", input, "-map", "0:v:0",
                    "-c:v", "copy", "-f", "segment", "-segment_time", "0.001",
                    "-reset_timestamps", "1", "-segment_format_options", "video_track_timescale=90000", "-segment_list", list,
                    Path.Combine(directory.FullName, $"gop-{i}-%05d.mp4")]);
                var candidates = new List<(string Path, long Start, long End)>();
                foreach (string line in File.ReadLines(list))
                {
                    var fields = line.Split(',');
                    if (fields.Length != 3 || !double.TryParse(fields[1], CultureInfo.InvariantCulture, out double first) ||
                        !double.TryParse(fields[2], CultureInfo.InvariantCulture, out double last)) return false;
                    long from = Frame(first), to = Frame(last);
                    if (from < start || to <= from || to > end) continue;
                    candidates.Add((Path.Combine(directory.FullName, Path.GetFileName(fields[0])), from, to));
                }
                long cursor = start;
                foreach (var batch in candidates.Chunk(24))
                {
                    var checkArgs = new List<string> { "-v", "error", "-xerror" };
                    foreach (var gop in batch) checkArgs.AddRange(["-i", gop.Path]);
                    var checks = batch.Select(gop => Path.ChangeExtension(gop.Path, ".crc")).ToArray();
                    for (int j = 0; j < batch.Length; j++)
                        checkArgs.AddRange(["-map", $"{j}:v:0", "-c:v", "copy", "-f", "framecrc", checks[j]]);
                    await TimedRun("GOP packet checks", checkArgs);
                    for (int j = 0; j < batch.Length; j++)
                    {
                        var gop = batch[j];
                        long frames = gop.End - gop.Start;
                        var (timestamps, ticks) = ParseVideoTimeline(await File.ReadAllTextAsync(checks[j]));
                        if (gop.Start < cursor || ticks <= 0 || timestamps.LongLength != frames ||
                            timestamps.Order().Select((pts, index) => Math.Abs(pts / ticks - index / fps)).Any(error => error > .002))
                            continue;
                        if (gop.Start > cursor) await EncodePart(input, cursor, gop.Start - cursor);
                        int[] presentationOrder = Enumerable.Range(0, timestamps.Length)
                            .OrderBy(index => timestamps[index]).ToArray();
                        segments.Add((gop.Path, frames, presentationOrder));
                        copiedFrames += frames;
                        cursor = gop.End;
                    }
                }
                if (cursor < end) await EncodePart(input, cursor, end - cursor);
                if (blend > 0 && i < clips.Count - 1)
                {
                    string part = NextPart();
                    string frameRate = F(fps);
                    string graph = $"[0:v]fps={frameRate},format=yuv444p,settb=AVTB,setpts=PTS-STARTPTS[a];" +
                        $"[1:v]fps={frameRate},format=yuv444p,settb=AVTB,setpts=PTS-STARTPTS[b];" +
                        $"[a][b]xfade=transition={transition}:duration={Time(blend)}:offset=0,format=yuv420p[v]";
                    await TimedRun("Transition rendering", ["-v", "error", "-xerror", "-filter_complex_threads", "2",
                        "-ss", Time(end), "-i", input, "-ss", Time(cuts[i + 1].Start), "-i", clips[i + 1].Path,
                        "-filter_complex", graph, "-map", "[v]", "-frames:v", blend.ToString(CultureInfo.InvariantCulture),
                        "-an", "-c:v", "libx264", "-preset", "ultrafast", "-threads", "4", "-crf", "17",
                        "-video_track_timescale", "90000", part]);
                    segments.Add((part, blend, null));
                }
                SetProgress(5 + 75d * (i + 1) / clips.Count, "Hybrid export · rendering edits");
            }
            if (copiedFrames == 0)
            {
                Console.Error.WriteLine("Hybrid fallback: no compatible GOPs.");
                return false;
            }

            long totalFrames = cuts.Sum(cut => cut.End - cut.Start) - blend * (clips.Count - 1);
            var manifest = Path.Combine(directory.FullName, "video.ffconcat");
            await File.WriteAllLinesAsync(manifest, segments.SelectMany(segment => new[] {
                $"file '{Path.GetFileName(segment.Path)}'", $"duration {Time(segment.Frames)}" }));
            string frameTicks = $"({F(fps)}*TB)";
            string decodeClock = $"setts=dts=(N-16)/{frameTicks}";
            if (segments.Sum(segment => segment.Frames) != totalFrames || totalFrames > int.MaxValue)
                return false;
            // Copied GOPs retain their checked reordering. Rendered parts use
            // x264 ultrafast without B-frames, so decode and presentation order agree.
            var shifts = new long[(int)totalFrames];
            var decodeIndexByFrame = new int[(int)totalFrames];
            int packetStart = 0;
            foreach (var segment in segments)
            {
                int count = checked((int)segment.Frames);
                for (int rank = 0; rank < count; rank++)
                    decodeIndexByFrame[packetStart + rank] = packetStart + (segment.PresentationOrder?[rank] ?? rank);
                packetStart += count;
            }
            var args = new List<string> { "-y", "-v", "error", "-xerror", "-f", "concat", "-i", manifest };
            if (!mute)
            {
                var audioArgs = new List<string> { "-v", "error", "-xerror" };
                var audio = new StringBuilder();
                for (int i = 0; i < clips.Count; i++)
                {
                    string duration = Time(cuts[i].End - cuts[i].Start);
                    audioArgs.AddRange(["-ss", Time(cuts[i].Start), "-t", duration, "-i", clips[i].Path]);
                    audio.Append($"[{i}:a:0]aresample=48000,asetpts=PTS-STARTPTS,apad,atrim=duration={duration}[a{i}];");
                }
                if (blend == 0)
                {
                    audio.Append(string.Concat(Enumerable.Range(0, clips.Count).Select(i => $"[a{i}]")));
                    audio.Append($"concat=n={clips.Count}:v=0:a=1[audio]");
                }
                else
                {
                    for (int i = 1; i < clips.Count; i++)
                    {
                        string previous = i == 1 ? "a0" : $"mix{i - 1}";
                        string next = i == clips.Count - 1 ? "audio" : $"mix{i}";
                        audio.Append($"[{previous}][a{i}]acrossfade=d={Time(blend)}[{next}];");
                    }
                }
                string audioPath = Path.Combine(directory.FullName, "audio.mka");
                audioArgs.AddRange(["-filter_complex", audio.ToString().TrimEnd(';'), "-map", "[audio]",
                    "-c:a", "aac", "-ar", "48000", "-ac", "2", "-avoid_negative_ts", "disabled", audioPath]);
                await TimedRun("Audio encode", audioArgs);
                args.AddRange(["-i", audioPath, "-map", "1:a:0", "-c:a", "copy"]);
            }
            // The copied GOPs can have B-frames while the rendered edges do not.
            // Give the joined stream a continuous decode clock without moving presentation timestamps.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var corrections = new List<string>();
                for (int first = 0; first < shifts.Length;)
                {
                    int last = first + 1;
                    while (last < shifts.Length && shifts[last] == shifts[first]) last++;
                    if (shifts[first] != 0)
                        corrections.Add($"+({shifts[first]})*between(N\\,{first}\\,{last - 1})");
                    first = last;
                }
                if (corrections.Count > 128) return false;
                string correctedClock = $"{decodeClock}:pts=(round(PTS*{frameTicks}){string.Concat(corrections)})/{frameTicks}";
                await TimedRun("Mux", [..args, "-map", "0:v:0", "-c:v", "copy", "-bsf:v", correctedClock,
                    "-avoid_negative_ts", "disabled", output]);
                var decoded = await TimedRun("Full video verification", ["-hide_banner", "-nostats", "-xerror", "-threads", "2", "-i", output,
                    "-map", "0:v:0", "-vf", "showinfo=checksum=0", "-fps_mode", "passthrough", "-f", "null", "-"]);
                var decodedPts = System.Text.RegularExpressions.Regex.Matches(decoded, @"\bn:\s*\d+\s+pts:\s*-?\d+\s+pts_time:\s*(\S+)")
                    .Select(match => double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
                if (decodedPts.LongLength != totalFrames) return false;
                if (decodedPts.Select((pts, index) => Math.Abs(pts - index / fps)).All(error => error <= .002))
                {
                    SetProgress(98, $"Hybrid export · {100d * copiedFrames / totalFrames:0}% copied");
                    Console.WriteLine($"Hybrid export copied {copiedFrames}/{totalFrames} video frames.");
                    return true;
                }
                for (int i = 0; i < decodedPts.Length; i++)
                    shifts[decodeIndexByFrame[i]] += i - (long)Math.Round(decodedPts[i] * fps);
            }
            Console.Error.WriteLine("Hybrid fallback: the decoded timeline did not match the planned frame times.");
            return false;

            static (long[] Timestamps, double TicksPerSecond) ParseVideoTimeline(string packets)
            {
                var timeBase = System.Text.RegularExpressions.Regex.Match(packets, @"(?m)^#tb 0: (\d+)/(\d+)");
                if (!timeBase.Success) return ([], 0);
                double ticks = double.Parse(timeBase.Groups[2].Value, CultureInfo.InvariantCulture) /
                    double.Parse(timeBase.Groups[1].Value, CultureInfo.InvariantCulture);
                return (packets.Split('\n').Where(line => line.StartsWith("0,"))
                    .Select(line => long.Parse(line.Split(',')[2], CultureInfo.InvariantCulture)).ToArray(), ticks);
            }

            string NextPart() => Path.Combine(directory.FullName, $"edit-{segments.Count:D5}.mp4");

            async Task EncodePart(string path, long start, long frames)
            {
                string part = NextPart();
                await TimedRun("Trim edge rendering", ["-v", "error", "-xerror", "-ss", Time(start), "-i", path,
                    "-map", "0:v:0", "-an", "-vf", $"fps={F(fps)},format=yuv420p",
                    "-frames:v", frames.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264",
                    "-preset", "ultrafast", "-threads", "4", "-crf", "17", "-video_track_timescale", "90000", part]);
                segments.Add((part, frames, null));
            }
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"Hybrid export fallback: {error.Message}");
            SetProgress(0, "Préparation…");
            return false;
        }
        finally
        {
            var cleanup = Stopwatch.StartNew();
            directory.Delete(recursive: true);
            stageTimes["Temporary file cleanup"] = (1, cleanup.Elapsed);
            if (Environment.GetEnvironmentVariable("CLIP_MANAGER_PROFILE_HYBRID") == "1")
                foreach (var (stage, timing) in stageTimes)
                    Console.Error.WriteLine($"Hybrid profile | {stage} | {timing.Calls} calls | {timing.Total.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} s");
        }

        async Task<string> TimedRun(string stage, IEnumerable<string> args, bool allowFailure = false)
        {
            var timer = Stopwatch.StartNew();
            try { return await Run(Ffmpeg, args, allowFailure); }
            finally
            {
                var previous = stageTimes.GetValueOrDefault(stage);
                stageTimes[stage] = (previous.Calls + 1, previous.Total + timer.Elapsed);
            }
        }
    }

    async Task EncodeExport(List<ClipItem> selected, ExportRequest req, string transition, string finalTmp)
    {
            var encoder = await ResolveEncoder();
            SetProgress(1, $"Encodeur : {encoder.Label}", true);
            var shapes = await Task.WhenAll(selected.Select(x => ProbeShape(x.Path)));
            var targetShape = shapes.FirstOrDefault(x => x is not null) ?? new VideoShape(1920, 1080, 60);
            var performanceMode = SafePerformanceMode(config.PerformanceMode, config.LowImpact);
            var args = new List<string> { "-y" };
            foreach (var clip in selected)
            {
                if (performanceMode == "balanced") args.AddRange(["-readrate", "4"]);
                else if (performanceMode == "low") args.AddRange(["-readrate", "2"]);
                args.AddRange(["-ss", F(clip.In), "-t", F(clip.Out - clip.In), "-i", clip.Path]);
            }
            var filter = new StringBuilder();
            for (var i = 0; i < selected.Count; i++)
            {
                var duration = selected[i].Out - selected[i].In;
                var shape = shapes[i];
                var normalize = shape is null || shape.Width != targetShape.Width || shape.Height != targetShape.Height || Math.Abs(shape.FramesPerSecond - targetShape.FramesPerSecond) > .01;
                filter.Append($"[{i}:v]");
                if (normalize) filter.Append($"scale={targetShape.Width}:{targetShape.Height}:force_original_aspect_ratio=decrease,pad={targetShape.Width}:{targetShape.Height}:(ow-iw)/2:(oh-ih)/2,fps={F(targetShape.FramesPerSecond)},");
                filter.Append($"setsar=1,settb=AVTB,setpts=PTS-STARTPTS,format={encoder.PixelFormat}[clipv{i}];");
                if (!config.MuteExport) filter.Append($"[{i}:a]aresample=48000,atrim=duration={F(duration)},asetpts=PTS-STARTPTS[clipa{i}];");
            }
            var expected = selected.Sum(x => x.Out - x.In);
            string videoOut;
            string audioOut = "";
            if (selected.Count == 1)
            {
                videoOut = "clipv0";
                if (!config.MuteExport) audioOut = "clipa0";
            }
            else
            {
                var d = Math.Clamp(req.TransitionDuration, .1, 2);
                if (transition == "none")
                {
                    filter.Append(string.Join("", Enumerable.Range(0, selected.Count).Select(i => $"[clipv{i}]")) + $"concat=n={selected.Count}:v=1:a=0[vconcat];");
                    videoOut = "vconcat";
                    if (!config.MuteExport)
                    {
                        filter.Append(string.Join("", Enumerable.Range(0, selected.Count).Select(i => $"[clipa{i}]")) + $"concat=n={selected.Count}:v=0:a=1[aconcat];");
                        audioOut = "aconcat";
                    }
                }
                else
                {
                    var offset = selected[0].Out - selected[0].In - d;
                    for (var i = 1; i < selected.Count; i++)
                    {
                        var input = i == 1 ? "[clipv0]" : $"[v{i - 1}]";
                        filter.Append($"{input}[clipv{i}]xfade=transition={transition}:duration={F(d)}:offset={F(offset)}[v{i}];");
                        if (!config.MuteExport)
                        {
                            var audioInput = i == 1 ? "[clipa0]" : $"[a{i - 1}]";
                            filter.Append($"{audioInput}[clipa{i}]acrossfade=d={F(d)}:c1=tri:c2=tri[a{i}];");
                        }
                        offset += selected[i].Out - selected[i].In - d;
                    }
                    videoOut = $"v{selected.Count - 1}";
                    if (!config.MuteExport) audioOut = $"a{selected.Count - 1}";
                    expected -= (selected.Count - 1) * d;
                }
            }
            if (performanceMode == "balanced") args.AddRange(["-filter_complex_threads", "4"]);
            else if (performanceMode == "low") args.AddRange(["-filter_complex_threads", "2"]);
            args.AddRange(["-filter_complex", filter.ToString().TrimEnd(';'), "-map", $"[{videoOut}]"]);
            if (!config.MuteExport) args.AddRange(["-map", $"[{audioOut}]"]);
            AddEncoderArguments(args, encoder);
            if (config.MuteExport) args.Add("-an");
            else args.AddRange(["-c:a", "aac", "-ar", "48000", "-ac", "2"]);
            args.AddRange(["-progress", "pipe:1", "-nostats", finalTmp]);
            var impactLabel = performanceMode switch { "balanced" => " · équilibré", "low" => " · faible impact", _ => " · performance" };
            await RunProgress(Ffmpeg, args, expected, fraction => SetProgress(2 + 96 * fraction, $"Export en une passe · {encoder.Label}{impactLabel}"));
    }
    static string SafeTransition(string x) => new[] { "none", "fade", "fadeblack", "fadewhite", "wipeleft", "slideright", "circleopen", "dissolve" }.Contains(x) ? x : "fade";
    static string SafeEncoder(string? x) => new[] { "auto", "software", "qsv", "nvenc", "amf", "mf" }.Contains(x) ? x! : "auto";
    bool HybridRequested => config.PerformanceMode == "hybrid" ||
        Environment.GetEnvironmentVariable("CLIP_MANAGER_EXPERIMENTAL_COPY") == "1";
    static string SafePerformanceMode(string? value, bool legacyLowImpact = false) => new[] { "performance", "balanced", "low", "hybrid" }.Contains(value) ? value! : legacyLowImpact ? "low" : "performance";
    static readonly VideoEncoder SoftwareEncoder = new("software", "Software (x264 ultrafast)", "yuv420p", ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "17"]);
    static readonly VideoEncoder[] HardwareEncoders =
    [
        new("qsv", "Intel Quick Sync", "nv12", ["-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "19"]),
        new("nvenc", "NVIDIA NVENC", "nv12", ["-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ll", "-multipass", "disabled", "-rc", "vbr", "-cq", "19", "-b:v", "0"]),
        new("amf", "AMD AMF", "nv12", ["-c:v", "h264_amf", "-quality", "speed", "-rc", "cqp", "-qp_i", "18", "-qp_p", "20", "-qp_b", "22"]),
        new("mf", "Windows Hardware", "nv12", ["-c:v", "h264_mf", "-hw_encoding", "1", "-rate_control", "quality", "-quality", "80", "-scenario", "archive"])
    ];
    async Task<VideoEncoder> ResolveEncoder()
    {
        var requested = SafeEncoder(config.VideoEncoder);
        if (requested == "software") return SoftwareEncoder;
        if (requested == "auto") return (await BenchmarkAuto(false)).Encoder;
        foreach (var candidate in HardwareEncoders.Where(x => x.Id == requested)) if ((await TestEncoder(candidate)).Available) return candidate;
        return SoftwareEncoder;
    }
    async Task<(VideoEncoder Encoder, IReadOnlyList<EncoderTest> Tests)> BenchmarkAuto(bool force)
    {
        if (!force && cachedAutoEncoder is not null && DateTime.UtcNow - cachedAutoTestedUtc < TimeSpan.FromMinutes(10)) return (cachedAutoEncoder, cachedAutoTests);
        var encoders = HardwareEncoders.Append(SoftwareEncoder).ToArray();
        var tests = new List<EncoderTest>();
        foreach (var encoder in encoders) tests.Add(await TestEncoder(encoder));
        var chosenTest = tests.Where(x => x.Available).OrderByDescending(x => x.FramesPerSecond).First();
        cachedAutoEncoder = encoders.First(x => x.Id == chosenTest.Id); cachedAutoTests = tests; cachedAutoTestedUtc = DateTime.UtcNow;
        return (cachedAutoEncoder, cachedAutoTests);
    }
    public async Task<object> TestEncoders(string? requestedValue)
    {
        var requested = SafeEncoder(requestedValue);
        await encoderTestGate.WaitAsync();
        try
        {
            if (requested == "auto")
            {
                var benchmark = await BenchmarkAuto(true);
                return new { requested, chosen = benchmark.Encoder.Id, chosenLabel = benchmark.Encoder.Label, fallback = false, tests = benchmark.Tests };
            }
            if (requested == "software")
            {
                var test = await TestEncoder(SoftwareEncoder);
                return new { requested, chosen = SoftwareEncoder.Id, chosenLabel = SoftwareEncoder.Label, fallback = false, tests = new[] { test } };
            }
            var tests = new List<EncoderTest>();
            var candidates = HardwareEncoders.Where(x => x.Id == requested);
            foreach (var candidate in candidates)
            {
                var result = await TestEncoder(candidate); tests.Add(result);
                if (result.Available) return new { requested, chosen = candidate.Id, chosenLabel = candidate.Label, fallback = false, tests };
            }
            tests.Add(new(SoftwareEncoder.Id, SoftwareEncoder.Label, true, "Hardware unavailable; software fallback will be used."));
            return new { requested, chosen = SoftwareEncoder.Id, chosenLabel = SoftwareEncoder.Label, fallback = true, tests };
        }
        finally { encoderTestGate.Release(); }
    }
    async Task<EncoderTest> TestEncoder(VideoEncoder encoder)
    {
        const int frames = 60;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=60:d=1", "-frames:v", frames.ToString(CultureInfo.InvariantCulture), "-vf", $"format={encoder.PixelFormat}" };
        var performanceMode = SafePerformanceMode(config.PerformanceMode, config.LowImpact);
        if (performanceMode == "balanced") args.AddRange(["-filter_threads", "4"]);
        else if (performanceMode == "low") args.AddRange(["-filter_threads", "2"]);
        AddEncoderArguments(args, encoder); args.AddRange(["-an", "-f", "null", "-"]);
        var stopwatch = Stopwatch.StartNew();
        var p = StartProcess(Ffmpeg, args); var stderrTask = p.StandardError.ReadToEndAsync(); var stdoutTask = p.StandardOutput.ReadToEndAsync(); await p.WaitForExitAsync(); stopwatch.Stop(); var stderr = await stderrTask; await stdoutTask;
        var fps = frames / Math.Max(.001, stopwatch.Elapsed.TotalSeconds);
        return p.ExitCode == 0 ? new(encoder.Id, encoder.Label, true, "", Math.Round(fps, 1)) : new(encoder.Id, encoder.Label, false, EncoderFailure(stderr));
    }
    void AddEncoderArguments(List<string> args, VideoEncoder encoder)
    {
        args.AddRange(encoder.Arguments);
        if (encoder.Id != "software") return;
        var performanceMode = SafePerformanceMode(config.PerformanceMode, config.LowImpact);
        if (performanceMode == "balanced") args.AddRange(["-threads", "6"]);
        else if (performanceMode == "low") args.AddRange(["-threads", "4"]);
    }
    static string EncoderFailure(string stderr)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var preferred = lines.FirstOrDefault(x => x.Contains("minimum required", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault(x => x.Contains("Driver does not support", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault(x => x.Contains("failed to open", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault(x => x.Contains("not supported", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault(x => x.Contains("Error creating", StringComparison.OrdinalIgnoreCase))
            ?? lines.LastOrDefault()
            ?? "Encoder could not be started.";
        return preferred.Length > 300 ? preferred[..300] : preferred;
    }
    static string FormatElapsed(TimeSpan elapsed) => elapsed.ToString(elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss\.f", CultureInfo.InvariantCulture);
    static string F(double x) => x.ToString("0.###", CultureInfo.InvariantCulture);
    async Task Save() => await File.WriteAllTextAsync(DbPath, JsonSerializer.Serialize(clips.Values, json));
    static Process StartProcess(string exe, IEnumerable<string> args)
    {
        var p = new Process { StartInfo = new(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var a in args) p.StartInfo.ArgumentList.Add(a);
        p.Start();
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        return p;
    }

    static void ReportProcessCpu(Process process)
    {
        if (Environment.GetEnvironmentVariable("CLIP_MANAGER_PROFILE_LOAD") != "1") return;
        try
        {
            double seconds = process.TotalProcessorTime.TotalSeconds;
            Console.Error.WriteLine($"FFmpeg CPU | {process.Id} | {seconds.ToString("F6", CultureInfo.InvariantCulture)}");
        }
        catch (InvalidOperationException)
        {
            Console.Error.WriteLine($"FFmpeg CPU unavailable | {process.Id}");
        }
    }
    static async Task<string> Run(string exe, IEnumerable<string> args, bool allowFailure = false)
    {
        using var p = StartProcess(exe, args);
        var stderrTask = p.StandardError.ReadToEndAsync();
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        ReportProcessCpu(p);
        var stderr = await stderrTask;
        var stdout = await stdoutTask;
        if (p.ExitCode != 0 && !allowFailure) throw new InvalidOperationException(stderr.Length > 1800 ? stderr[^1800..] : stderr);
        return stdout + stderr;
    }
    static async Task RunProgress(string exe, IEnumerable<string> args, double expectedSeconds, Action<double> update)
    {
        var p = StartProcess(exe, args); var stderrTask = p.StandardError.ReadToEndAsync();
        while (await p.StandardOutput.ReadLineAsync() is { } line)
            if (line.StartsWith("out_time_ms=") && long.TryParse(line[12..], out var microseconds)) update(Math.Clamp(microseconds / 1_000_000d / Math.Max(.01, expectedSeconds), 0, 1));
        await p.WaitForExitAsync(); ReportProcessCpu(p); var stderr = await stderrTask; if (p.ExitCode != 0) throw new InvalidOperationException(stderr.Length > 1800 ? stderr[^1800..] : stderr); update(1);
    }
}
