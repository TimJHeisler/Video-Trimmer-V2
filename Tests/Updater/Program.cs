using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using VideoTrimmerMaui.Services;

var metadata = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
    .ToDictionary(item => item.Key, item => item.Value!);
var service = new MsiUpdateService();
var valid = new MsiUpdate("1.0.1",
    $"{service.RepositoryUrl}/releases/download/v1.0.1/VideoTrimmer-1.0.1-x64.msi",
    new string('a', 64), 1024, metadata["UpdateUpgradeCode"], "Offline validation test", "0.0.0");
var tests = new List<(string Name, Func<Task> Run)>();

void Test(string name, Action action) => tests.Add((name, () => { action(); return Task.CompletedTask; }));
void Reject(string name, MsiUpdate update, string message) =>
    Test(name, () => Throws<InvalidDataException>(() => service.ValidateManifest(update), message));
MsiUpdate WithVersion(string version) => valid with
{
    Version = version,
    MsiUrl = $"{service.RepositoryUrl}/releases/download/v{version}/installer.msi"
};

Test("CurrentVersion is the isolated assembly's 1.0.0.0", () =>
    Require(service.CurrentVersion == new Version(1, 0, 0, 0), $"Actual: {service.CurrentVersion}"));
Test("Evaluated WiX settings reach the service", () =>
{
    Require(service.RepositoryUrl == metadata["UpdateRepositoryUrl"].TrimEnd('/'), "Repository metadata mismatch.");
    Require(service.IsEnabled == bool.Parse(metadata["UpdateEnabled"]), "Enabled metadata mismatch.");
    Require(service.RequiresSignature == bool.Parse(metadata["UpdateRequireSignature"]), "Signature metadata mismatch.");
});
Test("Valid release manifest", () => service.ValidateManifest(valid));
Test("Uppercase checksum and maximum MSI version/size", () => service.ValidateManifest(
    WithVersion("255.255.65535") with { Sha256 = new string('F', 64), Size = 2L * 1024 * 1024 * 1024 }));

const string urlError = "The installer URL must be an MSI asset of this repository and version.";
Reject("Wrong repository", valid with { MsiUrl = valid.MsiUrl.Replace(service.RepositoryUrl, "https://github.com/other/repository") }, urlError);
Reject("Wrong release tag", valid with { MsiUrl = valid.MsiUrl.Replace("/v1.0.1/", "/v1.0.2/") }, urlError);
Reject("Version differs from URL", valid with { Version = "1.0.2" }, urlError);
foreach (string asset in new[] { "../installer.msi", "folder/installer.msi", "%2e%2e%2finstaller.msi", "..\\installer.msi",
    "installer.msi?download=1", "installer.msi#fragment", "installer.exe", "" })
    Reject($"Reject unsafe asset '{asset}'", valid with
    { MsiUrl = $"{service.RepositoryUrl}/releases/download/v1.0.1/{asset}" }, urlError);
Reject("HTTP asset", valid with { MsiUrl = valid.MsiUrl.Replace("https:", "http:") }, urlError);
Reject("Null asset URL", valid with { MsiUrl = null! }, urlError);

const string checksumError = "The update checksum or size is invalid.";
foreach (string? hash in new[] { null, "", new string('a', 63), new string('a', 65), new string('z', 64) })
    Reject($"Invalid checksum '{hash ?? "null"}'", valid with { Sha256 = hash! }, checksumError);
foreach (long size in new[] { -1L, 0L, 2L * 1024 * 1024 * 1024 + 1, long.MaxValue })
    Reject($"Invalid size {size}", valid with { Size = size }, checksumError);
foreach (string code in new[] { "not-a-guid", Guid.Empty.ToString() })
    Reject($"Wrong upgrade code '{code}'", valid with { UpgradeCode = code }, "The update is for a different application.");

foreach (string version in new[] { "", "1", "1.0", "1.0.1.0", "v1.0.1", "1.0.1-beta", "-1.0.0", "256.0.0", "1.256.0", "1.0.65536" })
    Reject($"Invalid MSI version '{version}'", WithVersion(version), "The release has an invalid MSI version.");
Reject("Invalid minimum version", valid with { MinSupportedVersion = "not-a-version" }, "Invalid minimum update version.");
Test("Minimum supported version newer than current", () => Throws<InvalidOperationException>(
    () => service.ValidateManifest(valid with { MinSupportedVersion = "1.0.1" }),
    "This version is too old for automatic updating. Install the latest MSI manually from GitHub Releases."));
