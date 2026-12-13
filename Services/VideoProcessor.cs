using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VideoTrimmerMaui.Services;

public record TrimOptions(string InputPath, string OutputFolder, int StartSeconds, int EndSeconds,
    string Profile, string Reframe, string Quality);
public record MergeOptions(IReadOnlyList<string> InputPaths, string OutputFolder, string Resolution,
    string FrameRate, string Quality, string Encoder, string MusicPath, int MusicVolume, bool ReplaceAudio);
public record ProcessingProgress(string Message, double? Fraction);

public sealed class VideoProcessor : IDisposable
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly object processLock = new();
    private readonly HashSet<Process> processes = new();
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;

    public async Task<int> GetDurationAsync(string path, CancellationToken cancellationToken = default)
    {
        path = ValidateInput(path);
        string? probe = ResolveExecutable("ffprobe", false);
        if (probe != null)
        {
            var result = await RunAsync(probe, Args("-v error -show_entries format=duration -of default=nokey=1:noprint_wrappers=1", path), cancellationToken).ConfigureAwait(false);
            if (result.Code == 0 && double.TryParse(result.Output.Trim(), NumberStyles.Float, Invariant, out double duration)
                && double.IsFinite(duration) && duration >= 0 && duration <= int.MaxValue)
                return (int)Math.Round(duration);
        }

        var fallback = await RunAsync(ResolveExecutable("ffmpeg")!, Args("-i", path), cancellationToken).ConfigureAwait(false);
        Match match = Regex.Match(fallback.Error, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        if (match.Success)
        {
            double seconds = double.Parse(match.Groups[1].Value, Invariant) * 3600
                + double.Parse(match.Groups[2].Value, Invariant) * 60 + double.Parse(match.Groups[3].Value, Invariant);
            if (seconds <= int.MaxValue) return (int)Math.Round(seconds);
        }
        throw new InvalidOperationException($"Could not determine video duration for '{path}'.\n{fallback.Error}");
    }

    public async Task<byte[]> GetPreviewAsync(string path, int seconds, CancellationToken cancellationToken = default)
    {
        path = ValidateInput(path);
        if (seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        string image = Path.Combine(Path.GetTempPath(), $"VideoTrimmerPreview_{Guid.NewGuid():N}.jpg");
        try
        {
            var args = Args($"-y -ss {seconds} -i", path);
            args.AddRange(Args("-frames:v 1 -vf", "scale=480:-1"));
            args.Add(image);
            EnsureSuccess(await RunAsync(ResolveExecutable("ffmpeg")!, args, cancellationToken).ConfigureAwait(false), "Generate preview", path);
            if (!File.Exists(image)) throw new InvalidOperationException($"No preview frame was found at {seconds}s in '{path}'.");
            byte[] bytes = await File.ReadAllBytesAsync(image, cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0) throw new InvalidOperationException($"No preview frame was found at {seconds}s in '{path}'.");
            return bytes;
        }
        finally { DeleteFile(image); }
    }

    public async Task<string> TrimAsync(TrimOptions options, IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        string input = ValidateInput(options.InputPath);
        if (options.StartSeconds < 0 || options.EndSeconds <= options.StartSeconds)
            throw new ArgumentException("Start time must be nonnegative and end time must be after start time.", nameof(options));
        cancellationToken.ThrowIfCancellationRequested();
        string output = NewOutput(options.OutputFolder, "videoTrimOutPut");
        bool complete = false;
        try
        {
            int duration = options.EndSeconds - options.StartSeconds;
            var args = Args($"-y -ss {options.StartSeconds} -i", input);
            args.AddRange(Args($"-t {duration}"));
            if (string.Equals(options.Profile, "Original", StringComparison.OrdinalIgnoreCase))
                args.AddRange(Args("-c copy"));
            else
            {
                (int w, int h) = TrimResolution(options.Profile);
                string filter = string.Equals(options.Reframe, "Fill", StringComparison.OrdinalIgnoreCase)
                    ? $"scale={w}:{h}:force_original_aspect_ratio=increase,crop={w}:{h},setsar=1"
                    : string.Equals(options.Reframe, "Stretch", StringComparison.OrdinalIgnoreCase)
                        ? $"scale={w}:{h},setsar=1"
                        : $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1";
                int crf = options.Quality switch { "High (larger file)" => 18, "Small (smaller file)" => 28, _ => 22 };
                args.AddRange(Args("-vf", filter));
                args.AddRange(Args((options.Profile ?? "").StartsWith("GoPro 5.3K", StringComparison.OrdinalIgnoreCase)
                    ? $"-c:v libx265 -preset medium -crf {crf} -pix_fmt yuv420p -tag:v hvc1"
                    : $"-c:v libx264 -preset medium -crf {crf} -profile:v high -level 4.1 -pix_fmt yuv420p"));
                args.AddRange(Args("-c:a aac -b:a 192k"));
            }
            AddProgress(args, output);
            progress?.Report(new("Processing video...", 0));
            EnsureSuccess(await RunAsync(ResolveExecutable("ffmpeg")!, args, cancellationToken, progress, duration, "Trimming").ConfigureAwait(false), "Trim video", input);
            complete = true;
            progress?.Report(new($"Done: {output}", 1));
            return output;
        }
        finally { if (!complete) DeleteFile(output); }
    }

    public async Task<string> MergeAsync(MergeOptions options, IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.InputPaths == null || options.InputPaths.Count == 0)
            throw new ArgumentException("Add at least one video to merge.", nameof(options));
        string[] inputs = options.InputPaths.Select(ValidateInput).ToArray();
        bool music = !string.IsNullOrWhiteSpace(options.MusicPath);
        string? musicPath = music ? ValidateInput(options.MusicPath) : null;
        if (options.MusicVolume < 0 || options.MusicVolume > 200)
            throw new ArgumentOutOfRangeException(nameof(options), "Music volume must be between 0 and 200.");
        cancellationToken.ThrowIfCancellationRequested();
        string ffmpeg = ResolveExecutable("ffmpeg")!;
        string output = NewOutput(options.OutputFolder, "videoMergerOutPut");
        string temp = Path.Combine(Path.GetTempPath(), $"VideoTrimmerNormalize_{Guid.NewGuid():N}");
        bool complete = false;
        try
        {
            Directory.CreateDirectory(temp);
            progress?.Report(new("Preparing merge...", null));
            double duration = 0;
            foreach (string input in inputs)
                duration += await GetDurationAsync(input, cancellationToken).ConfigureAwait(false);
            bool fast = !music && await CompatibleAsync(inputs, cancellationToken).ConfigureAwait(false);
            bool replaceAudioWithoutVideoReencode = music && options.ReplaceAudio
                && await CompatibleAsync(inputs, cancellationToken, compareAudio: false).ConfigureAwait(false);
            string[] mergeInputs = fast || replaceAudioWithoutVideoReencode
                ? inputs
                : await NormalizeAsync(ffmpeg, inputs, temp, options, progress, cancellationToken).ConfigureAwait(false);
            string list = Path.Combine(temp, "concat.txt");
            // Concat's quoting is not shell quoting: close the quote, escape ', then reopen it.
            await File.WriteAllLinesAsync(list, mergeInputs.Select(p => "file '" + p.Replace('\\', '/').Replace("'", "'\\''") + "'"),
                new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            var args = Args("-y -f concat -safe 0 -i", list);
            string message = fast
                ? "Fast merging matching clips"
                : replaceAudioWithoutVideoReencode
                    ? "Joining matching video streams and replacing audio"
                    : "Merging normalized MP4 clips";
            if (!music)
                args.AddRange(Args("-c copy -movflags +faststart"));
            else
            {
                message = "Merging with background music";
                args.AddRange(Args("-stream_loop -1 -i", musicPath!));
                string volume = (options.MusicVolume / 100.0).ToString("0.00", Invariant);
                string filter = options.ReplaceAudio
                    ? $"[1:a]volume={volume},aresample=48000,asetpts=N/SR/TB[aout]"
                    : $"[1:a]volume={volume},aresample=48000,asetpts=N/SR/TB[bgm];[0:a][bgm]amix=inputs=2:duration=first:dropout_transition=2[aout]";
                args.AddRange(Args("-filter_complex", filter));
                args.AddRange(Args("-map 0:v -map", "[aout]"));
                args.AddRange(Args("-c:v copy -c:a aac -ar 48000 -ac 2 -b:a 192k -shortest -movflags +faststart"));
            }
            AddProgress(args, output);
            progress?.Report(new(message + "...", 0));
            EnsureSuccess(await RunAsync(ffmpeg, args, cancellationToken, progress, duration, message).ConfigureAwait(false), "Merge videos", string.Join(", ", inputs));
            complete = true;
            progress?.Report(new($"Merge complete: {output}", 1));
            return output;
        }
        finally
        {
            if (!complete) DeleteFile(output);
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<string[]> NormalizeAsync(string ffmpeg, string[] inputs, string temp, MergeOptions options,
        IProgress<ProcessingProgress>? progress, CancellationToken token)
    {
        (int w, int h) = MergeResolution(options.Resolution);
        bool hevc = (options.Encoder ?? "").Contains("HEVC", StringComparison.OrdinalIgnoreCase) || w > 4096 || h > 4096;
        string encoder = hevc ? "hevc_nvenc" : "h264_nvenc";
        bool gpu = false;
        bool forcedGpu = (options.Encoder ?? "").StartsWith("GPU", StringComparison.OrdinalIgnoreCase);
        if (!(options.Encoder ?? "").StartsWith("CPU", StringComparison.OrdinalIgnoreCase))
        {
            var available = await RunAsync(ffmpeg, Args("-hide_banner -encoders"), token).ConfigureAwait(false);
            gpu = available.Code == 0 && Regex.IsMatch(available.Output + available.Error, @"\b" + encoder + @"\b");
            if (!gpu && forcedGpu) progress?.Report(new($"{encoder} is unavailable; falling back to CPU normalization.", null));
        }
        int jobs = gpu ? (inputs.Length >= 4 ? 2 : 1) : inputs.Length >= 8 ? 3 : inputs.Length >= 4 ? 2 : 1;
        int completed = 0;
        progress?.Report(new($"Normalizing {inputs.Length} clips to {options.Resolution} with {(gpu ? encoder : hevc ? "CPU x265" : "CPU x264")} ({jobs} at a time)...", null));
        using var semaphore = new SemaphoreSlim(jobs);
        // WhenAll settles every job before the caller removes the shared temporary directory.
        return await Task.WhenAll(inputs.Select(async (input, index) =>
        {
            await semaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string working = input;
                string extension = Path.GetExtension(input);
                if (new[] { ".ts", ".mts", ".m2ts" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    working = Path.Combine(temp, $"cleaned_ts_{index:D4}.mp4");
                    progress?.Report(new($"Cleaning TS clip {index + 1} of {inputs.Length}: {Path.GetFileName(input)}", null));
                    var cleaned = await RunAsync(ffmpeg, CleanupArgs(input, working, gpu, hevc), token).ConfigureAwait(false);
                    if (cleaned.Code != 0 && gpu)
                    {
                        progress?.Report(new($"GPU TS cleanup failed for clip {index + 1}; retrying CPU...", null));
                        cleaned = await RunAsync(ffmpeg, CleanupArgs(input, working, false, hevc), token).ConfigureAwait(false);
                    }
                    EnsureSuccess(cleaned, "Clean transport stream", input);
                }
                bool audio = await HasAudioAsync(ffmpeg, working, token).ConfigureAwait(false);
                string normalized = Path.Combine(temp, $"normalized_{index:D4}.mp4");
                progress?.Report(new($"Normalizing clip {index + 1} of {inputs.Length} ({(gpu ? "GPU" : "CPU")}): {Path.GetFileName(input)}", null));
                var result = await RunAsync(ffmpeg, NormalizationArgs(working, normalized, audio, gpu, hevc, options), token).ConfigureAwait(false);
                if (result.Code != 0 && gpu && !forcedGpu)
                {
                    progress?.Report(new($"GPU failed for clip {index + 1}; retrying CPU...", null));
                    result = await RunAsync(ffmpeg, NormalizationArgs(working, normalized, audio, false, hevc, options), token).ConfigureAwait(false);
                }
                EnsureSuccess(result, "Normalize video", input);
                int count = Interlocked.Increment(ref completed);
                progress?.Report(new($"Normalizing clips: {count} / {inputs.Length} complete", null));
                return normalized;
            }
            finally { semaphore.Release(); }
        })).ConfigureAwait(false);
    }

    private static List<string> NormalizationArgs(string input, string output, bool audio, bool gpu, bool hevc, MergeOptions options)
    {
        (int w, int h) = MergeResolution(options.Resolution);
        int fps = (options.FrameRate ?? "").StartsWith("24") ? 24 : (options.FrameRate ?? "").StartsWith("60") ? 60 : 30;
        int crf = options.Quality switch { "High Quality" => 18, "Smaller File" => 23, _ => 20 };
        int gop = fps * 2;
        var args = Args("-y -i", input);
        if (!audio) args.AddRange(Args("-f lavfi -i", "anullsrc=channel_layout=stereo:sample_rate=48000"));
        args.AddRange(Args("-vf", $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,fps={fps}"));
        args.AddRange(Args(audio ? "-map 0:v:0 -map 0:a:0" : "-map 0:v:0 -map 1:a:0"));
        if (gpu)
        {
            int cq = crf <= 18 ? 19 : crf <= 20 ? 21 : 24;
            int baseRate = hevc ? (crf <= 18 ? 9000 : crf <= 20 ? 6500 : 4000) : (crf <= 18 ? 12000 : crf <= 20 ? 8000 : 5000);
            int rate = Math.Max(baseRate, (int)Math.Round(baseRate * ((double)w * h / (1920 * 1080))));
            int max = rate * 3 / 2;
            args.AddRange(Args($"-c:v {(hevc ? "hevc_nvenc" : "h264_nvenc")} -preset medium -rc vbr -cq {cq} -b:v {rate}k -maxrate {max}k -bufsize {max * 2}k"));
            args.AddRange(Args(hevc ? "-profile:v main -tier high -level 5.2 -pix_fmt yuv420p -tag:v hvc1" : $"-profile:v high -level {H264Level(w, h, fps)} -pix_fmt yuv420p"));
            args.AddRange(Args($"-g {gop}"));
        }
        else
        {
            args.AddRange(Args($"-c:v {(hevc ? "libx265" : "libx264")} -preset medium -crf {crf}"));
            args.AddRange(Args(hevc ? "-pix_fmt yuv420p -tag:v hvc1" : $"-profile:v high -level {H264Level(w, h, fps)} -pix_fmt yuv420p"));
            args.AddRange(Args(hevc ? "-x265-params" : "-x264-params", $"keyint={gop}:min-keyint={gop}:scenecut=0"));
        }
        args.AddRange(Args("-c:a aac -ar 48000 -ac 2 -b:a 192k"));
        if (!audio) args.Add("-shortest");
        args.AddRange(Args("-movflags +faststart -video_track_timescale 90000", output));
        return args;
    }

    private static List<string> CleanupArgs(string input, string output, bool gpu, bool hevc)
    {
        var args = Args("-y -fflags +genpts+discardcorrupt -analyzeduration 100M -probesize 100M -i", input);
        args.AddRange(Args("-map 0:v:0 -map 0:a:0? -vf", "yadif=0:-1:0"));
        args.AddRange(Args(gpu
            ? hevc ? "-c:v hevc_nvenc -preset medium -rc vbr -cq 23 -b:v 35M -maxrate 55M -bufsize 110M -profile:v main -tier high -level 5.2 -pix_fmt yuv420p -tag:v hvc1"
                : "-c:v h264_nvenc -preset medium -rc vbr -cq 23 -b:v 8M -maxrate 12M -bufsize 16M -pix_fmt yuv420p"
            : hevc ? "-c:v libx265 -preset medium -crf 23 -pix_fmt yuv420p -tag:v hvc1"
                : "-c:v libx264 -preset medium -crf 23 -pix_fmt yuv420p"));
        args.AddRange(Args("-c:a aac -ar 48000 -ac 2 -b:a 192k -movflags +faststart -avoid_negative_ts make_zero", output));
        return args;
    }

    private async Task<bool> CompatibleAsync(string[] inputs, CancellationToken token, bool compareAudio = true)
    {
        if (inputs.Length < 2) return true;
        string? probe = ResolveExecutable("ffprobe", false);
        if (probe == null) return false;
        string? baseline = null;
        foreach (string input in inputs)
        {
            var video = await RunAsync(probe, Args("-v error -select_streams v:0 -show_entries stream=codec_name,width,height,r_frame_rate,pix_fmt,field_order -of compact=p=0:nk=0", input), token).ConfigureAwait(false);
            if (video.Code != 0) return false;
            ProcessResult? audio = compareAudio
                ? await RunAsync(probe, Args("-v error -select_streams a:0 -show_entries stream=codec_name,sample_rate,channels -of compact=p=0:nk=0", input), token).ConfigureAwait(false)
                : null;
            if (audio is { Code: not 0 }) return false;
            var v = ParseProbe(video.Output);
            var a = audio is null ? null : ParseProbe(audio.Output);
            if (!new[] { "codec_name", "width", "height", "r_frame_rate" }.All(v.ContainsKey)) return false;
            string rate = v["r_frame_rate"];
            string[] parts = rate.Split('/');
            if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, Invariant, out double numerator)
                && double.TryParse(parts[1], NumberStyles.Float, Invariant, out double denominator) && denominator != 0)
                rate = (numerator / denominator).ToString("0.###", Invariant);
            string signature = string.Join("|", v["codec_name"], v["width"], v["height"], rate,
                v.GetValueOrDefault("pix_fmt", ""), v.GetValueOrDefault("field_order", ""));
            if (compareAudio)
            {
                bool hasAudio = a != null && new[] { "codec_name", "sample_rate", "channels" }.All(a.ContainsKey);
                signature += string.Join("|", hasAudio,
                    hasAudio ? a!["codec_name"] : "", hasAudio ? a!["sample_rate"] : "", hasAudio ? a!["channels"] : "");
            }
            if (baseline != null && !string.Equals(signature, baseline, StringComparison.OrdinalIgnoreCase)) return false;
            baseline = signature;
        }
        return true;
    }

    private static Dictionary<string, string> ParseProbe(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? line = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        foreach (string part in (line ?? "").Split('|'))
        {
            int separator = part.IndexOf('=');
            if (separator > 0) fields[part[..separator].Trim()] = part[(separator + 1)..].Trim();
        }
        return fields;
    }

    private async Task<bool> HasAudioAsync(string ffmpeg, string input, CancellationToken token)
    {
        string? probe = ResolveExecutable("ffprobe", false);
        if (probe != null)
        {
            var result = await RunAsync(probe, Args("-v error -select_streams a:0 -show_entries stream=codec_type -of default=nokey=1:noprint_wrappers=1", input), token).ConfigureAwait(false);
            if (result.Code == 0) return !string.IsNullOrWhiteSpace(result.Output);
        }
        var fallback = await RunAsync(ffmpeg, Args("-v error -i", input).Concat(Args("-map 0:a:0 -f null -")).ToList(), token).ConfigureAwait(false);
        return fallback.Code == 0;
    }

    private sealed record ProcessResult(int Code, string Output, string Error);

    private async Task<ProcessResult> RunAsync(string executable, List<string> args, CancellationToken token,
        IProgress<ProcessingProgress>? progress = null, double duration = 0, string message = "Processing")
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        }};
        foreach (string arg in args) process.StartInfo.ArgumentList.Add(arg);
        // Prevent FFmpeg from waiting on console input, including during a retry.
        if (Path.GetFileNameWithoutExtension(executable).Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            process.StartInfo.ArgumentList.Insert(0, "-nostdin");
        CancellationTokenSource linked;
        lock (processLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        }
        using (linked)
        {
            linked.Token.ThrowIfCancellationRequested();
            try
            {
                lock (processLock)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    linked.Token.ThrowIfCancellationRequested();
                    process.Start();
                    processes.Add(process);
                }
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException($"Could not start '{executable}'. Install FFmpeg (and ffprobe) beside the app, in C:\\Program Files\\ffmpeg\\bin, or on PATH.", ex);
            }
            using var registration = linked.Token.Register(() => Kill(process));
            var error = new StringBuilder();
            Task stderr = DrainErrorAsync();
            Task<string> stdout = ReadOutputAsync();
            try
            {
                // Drain both pipes concurrently; wait without cancellation so cleanup never races a live writer.
                await Task.WhenAll(process.WaitForExitAsync(), stderr, stdout).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return new(process.ExitCode, await stdout.ConfigureAwait(false), error.ToString());
            }
            finally
            {
                Kill(process);
                lock (processLock) processes.Remove(process);
            }

            async Task DrainErrorAsync()
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    error.AppendLine(line);
                    if (error.Length > 32768) error.Remove(0, error.Length - 32768);
                }
            }

            async Task<string> ReadOutputAsync()
            {
                if (progress == null) return await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                string? line;
                Exception? reportError = null;
                while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                        && double.TryParse(line[12..], NumberStyles.Float, Invariant, out double microseconds))
                    {
                        double seconds = Math.Max(0, microseconds / 1000000);
                        try
                        {
                            progress.Report(new($"{message}: {TimeSpan.FromSeconds(seconds):hh\\:mm\\:ss}" +
                                (duration > 0 ? $" / {TimeSpan.FromSeconds(duration):hh\\:mm\\:ss} Remaining: {TimeSpan.FromSeconds(Math.Max(0, duration - seconds)):hh\\:mm\\:ss}" : ""),
                                duration > 0 ? Math.Clamp(seconds / duration, 0, 1) : null));
                        }
                        catch (Exception ex) { reportError ??= ex; }
                    }
                }
                // Even a throwing observer must not stop pipe drainage and deadlock FFmpeg.
                if (reportError != null) throw new InvalidOperationException("The progress observer failed.", reportError);
                return "";
            }
        }
    }

    private static string? ResolveExecutable(string name, bool required = true)
    {
        string file = name + (OperatingSystem.IsWindows() ? ".exe" : "");
        var directories = new[] { AppContext.BaseDirectory, @"C:\Program Files\ffmpeg\bin" }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (string directory in directories)
        {
            string candidate = Path.Combine(directory.Trim().Trim('"'), file);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        if (!required) return null;
        throw new FileNotFoundException($"{file} was not found. Install FFmpeg beside the app, in C:\\Program Files\\ffmpeg\\bin, or on PATH.");
    }

    private string ValidateInput(string path)
    {
        lock (processLock) ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("An input file path is required.", nameof(path));
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("Input file not found.", path);
        if (path.Contains('\r') || path.Contains('\n')) throw new ArgumentException("Input paths cannot contain line breaks.", nameof(path));
        return path;
    }

    private static string NewOutput(string folder, string prefix)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Choose an output folder.", nameof(folder));
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.mp4");
        // Reserve the name atomically; only this operation may overwrite or delete it.
        using (new FileStream(output, FileMode.CreateNew, FileAccess.Write)) { }
        return output;
    }

    // Only fixed option strings are split; paths and filter expressions are always individual arguments.
    private static List<string> Args(string fixedOptions, params string[] values) =>
        fixedOptions.Split(' ', StringSplitOptions.RemoveEmptyEntries).Concat(values).ToList();

    private static void AddProgress(List<string> args, string output) => args.AddRange(Args("-progress pipe:1 -nostats", output));
    private static void EnsureSuccess(ProcessResult result, string action, string input)
    {
        if (result.Code != 0) throw new InvalidOperationException($"{action} failed for '{input}' (exit code {result.Code}).\n{result.Error}");
    }
    private static (int, int) TrimResolution(string profile) => profile switch
    {
        "GoPro 5.3K (16:9) - 5312x2988" => (5312, 2988),
        "Vertical (9:16) - 1080x1920" => (1080, 1920),
        "Square (1:1) - 1080x1080" => (1080, 1080),
        "720p (16:9) - 1280x720" => (1280, 720),
        _ => (1920, 1080)
    };
    private static (int, int) MergeResolution(string resolution) => resolution switch
    {
        "720p (1280x720)" => (1280, 720), "1440p (2560x1440)" => (2560, 1440),
        "GoPro 5.3K (5312x2988)" => (5312, 2988), _ => (1920, 1080)
    };
    private static string H264Level(int w, int h, int fps) => (double)w * h * fps > 2560.0 * 1440 * 30
        ? "5.2" : (double)w * h * fps > 1920.0 * 1080 * 30 ? "5.1" : "4.1";
    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    public void Dispose()
    {
        lock (processLock)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            foreach (Process process in processes) Kill(process);
            lifetime.Dispose();
        }
    }
}
