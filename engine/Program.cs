using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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
app.MapPost("/api/rescan", async (ClipLibrary lib) => { await lib.Scan(); return Results.Ok(); });
app.MapGet("/api/settings", (ClipLibrary lib) => lib.GetSettings());
app.MapPost("/api/settings", async (DockSettings value, ClipLibrary lib) => await lib.SetSettings(value));
app.MapGet("/api/encoders/test", async (string? encoder, ClipLibrary lib) => await lib.TestEncoders(encoder));
app.MapGet("/media/{id}", (string id, ClipLibrary lib) => lib.Media(id));
app.MapGet("/thumb/{id}", (string id, ClipLibrary lib) => lib.Thumb(id));
app.Run();

record TrimRequest(double In, double Out);
record ExportRequest(string Transition = "", double TransitionDuration = .45);
record DockSettings(string Transition, List<string> WatchFolders, string OutputPath = "", string VideoEncoder = "auto");
record ClipItem(string Id, string Name, string Path, double Duration, double In, double Out, bool Selected, bool Modified, DateTime CreatedUtc, string Thumb, int Number = 0);
record VideoEncoder(string Id, string Label, string PixelFormat, string[] Arguments);
record EncoderTest(string Id, string Label, bool Available, string Reason = "");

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
    string ClipDir => Path.Combine(root, "clips");
    string OutputDir => Path.Combine(root, "output");
    string ThumbDir => Path.Combine(ClipDir, "thumbnails-clip-manager");
    string DbPath => Path.Combine(ClipDir, "clips-clip-manager.json");
    string ConfigPath => Path.Combine(root, "clip-manager-settings.json");
    string LastExportPath => Path.Combine(root, "clip-manager-last-export.json");
    string Ffmpeg => FindFfmpeg();
    DockSettings config = new("fade", [], "", "auto");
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
        return new { clips = items, selectedDuration = list.Where(x => x.Selected).Sum(x => x.Out - x.In), selectedCount = list.Count(x => x.Selected), output = OutputFile };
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
    public async Task<IResult> SetSettings(DockSettings value)
    {
        var output = string.IsNullOrWhiteSpace(value.OutputPath) ? Path.Combine(OutputDir, "output.mkv") : Path.GetFullPath(value.OutputPath);
        config = new(SafeTransition(value.Transition), value.WatchFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), output, SafeEncoder(value.VideoEncoder));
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
        try
        {
            var encoder = await ResolveEncoder();
            SetProgress(1, $"Encodeur : {encoder.Label}", true);
            var destinationDir = Path.GetDirectoryName(OutputFile)!; Directory.CreateDirectory(destinationDir);
            var tmpDir = Path.Combine(destinationDir, ".clip-manager-work"); Directory.CreateDirectory(tmpDir);
            var parts = new List<string>();
            for (var i = 0; i < selected.Count; i++)
            {
                var part = Path.Combine(tmpDir, $"part-{i:000}.mkv"); parts.Add(part); var c = selected[i];
                var baseProgress = i * 70.0 / selected.Count; var span = 70.0 / selected.Count;
                var args = new List<string> { "-y", "-ss", F(c.In), "-to", F(c.Out), "-i", c.Path, "-map", "0:v:0", "-map", "0:a?", "-vf", $"scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2,fps=60,setsar=1,format={encoder.PixelFormat}" };
                args.AddRange(encoder.Arguments); args.AddRange(["-c:a", "aac", "-ar", "48000", "-ac", "2", "-progress", "pipe:1", "-nostats", part]);
                await RunProgress(Ffmpeg, args, c.Out - c.In, fraction => SetProgress(baseProgress + span * fraction, $"Clip {i + 1}/{selected.Count} · {encoder.Label}"));
            }
            var finalTmp = Path.Combine(destinationDir, $".{Path.GetFileNameWithoutExtension(OutputFile)}.new{Path.GetExtension(OutputFile)}");
            if (parts.Count == 1) { SetProgress(85, "Finalisation…"); await Run(Ffmpeg, ["-y", "-i", parts[0], "-c", "copy", finalTmp]); }
            else
            {
                var args = new List<string> { "-y" }; foreach (var p in parts) { args.Add("-i"); args.Add(p); }
                var d = Math.Clamp(req.TransitionDuration, .1, 2); var filter = ""; var offset = selected[0].Out - selected[0].In - d;
                var transition = string.IsNullOrWhiteSpace(req.Transition) ? config.Transition : SafeTransition(req.Transition);
                for (var i = 1; i < parts.Count; i++) { var input = i == 1 ? "[0:v]" : $"[v{i-1}]"; filter += $"{input}[{i}:v]xfade=transition={transition}:duration={F(d)}:offset={F(offset)}[v{i}];"; offset += selected[i].Out - selected[i].In - d; }
                filter += $"[v{parts.Count-1}]format={encoder.PixelFormat}[vout];";
                filter += string.Join("", Enumerable.Range(0, parts.Count).Select(i => $"[{i}:a]")) + $"concat=n={parts.Count}:v=0:a=1[a]";
                args.AddRange(["-filter_complex", filter, "-map", "[vout]", "-map", "[a]"]); args.AddRange(encoder.Arguments); args.AddRange(["-c:a", "aac", "-progress", "pipe:1", "-nostats", finalTmp]);
                var expected = selected.Sum(x => x.Out - x.In) - (selected.Count - 1) * d;
                await RunProgress(Ffmpeg, args, expected, fraction => SetProgress(70 + 28 * fraction, "Assemblage et transitions…"));
            }
            File.Move(finalTmp, OutputFile, true);
            lastExported.Clear(); foreach (var clip in selected) lastExported.Add(clip.Id);
            await File.WriteAllTextAsync(LastExportPath, JsonSerializer.Serialize(lastExported, json));
            foreach (var clip in selected) clips[clip.Id] = clip with { Selected = false };
            await Save();
            SetProgress(100, "Terminé", false);
            return Results.Ok(new { path = OutputFile });
        }
        catch (Exception ex) { SetProgress(exportProgress, "Erreur", false); return Results.Problem(ex.Message); }
        finally { gate.Release(); }
    }
    static string SafeTransition(string x) => new[] { "fade", "fadeblack", "fadewhite", "wipeleft", "slideright", "circleopen", "dissolve" }.Contains(x) ? x : "fade";
    static string SafeEncoder(string? x) => new[] { "auto", "software", "qsv", "nvenc", "amf", "mf" }.Contains(x) ? x! : "auto";
    static readonly VideoEncoder SoftwareEncoder = new("software", "Software (x264)", "yuv420p", ["-c:v", "libx264", "-preset", "veryfast", "-crf", "17"]);
    static readonly VideoEncoder[] HardwareEncoders =
    [
        new("qsv", "Intel Quick Sync", "nv12", ["-c:v", "h264_qsv", "-preset", "medium", "-global_quality", "19"]),
        new("nvenc", "NVIDIA NVENC", "nv12", ["-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", "19", "-b:v", "0"]),
        new("amf", "AMD AMF", "nv12", ["-c:v", "h264_amf", "-quality", "quality", "-rc", "cqp", "-qp_i", "18", "-qp_p", "20", "-qp_b", "22"]),
        new("mf", "Windows Hardware", "nv12", ["-c:v", "h264_mf", "-hw_encoding", "1", "-rate_control", "quality", "-quality", "80", "-scenario", "archive"])
    ];
    async Task<VideoEncoder> ResolveEncoder()
    {
        var requested = SafeEncoder(config.VideoEncoder);
        if (requested == "software") return SoftwareEncoder;
        var candidates = requested == "auto" ? HardwareEncoders : HardwareEncoders.Where(x => x.Id == requested);
        foreach (var candidate in candidates) if ((await TestEncoder(candidate)).Available) return candidate;
        return SoftwareEncoder;
    }
    public async Task<object> TestEncoders(string? requestedValue)
    {
        var requested = SafeEncoder(requestedValue);
        await encoderTestGate.WaitAsync();
        try
        {
            if (requested == "software") return new { requested, chosen = SoftwareEncoder.Id, chosenLabel = SoftwareEncoder.Label, fallback = false, tests = new[] { new EncoderTest(SoftwareEncoder.Id, SoftwareEncoder.Label, true) } };
            var tests = new List<EncoderTest>();
            var candidates = requested == "auto" ? HardwareEncoders : HardwareEncoders.Where(x => x.Id == requested);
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
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1920x1080:r=60:d=0.02", "-frames:v", "1", "-vf", $"format={encoder.PixelFormat}" };
        args.AddRange(encoder.Arguments); args.AddRange(["-an", "-f", "null", "-"]);
        var p = StartProcess(Ffmpeg, args); var stderrTask = p.StandardError.ReadToEndAsync(); var stdoutTask = p.StandardOutput.ReadToEndAsync(); await p.WaitForExitAsync(); var stderr = await stderrTask; await stdoutTask;
        return p.ExitCode == 0 ? new(encoder.Id, encoder.Label, true) : new(encoder.Id, encoder.Label, false, EncoderFailure(stderr));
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
