using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using VideoTrimmerMaui.Services;

string root = Path.Combine(Path.GetTempPath(), $"VideoProcessorTests_{Guid.NewGuid():N}", "media ' checks");
string engineTemp = Path.Combine(root, "engine-temp");
string[] tempVariables = ["TMP", "TEMP", "TMPDIR"];
string?[] previousTemp = tempVariables.Select(Environment.GetEnvironmentVariable).ToArray();
int passed = 0;
int exitCode = 0;
try
{
    string ffmpeg = ResolveTool("ffmpeg");
    string ffprobe = ResolveTool("ffprobe");
    Console.WriteLine($"FFmpeg: {ffmpeg}\nffprobe: {ffprobe}");
    Directory.CreateDirectory(engineTemp);
    foreach (string variable in tempVariables) Environment.SetEnvironmentVariable(variable, engineTemp);
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    CancellationToken token = deadline.Token;

    string first = Path.Combine(root, "first ' clip.mp4");
    string second = Path.Combine(root, "second.mp4");
    string silent = Path.Combine(root, "silent.mp4");
    string transport = Path.Combine(root, "transport.ts");
    await Generate(first, true);
    File.Copy(first, second);
    await Generate(silent, false);
    await Generate(transport, true);

    using var engine = new VideoProcessor();
    Check(await engine.GetDurationAsync(first, token) == 2, "duration probe");
    byte[] preview = await engine.GetPreviewAsync(first, 0, token);
    Check(preview.Length > 100 && preview[0] == 0xff && preview[1] == 0xd8, "JPEG preview");
    await Expect<InvalidOperationException>(() => engine.GetPreviewAsync(first, 100, token), "preview beyond end reports missing frame");

    var trim = new TrimOptions(first, root, 0, 1, "Original", "Fit", "Balanced");
    string[] trims = await Task.WhenAll(engine.TrimAsync(trim, cancellationToken: token), engine.TrimAsync(trim, cancellationToken: token));
    Check(trims[0] != trims[1] && trims.All(p => new FileInfo(p).Length > 0), "concurrent unique copy trims");
    Media copy = await Probe(trims[0]);
    Check(copy.Width == 160 && copy.Height == 90 && copy.VideoCodec == "h264", "original trim preserves video format");
    foreach (string reframe in new[] { "Fit", "Fill", "Stretch" })
    {
        string output = await engine.TrimAsync(trim with { Profile = "720p (16:9) - 1280x720", Reframe = reframe }, cancellationToken: token);
        Media media = await Probe(output);
        Check(media.Width == 1280 && media.Height == 720 && media.VideoCodec == "h264" && media.AudioCodec == "aac", $"720p {reframe} profile trim");
    }

    var merge = new MergeOptions([first, second], root, "720p (1280x720)", "24 fps", "Smaller File", "CPU H.264", "", 30, false);
    var messages = new ConcurrentQueue<ProcessingProgress>();
    var progress = new InlineProgress(messages.Enqueue);
    string fast = await engine.MergeAsync(merge, progress, token);
    Media fastMedia = await Probe(fast);
    Check(fastMedia.Width == 160 && fastMedia.Height == 90 && fastMedia.Duration > 3.5
        && messages.Any(p => p.Message.StartsWith("Fast merging", StringComparison.Ordinal)),
        "compatible fast copy ignores export resolution and escapes apostrophe paths");

    string normalized = await engine.MergeAsync(merge with { InputPaths = [first, silent] }, progress, token);
    Media normalizedMedia = await Probe(normalized);
    Check(normalizedMedia.Width == 1280 && normalizedMedia.Height == 720 && Math.Abs(normalizedMedia.FrameRate - 24) < 0.1
        && normalizedMedia.AudioCodec == "aac" && normalizedMedia.SampleRate == "48000" && normalizedMedia.Channels == 2
        && normalizedMedia.Duration > 3.5, $"incompatible normalization and silent-audio synthesis ({normalizedMedia})");

    string tsOutput = await engine.MergeAsync(merge with { InputPaths = [transport], MusicPath = first }, progress, token);
    Media tsMedia = await Probe(tsOutput);
    Check(tsMedia.Width == 1280 && tsMedia.AudioCodec == "aac"
        && messages.Any(p => p.Message.StartsWith("Cleaning TS clip", StringComparison.Ordinal)), "transport cleanup and background music mixing");

    var replacement = merge with { InputPaths = [silent, silent], MusicPath = first, ReplaceAudio = true };
    string replaced = await engine.MergeAsync(replacement, progress, token);
    Media replacedMedia = await Probe(replaced);
    Check(replacedMedia.AudioCodec == "aac" && replacedMedia.Duration > 3.5, "replace audio with looping music");
    string boosted = await engine.MergeAsync(replacement with { MusicVolume = 150 }, progress, token);
    double gain = await MeanVolume(boosted) - await MeanVolume(replaced);
    Check((await Probe(boosted)).Duration > 3.5 && Math.Abs(gain - 20 * Math.Log10(150.0 / 30)) < 1,
        "150% music level accepted and applied as 1.50 gain");
    foreach (int volume in new[] { 0, 200 })
        Check(new FileInfo(await engine.MergeAsync(merge with { MusicVolume = volume }, cancellationToken: token)).Length > 0,
            $"music volume boundary {volume} accepted");
    foreach (int volume in new[] { -1, 201 })
        await Expect<ArgumentOutOfRangeException>(() => engine.MergeAsync(merge with { MusicVolume = volume }, cancellationToken: token),
            $"music volume {volume} rejected");

    string autoOutput = await engine.MergeAsync(merge with { InputPaths = [first, silent], Encoder = "Auto (GPU with CPU fallback)" }, progress, token);
    Check((await Probe(autoOutput)).Width == 1280, "auto GPU normalization or CPU fallback");
    Console.WriteLine(messages.Any(p => p.Message.Contains("retrying CPU", StringComparison.Ordinal))
        ? "INFO: GPU runtime failure exercised CPU fallback."
        : "INFO: GPU fallback is hardware-dependent; auto mode succeeded without a runtime fallback.");
    string parallel = await engine.MergeAsync(merge with { InputPaths = [first, silent, second, silent] }, progress, token);
    Check((await Probe(parallel)).Duration > 7.5 && messages.Any(p => p.Message.Contains("2 at a time", StringComparison.Ordinal)),
        "bounded concurrent normalization completes all four clips");
    Check(messages.Any(p => p.Fraction > 0 && p.Fraction < 1)
        && messages.All(p => p.Fraction == null || p.Fraction is >= 0 and <= 1), "fractional progress stays within 0..1");

    string canceledFolder = Path.Combine(root, "canceled-before-start");
    using var beforeStart = CancellationTokenSource.CreateLinkedTokenSource(token);
    await Expect<OperationCanceledException>(() => engine.TrimAsync(trim with { OutputFolder = canceledFolder },
        new InlineProgress(_ => beforeStart.Cancel()), beforeStart.Token), "cancellation before process start");
    Check(!Directory.EnumerateFileSystemEntries(canceledFolder).Any(), "canceled output reservation cleaned up");

    // This unrelated, deliberately long-running FFmpeg must survive cancellation and disposal of engine-owned processes.
    using var unrelated = new Process { StartInfo = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true } };
    foreach (string arg in new[] { "-nostdin", "-v", "quiet", "-re", "-f", "lavfi", "-i", "anullsrc", "-t", "120", "-f", "null", "-" })
        unrelated.StartInfo.ArgumentList.Add(arg);
    unrelated.Start();
    try
    {
        string activeFolder = Path.Combine(root, "active-canceled");
        using var active = CancellationTokenSource.CreateLinkedTokenSource(token);
        await Expect<OperationCanceledException>(() => engine.TrimAsync(trim with { OutputFolder = activeFolder, Profile = "720p (16:9) - 1280x720", EndSeconds = 2 },
            new InlineProgress(p => { if (p.Message.StartsWith("Trimming:", StringComparison.Ordinal)) active.Cancel(); }), active.Token),
            "active encoder cancellation");
        Check(!Directory.EnumerateFileSystemEntries(activeFolder).Any(), "active cancellation removes partial output");
        using var disposingEngine = new VideoProcessor();
        string disposeFolder = Path.Combine(root, "disposed-active");
        await Expect<OperationCanceledException>(() => disposingEngine.TrimAsync(trim with { OutputFolder = disposeFolder, Profile = "720p (16:9) - 1280x720", EndSeconds = 2 },
            new InlineProgress(p => { if (p.Message.StartsWith("Trimming:", StringComparison.Ordinal)) disposingEngine.Dispose(); }), token),
            "active disposal cancels encoding");
        Check(!Directory.EnumerateFileSystemEntries(disposeFolder).Any(), "active disposal removes partial output");
        Check(!unrelated.HasExited, "cancellation and disposal leave unrelated FFmpeg running");
    }
    finally
    {
        if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
        await unrelated.WaitForExitAsync();
    }

    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    await Expect<OperationCanceledException>(() => engine.GetDurationAsync(first, canceled.Token), "pre-canceled probe");
    using var disposed = new VideoProcessor();
    disposed.Dispose();
    await Expect<ObjectDisposedException>(() => disposed.GetDurationAsync(first, token), "disposed processor rejects new work");
    await Expect<ArgumentException>(() => engine.TrimAsync(trim with { EndSeconds = 0 }, cancellationToken: token), "invalid trim range rejected");
    await Expect<FileNotFoundException>(() => engine.GetDurationAsync(Path.Combine(root, "missing.mp4"), token), "missing input reports helpful exception");
    Check(!Directory.EnumerateFileSystemEntries(engineTemp).Any(), "preview and normalization temporary files cleaned up");

    async Task Generate(string path, bool audio)
    {
        var args = new List<string> { "-y", "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=24" };
        if (audio) args.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000"]);
        args.AddRange(["-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p"]);
        if (audio) args.AddRange(["-c:a", "aac", "-ac", "2"]);
        args.Add(path);
        await RunTool(ffmpeg, args, token);
    }

    async Task<Media> Probe(string path)
    {
        var result = await RunTool(ffprobe, ["-v", "error", "-show_streams", "-show_format", "-of", "json", path], token);
        using JsonDocument document = JsonDocument.Parse(result.Output);
        JsonElement[] streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        JsonElement video = streams.First(s => s.GetProperty("codec_type").GetString() == "video");
        JsonElement audio = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "audio");
        // Concat timestamp offsets can make ffprobe estimate 24000/1001 for a 24-fps encode.
        string[] rate = video.GetProperty("r_frame_rate").GetString()!.Split('/');
        double fps = double.Parse(rate[0], CultureInfo.InvariantCulture) / double.Parse(rate[1], CultureInfo.InvariantCulture);
        return new(video.GetProperty("width").GetInt32(), video.GetProperty("height").GetInt32(),
            video.GetProperty("codec_name").GetString()!, fps,
            audio.ValueKind == JsonValueKind.Undefined ? "" : audio.GetProperty("codec_name").GetString()!,
            audio.ValueKind == JsonValueKind.Undefined ? "" : audio.GetProperty("sample_rate").GetString()!,
            audio.ValueKind == JsonValueKind.Undefined ? 0 : audio.GetProperty("channels").GetInt32(),
            double.Parse(document.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture));
    }

    async Task<double> MeanVolume(string path)
    {
        var result = await RunTool(ffmpeg, ["-i", path, "-vn", "-af", "volumedetect", "-f", "null", "-"], token);
        Match match = Regex.Match(result.Error, @"mean_volume:\s*(-?\d+(?:\.\d+)?) dB");
        if (!match.Success) throw new Exception("Could not measure music output level.\n" + result.Error);
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL after {passed} checks:\n{ex}");
    exitCode = 1;
}
finally
{
    for (int i = 0; i < tempVariables.Length; i++) Environment.SetEnvironmentVariable(tempVariables[i], previousTemp[i]);
    try
    {
        string parent = Path.GetDirectoryName(root)!;
        if (Directory.Exists(parent)) Directory.Delete(parent, true);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: test asset cleanup at '{root}': {ex.Message}");
        exitCode = 1;
    }
}
if (exitCode == 0) Console.WriteLine($"All {passed} integration checks passed; temporary assets removed.");
return exitCode;

