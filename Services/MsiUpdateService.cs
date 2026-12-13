using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace VideoTrimmerMaui.Services;

public sealed record MsiUpdate(string Version, string MsiUrl, string Sha256, long Size,
    string UpgradeCode, string ReleaseNotes, string MinSupportedVersion);

public sealed class MsiUpdateService
{
    private static readonly HttpClient Client = CreateClient();
    private readonly Dictionary<string, string?> settings = typeof(MsiUpdateService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(item => item.Key, item => item.Value);

    private string Setting(string name) => settings.GetValueOrDefault(name) ?? "";
    public bool RequiresSignature => Setting("UpdateRequireSignature").Equals("true", StringComparison.OrdinalIgnoreCase);
    public string RepositoryUrl => Setting("UpdateRepositoryUrl").TrimEnd('/');
    public bool IsEnabled => Setting("UpdateEnabled").Equals("true", StringComparison.OrdinalIgnoreCase);
    public Version CurrentVersion => typeof(MsiUpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0);

    public bool IsInstalled
    {
        get
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = root.OpenSubKey(Setting("UpdateRegistryKey"));
            var location = key?.GetValue("InstallLocation") as string;
            return !string.IsNullOrEmpty(location) &&
                string.Equals(Path.GetFullPath(location).TrimEnd('\\'), AppContext.BaseDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
    }

    public async Task<MsiUpdate?> CheckAsync(CancellationToken token = default)
    {
        if (!IsEnabled || !IsInstalled) return null;
        ValidateRepository();
        using var response = await Client.GetAsync($"{RepositoryUrl}/releases/latest/download/update.json", HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        // No releases yet is normal for the first installed build.
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 65536) throw new InvalidDataException("The update manifest is too large.");
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var limited = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (limited.Length + count > 65536) throw new InvalidDataException("The update manifest is too large.");
            limited.Write(buffer, 0, count);
        }
        var update = JsonSerializer.Deserialize<MsiUpdate>(limited.ToArray(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("The update manifest is empty.");
        ValidateManifest(update);
        return Version.Parse(update.Version) > CurrentVersion ? update : null;
    }

    public void ValidateManifest(MsiUpdate update)
    {
        ValidateRepository();
        if (!Version.TryParse(update.Version, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.Major > 255 || version.Minor > 255 || version.Build > 65535)
            throw new InvalidDataException("The release has an invalid MSI version.");
        if (!Guid.TryParse(update.UpgradeCode, out var code) || code != Guid.Parse(Setting("UpdateUpgradeCode")))
            throw new InvalidDataException("The update is for a different application.");
        if (update.Sha256 is null || update.Sha256.Length != 64 || !update.Sha256.All(Uri.IsHexDigit) || update.Size <= 0 || update.Size > 2L * 1024 * 1024 * 1024)
            throw new InvalidDataException("The update checksum or size is invalid.");
        string prefix = $"{RepositoryUrl}/releases/download/v{update.Version}/";
        if (update.MsiUrl is null || !update.MsiUrl.StartsWith(prefix, StringComparison.Ordinal) ||
            !Uri.TryCreate(update.MsiUrl, UriKind.Absolute, out var uri) || !uri.AbsolutePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || !string.Equals(uri.AbsoluteUri, update.MsiUrl, StringComparison.Ordinal) ||
            update.MsiUrl[prefix.Length..].Contains('/') || update.MsiUrl.Contains('%'))
            throw new InvalidDataException("The installer URL must be an MSI asset of this repository and version.");
        if (!Version.TryParse(update.MinSupportedVersion, out var minimum)) throw new InvalidDataException("Invalid minimum update version.");
        if (CurrentVersion < minimum) throw new InvalidOperationException("This version is too old for automatic updating. Install the latest MSI manually from GitHub Releases.");
        if (RequiresSignature && string.IsNullOrWhiteSpace(Setting("UpdateSignerThumbprint")))
            throw new InvalidOperationException("Signed updates are required but no trusted signer has been configured.");
    }

    public async Task<string> DownloadAsync(MsiUpdate update, IProgress<double>? progress, CancellationToken token)
    {
        ValidateManifest(update);
        if (Version.Parse(update.Version) <= CurrentVersion) throw new InvalidOperationException("Updates must be newer than the running application.");
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoTrimmerMaui", "Updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "update.msi");
        try
        {
            using var response = await Client.GetAsync(update.MsiUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != update.Size)
                throw new InvalidDataException("Installer size does not match the release manifest.");
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long written = 0;
                int count;
                long lastReport = 0;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    written += count;
                    if (written > update.Size) throw new InvalidDataException("Installer exceeds its expected size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (Environment.TickCount64 - lastReport >= 200)
                    {
                        progress?.Report((double)written / update.Size);
                        lastReport = Environment.TickCount64;
                    }
                }
                if (written != update.Size) throw new InvalidDataException("The installer download is incomplete.");
            }
            await VerifyInstallerAsync(path, update, token).ConfigureAwait(false);
            progress?.Report(1);
            return path;
        }
        catch
        {
            Directory.Delete(folder, true);
            throw;
        }
    }

    public async Task VerifyInstallerAsync(string path, MsiUpdate update, CancellationToken token = default)
    {
        using var file = File.OpenRead(path);
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (!hash.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The installer checksum verification failed.");
        await Task.Run(() =>
        {
            if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) throw new InvalidDataException("The download is not a readable MSI.");
            try
            {
                if (!Guid.TryParse(ReadMsiProperty(database, "UpgradeCode"), out var code) || code != Guid.Parse(update.UpgradeCode) ||
                    ReadMsiProperty(database, "ProductVersion") != update.Version || !string.IsNullOrEmpty(ReadMsiProperty(database, "ALLUSERS")))
                    throw new InvalidDataException("The MSI identity, version, or per-user installation scope is incorrect.");
            }
            finally { MsiCloseHandle(database); }
        }, token).ConfigureAwait(false);
    }

    public void StartInstall(string path, MsiUpdate update)
    {
        if (!IsInstalled) throw new InvalidOperationException("Only the MSI-installed copy can update itself.");
        string helper = Path.Combine(AppContext.BaseDirectory, "Apply-Update.ps1");
        string folder = Path.GetDirectoryName(path)!;
        string copy = Path.Combine(folder, "Apply-Update.ps1");
        File.Copy(helper, copy, true);
        string requestPath = Path.Combine(folder, "request.json");
        File.WriteAllText(requestPath, JsonSerializer.Serialize(new
        {
            processId = Environment.ProcessId,
            processStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("O"),
            msiPath = path,
            sha256 = update.Sha256,
            size = update.Size,
            version = update.Version,
            upgradeCode = update.UpgradeCode,
            executable = Environment.ProcessPath,
            requireSignature = RequiresSignature,
            signerThumbprint = Setting("UpdateSignerThumbprint")
        }));
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", copy, "-RequestPath", requestPath })
            start.ArgumentList.Add(arg);
        using var helperProcess = Process.Start(start) ?? throw new InvalidOperationException("Could not start the update helper.");
    }

    private void ValidateRepository()
    {
        if (!Uri.TryCreate(RepositoryUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "github.com" ||
            uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length != 2 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("The update repository must be an HTTPS GitHub owner/repository URL.");
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VideoTrimmer-Updater/1.0");
        return client;
    }

    private static string ReadMsiProperty(uint database, string name)
    {
        if (MsiDatabaseOpenView(database, $"SELECT `Value` FROM `Property` WHERE `Property`='{name}'", out var view) != 0)
            throw new InvalidDataException("Could not inspect MSI properties.");
        try
        {
            if (MsiViewExecute(view, 0) != 0) throw new InvalidDataException("Could not read MSI properties.");
            if (MsiViewFetch(view, out var record) != 0) return "";
            try
            {
                var buffer = new StringBuilder(1024);
                uint size = 1024;
                if (MsiRecordGetString(record, 1, buffer, ref size) != 0) throw new InvalidDataException("Invalid MSI property.");
                return buffer.ToString();
            }
            finally { MsiCloseHandle(record); }
        }
        finally { MsiCloseHandle(view); }
    }

    [DllImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", EntryPoint = "MsiRecordGetStringW", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(uint handle);
}