Test("Minimum supported version equal to current", () => service.ValidateManifest(valid with { MinSupportedVersion = "1.0.0.0" }));

foreach (string version in new[] { "0.9.0", "1.0.0" })
{
    var older = WithVersion(version);
    Test($"Manifest permits non-newer version {version}", () => service.ValidateManifest(older));
    tests.Add(($"DownloadAsync rejects {version} before network or disk writes", () =>
        ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(older, null, CancellationToken.None),
            "Updates must be newer than the running application.")));
}
tests.Add(("DownloadAsync validates invalid input before network", () =>
    ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(valid with { Size = 0 }, null, CancellationToken.None), checksumError)));

string msiDirectory = metadata["TestMsiDirectory"];
string manifestPath = Path.Combine(msiDirectory, "update.json");
string msiPath = Path.Combine(msiDirectory, metadata["TestMsiFileName"]);
Console.WriteLine($"Offline updater validation; current version {service.CurrentVersion}");
Console.WriteLine($"MSI: {msiPath}");
Console.WriteLine($"Manifest: {manifestPath}");

async Task<MsiUpdate> ReadManifestAsync()
{
    using var stream = File.OpenRead(manifestPath);
    return await JsonSerializer.DeserializeAsync<MsiUpdate>(stream,
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException("Artifact manifest is empty.");
}

tests.Add(("Actual update.json validates and matches MSI size/hash/identity/version/scope", async () =>
{
    var update = await ReadManifestAsync();
    service.ValidateManifest(update);
    Require(new Uri(update.MsiUrl).Segments[^1] == Path.GetFileName(msiPath), "Manifest asset filename differs from configured MSI.");
    Require(new FileInfo(msiPath).Length == update.Size, "Artifact size differs from manifest.");
    await service.VerifyInstallerAsync(msiPath, update);
}));

// Independently inspect the existing MSI even if a concurrent release build has not produced update.json yet.
async Task<MsiUpdate> MsiExpectationAsync()
{
    using var stream = File.OpenRead(msiPath);
    string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream));
    return valid with { Version = metadata["TestMsiVersion"], Sha256 = hash, Size = stream.Length };
}
tests.Add(("Actual MSI verifies SHA256, ProductVersion, UpgradeCode and per-user scope", async () =>
    await service.VerifyInstallerAsync(msiPath, await MsiExpectationAsync())));
tests.Add(("Actual MSI rejects mismatched hash", async () =>
{
    var update = await MsiExpectationAsync();
    string wrongHash = (update.Sha256[0] == '0' ? "1" : "0") + update.Sha256[1..];
    await ThrowsAsync<InvalidDataException>(() => service.VerifyInstallerAsync(msiPath, update with { Sha256 = wrongHash }),
        "The installer checksum verification failed.");
}));
const string identityError = "The MSI identity, version, or per-user installation scope is incorrect.";
tests.Add(("Actual MSI rejects mismatched ProductVersion after hash passes", async () =>
{
    var update = await MsiExpectationAsync();
    await ThrowsAsync<InvalidDataException>(() => service.VerifyInstallerAsync(msiPath,
        update with { Version = update.Version == "1.0.1" ? "1.0.2" : "1.0.1" }), identityError);
}));
tests.Add(("Actual MSI rejects mismatched UpgradeCode after hash passes", async () =>
    await ThrowsAsync<InvalidDataException>(async () => await service.VerifyInstallerAsync(msiPath,
        (await MsiExpectationAsync()) with { UpgradeCode = Guid.Empty.ToString() }), identityError)));

int failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {test.Name}: {ex.GetType().Name}: {ex.Message}");
    }
}
Console.WriteLine($"Results: {tests.Count - failed} passed, {failed} failed, {tests.Count} total.");
return failed == 0 ? 0 : 1;

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Throws<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T ex) when (ex.GetType() == typeof(T))
    {
        Require(ex.Message == message, $"Expected '{message}', got '{ex.Message}'.");
        return;
    }
    throw new Exception($"Expected {typeof(T).Name}: {message}");
}

static async Task ThrowsAsync<T>(Func<Task> action, string message) where T : Exception
{
    try { await action(); }
    catch (T ex) when (ex.GetType() == typeof(T))
    {
        Require(ex.Message == message, $"Expected '{message}', got '{ex.Message}'.");
        return;
    }
    throw new Exception($"Expected {typeof(T).Name}: {message}");
}