void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    passed++;
    Console.WriteLine("PASS: " + name);
}

async Task Expect<T>(Func<Task> action, string name) where T : Exception
{
    try { await action(); }
    catch (T) { Check(true, name); return; }
    throw new Exception($"{name}: expected {typeof(T).Name}.");
}

static string ResolveTool(string name)
{
    string filename = name + (OperatingSystem.IsWindows() ? ".exe" : "");
    foreach (string directory in new[] { AppContext.BaseDirectory, @"C:\Program Files\ffmpeg\bin" }
        .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)))
    {
        string candidate = Path.Combine(directory.Trim().Trim('"'), filename);
        if (File.Exists(candidate)) return Path.GetFullPath(candidate);
    }
    throw new FileNotFoundException($"Install {filename} beside the test executable, in C:\\Program Files\\ffmpeg\\bin, or on PATH.");
}

static async Task<(string Output, string Error)> RunTool(string executable, IEnumerable<string> args, CancellationToken token)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
    timeout.CancelAfter(TimeSpan.FromMinutes(1));
    using var process = new Process { StartInfo = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
    }};
    foreach (string arg in args) process.StartInfo.ArgumentList.Add(arg);
    if (Path.GetFileNameWithoutExtension(executable) == "ffmpeg") process.StartInfo.ArgumentList.Insert(0, "-nostdin");
    timeout.Token.ThrowIfCancellationRequested();
    process.Start();
    using var registration = timeout.Token.Register(() =>
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    });
    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
    Task<string> stderr = process.StandardError.ReadToEndAsync();
    await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr);
    timeout.Token.ThrowIfCancellationRequested();
    if (process.ExitCode != 0) throw new Exception($"{executable} exited with {process.ExitCode}:\n{await stderr}");
    return (await stdout, await stderr);
}

sealed record Media(int Width, int Height, string VideoCodec, double FrameRate, string AudioCodec, string SampleRate, int Channels, double Duration);
sealed class InlineProgress(Action<ProcessingProgress> report) : IProgress<ProcessingProgress>
{
    public void Report(ProcessingProgress value) => report(value);
}
