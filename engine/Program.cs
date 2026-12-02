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
            foreach (var group in loaded.Where(x => File.Exists(x.Path)).GroupBy(x => new FileInfo(x.Path).Length))
            {
                var preferred = group.OrderBy(x => x.Path.StartsWith(ClipDir, StringComparison.OrdinalIgnoreCase) ? 1 : 0).First();
                var edited = group.FirstOrDefault(x => x.Modified) ?? preferred;
                clips[preferred.Id] = preferred with { In = edited.In, Out = edited.Out, Modified = edited.Modified, Selected = group.Any(x => x.Selected) };
            }
            var changed = loaded.Count != clips.Count;
            var nextNumber = Math.Max(1, clips.Values.Max(x => x.Number) + 1);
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
        var list = clips.Values.OrderByDescending(x => x.CreatedUtc).ToArray();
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
        var folders = new HashSet<string>(config.WatchFolders.Where(Directory.Exists).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase) { ClipDir };
        foreach (var folder in folders)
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

    static bool IsVideo(string p) => new[] { ".mkv", ".mp4", ".mov", ".avi", ".webm", ".ts", ".m4v" }.Contains(Path.GetExtension(p).ToLowerInvariant());
    public async Task Scan()
    {
        foreach (var path in Directory.EnumerateFiles(ClipDir).Where(IsVideo)) await Add(path);
    }
    async Task AddWhenReady(string path)
    {
        if (!IsVideo(path)) return;
        for (var i = 0; i < 30; i++) { try { using var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); break; } catch { await Task.Delay(1000); } }
        await Add(path);
    }
    async Task Add(string path)
    {
        path = Path.GetFullPath(path);
        if (clips.Values.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        var size = new FileInfo(path).Length;
        if (clips.Values.Any(x => File.Exists(x.Path) && new FileInfo(x.Path).Length == size)) return;
        await gate.WaitAsync();
        try
        {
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
        if (!clips.TryGetValue(id, out var c)) return Results.NotFound();
        clips[id] = c with { Selected = !c.Selected }; await Save(); return Results.Ok(State());
    }
    public async Task<IResult> Trim(string id, TrimRequest t)
    {
        if (!clips.TryGetValue(id, out var c)) return Results.NotFound();
        var start = Math.Clamp(t.In, 0, c.Duration); var end = Math.Clamp(t.Out, start + .05, c.Duration);
        clips[id] = c with { In = start, Out = end, Modified = start > .01 || end < c.Duration - .01 }; await Save(); return Results.Ok(State());
    }
    public IResult Media(string id) => clips.TryGetValue(id, out var c) ? Results.File(c.Path, enableRangeProcessing: true) : Results.NotFound();
    public IResult Thumb(string id) => clips.TryGetValue(id, out var c) && File.Exists(c.Thumb) ? Results.File(c.Thumb, "image/jpeg") : Results.NotFound();
    public async Task<IResult> Export(ExportRequest req)
    {
        var selected = clips.Values.Where(x => x.Selected).OrderBy(x => x.CreatedUtc).ToList();
        if (selected.Count == 0) return Results.BadRequest("Aucun clip sélectionné.");
        await gate.WaitAsync();
        SetProgress(0, "Préparation…", true);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var encoder = await ResolveEncoder();
            SetProgress(1, $"Encodeur : {encoder.Label}", true);
            var shapes = await Task.WhenAll(selected.Select(x => ProbeShape(x.Path)));
            var targetShape = shapes.FirstOrDefault(x => x is not null) ?? new VideoShape(1920, 1080, 60);
            var destinationDir = Path.GetDirectoryName(OutputFile)!; Directory.CreateDirectory(destinationDir);
            var finalTmp = Path.Combine(destinationDir, $".{Path.GetFileNameWithoutExtension(OutputFile)}.new{Path.GetExtension(OutputFile)}");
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
                var transition = string.IsNullOrWhiteSpace(req.Transition) ? config.Transition : SafeTransition(req.Transition);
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
            File.Move(finalTmp, OutputFile, true);
            lastExported.Clear(); foreach (var clip in selected) lastExported.Add(clip.Id);
            await File.WriteAllTextAsync(LastExportPath, JsonSerializer.Serialize(lastExported, json));
            foreach (var clip in selected) clips[clip.Id] = clip with { Selected = false };
            await Save();
            stopwatch.Stop();
            SetProgress(100, $"Terminé · {FormatElapsed(stopwatch.Elapsed)}", false);
            return Results.Ok(new { path = OutputFile });
        }
        catch (Exception ex) { SetProgress(exportProgress, "Erreur", false); return Results.Problem(ex.Message); }
        finally { gate.Release(); }
    }
    static string SafeTransition(string x) => new[] { "none", "fade", "fadeblack", "fadewhite", "wipeleft", "slideright", "circleopen", "dissolve" }.Contains(x) ? x : "fade";
    static string SafeEncoder(string? x) => new[] { "auto", "software", "qsv", "nvenc", "amf", "mf" }.Contains(x) ? x! : "auto";
    static string SafePerformanceMode(string? value, bool legacyLowImpact = false) => new[] { "performance", "balanced", "low" }.Contains(value) ? value! : legacyLowImpact ? "low" : "performance";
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
    static async Task<string> Run(string exe, IEnumerable<string> args, bool allowFailure = false)
    {
        var p = StartProcess(exe, args); var stderr = await p.StandardError.ReadToEndAsync(); var stdout = await p.StandardOutput.ReadToEndAsync(); await p.WaitForExitAsync();
        if (p.ExitCode != 0 && !allowFailure) throw new InvalidOperationException(stderr.Length > 1800 ? stderr[^1800..] : stderr);
        return stdout + stderr;
    }
    static async Task RunProgress(string exe, IEnumerable<string> args, double expectedSeconds, Action<double> update)
    {
        var p = StartProcess(exe, args); var stderrTask = p.StandardError.ReadToEndAsync();
        while (await p.StandardOutput.ReadLineAsync() is { } line)
            if (line.StartsWith("out_time_ms=") && long.TryParse(line[12..], out var microseconds)) update(Math.Clamp(microseconds / 1_000_000d / Math.Max(.01, expectedSeconds), 0, 1));
        await p.WaitForExitAsync(); var stderr = await stderrTask; if (p.ExitCode != 0) throw new InvalidOperationException(stderr.Length > 1800 ? stderr[^1800..] : stderr); update(1);
    }
}
