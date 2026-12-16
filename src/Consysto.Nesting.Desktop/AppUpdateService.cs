using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Consysto.Nesting.Desktop;

internal sealed record NestingReleaseAsset(
    string Name,
    long Size,
    string Sha256,
    Uri DownloadUri,
    Uri? MirrorUri);

internal sealed record NestingReleaseModel(
    Version Version,
    NestingReleaseAsset? Installer,
    Uri Page,
    bool FromSite);

internal sealed record NestingReleaseNotes(Version Version, string Text);

/// <summary>
/// Checks consysto.pro (with GitHub Releases fallback) for newer Consysto Nesting releases,
/// verifies size and SHA-256, and runs the NSIS installer with /S /UPDATE for installed copies.
/// </summary>
internal static class AppUpdateService
{
    private const string SiteAddress = "https://consysto.pro";
    private const string CatalogPath = "/downloads/releases/catalog.json";
    private const string SiteFilesPrefix = "/downloads/releases/nesting/";
    private const string Repository = "egorcha174/ConsystoNesting";
    private const string GitHubLatestAddress = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string GitHubReleasesAddress = "https://api.github.com/repos/" + Repository + "/releases?per_page=20";
    private const string GitHubDownloadPrefix = "https://github.com/" + Repository + "/releases/download/";
    private const string GitHubReleasesPage = "https://github.com/" + Repository + "/releases";

    public static Version CurrentVersion { get; } = NormalizeVersion(
        typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(0, 5, 9, 0));

    public static string CurrentVersionDisplay => FormatVersion(CurrentVersion);

    private static readonly string DownloadFolder = Path.Combine(Path.GetTempPath(), "ConsystoNestingUpdate");
    private static readonly HttpClient ApiClient = CreateClient(TimeSpan.FromSeconds(15));
    private static readonly HttpClient DownloadClient = CreateClient(TimeSpan.FromMinutes(30));
    private static readonly SemaphoreSlim CheckGate = new(1, 1);

    private static readonly string? TestSite =
        Environment.GetEnvironmentVariable("CONSYSTO_UPDATE_TEST_SITE") is { } site &&
        Uri.TryCreate(site, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    private static string Site => TestSite ?? SiteAddress;

    public static bool IsInstalledCopy { get; } =
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Uninstall.exe"));

    public static NestingReleaseModel? LatestRelease { get; private set; }
    public static bool IsUpdating { get; private set; }
    public static int UpdateProgress { get; private set; }

    private static IReadOnlyList<NestingReleaseNotes>? _cachedNotes;

    public static void CleanupPreviousDownload()
    {
        if (IsUpdating) return;
        try
        {
            if (Directory.Exists(DownloadFolder))
                Directory.Delete(DownloadFolder, true);
        }
        catch { }
    }

    public static string FormatVersion(Version v)
    {
        var n = NormalizeVersion(v);
        return n.Revision > 0 ? $"{n.Major}.{n.Minor}.{n.Build}.{n.Revision}" : $"{n.Major}.{n.Minor}.{n.Build}";
    }

    private static Version NormalizeVersion(Version? v) =>
        v is null ? new(0, 5, 9, 0) : new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

    public static async Task<NestingReleaseModel?> CheckForUpdatesAsync()
    {
        await CheckGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var release = await TryAsync(ReadSiteCatalogAsync).ConfigureAwait(false);
            if (release is null && TestSite is null)
                release = await TryAsync(() => ReadGitHubReleaseAsync(GitHubLatestAddress)).ConfigureAwait(false);

            if (release is not null)
            {
                if (LatestRelease is null || release.Version != LatestRelease.Version)
                    _cachedNotes = null;
                LatestRelease = release;
            }
            return release;
        }
        finally
        {
            CheckGate.Release();
        }
    }

    public static async Task<IReadOnlyList<NestingReleaseNotes>> GetReleaseNotesAsync(bool english)
    {
        if (_cachedNotes is not null) return _cachedNotes;

        var latest = LatestRelease?.Version;
        var list = new List<NestingReleaseNotes>();
        var loaded = await TryAsync(async () =>
        {
            using var doc = JsonDocument.Parse(await ApiClient.GetStringAsync(GitHubReleasesAddress).ConfigureAwait(false));
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if ((item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) ||
                    (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) ||
                    !TryGetVersion(item, "tag_name", out var ver) ||
                    ver <= CurrentVersion || (latest is not null && ver > latest))
                    continue;

                if (GetString(item, "body") is { } body && ExtractReleaseNotes(body, english) is { } text)
                    list.Add(new NestingReleaseNotes(ver, text));
            }
            return list;
        }).ConfigureAwait(false);

        if (loaded is null) return Array.Empty<NestingReleaseNotes>();
        _cachedNotes = loaded.OrderByDescending(x => x.Version).ToList();
        return _cachedNotes;
    }

    public static async Task<(bool Ok, string? SetupPath, string? ErrorMessage)> DownloadAndVerifyAsync(
        NestingReleaseModel release, Action<int>? onProgress)
    {
        if (IsUpdating)
            return (false, null, AppLoc.T("Обновление уже выполняется.", "Update is already in progress."));
        if (release.Installer is not { } setup)
            return (false, null, AppLoc.T("В релизе не найден установщик.", "Installer asset was not found in release."));
        if (Path.GetFileName(setup.Name) != setup.Name ||
            !setup.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            setup.Size <= 0)
        {
            return (false, null, AppLoc.T("Некорректные метаданные установщика.", "Invalid installer metadata."));
        }

        IsUpdating = true;
        UpdateProgress = 0;
        try
        {
            bool confirmed = await ConfirmWithSecondSourceIfReachableAsync(release, setup).ConfigureAwait(false);
            if (!confirmed)
                return (false, null, AppLoc.T("Контрольная сумма установщика не совпала между источниками.", "Installer checksum mismatch between mirrors."));

            Directory.CreateDirectory(DownloadFolder);
            string targetPath = Path.Combine(DownloadFolder, setup.Name);

            foreach (var uri in new[] { setup.DownloadUri, setup.MirrorUri })
            {
                if (uri is null) continue;
                try
                {
                    if (await DownloadFileAsync(uri, targetPath, setup, onProgress).ConfigureAwait(false))
                        return (true, targetPath, null);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                {
                    // Try mirror on transient network/IO error
                }
                try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            }

            return (false, null, AppLoc.T("Не удалось скачать или проверить файл обновления.", "Failed to download or verify the update installer."));
        }
        finally
        {
            if (UpdateProgress < 100)
                UpdateProgress = 0;
            IsUpdating = false;
        }
    }

    public static bool LaunchInstallerForUpdate(string setupPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(setupPath, "/S /UPDATE")
            {
                UseShellExecute = false,
                WorkingDirectory = DownloadFolder
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ConfirmWithSecondSourceIfReachableAsync(NestingReleaseModel release, NestingReleaseAsset setup)
    {
        if (TestSite is not null) return true;

        var other = release.FromSite
            ? await TryAsync(() => ReadGitHubReleaseAsync($"https://api.github.com/repos/{Repository}/releases/tags/v{FormatVersion(release.Version)}")).ConfigureAwait(false)
            : await TryAsync(ReadSiteCatalogAsync).ConfigureAwait(false);

        // If the second mirror is unreachable (e.g., offline/blocked GitHub API), allow verified download from the primary source.
        if (other is null || other.Version != release.Version || other.Installer is not { } confirmed)
            return true;

        return confirmed.Name == setup.Name &&
               confirmed.Size == setup.Size &&
               string.Equals(confirmed.Sha256, setup.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> DownloadFileAsync(
        Uri address, string path, NestingReleaseAsset setup, Action<int>? onProgress)
    {
        UpdateProgress = 0;
        onProgress?.Invoke(0);

        using var response = await DownloadClient.GetAsync(address, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
        await using (var target = File.Create(path))
        {
            var buffer = new byte[81920];
            long total = 0;
            int lastReported = -1;
            int read;
            while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > setup.Size) return false;
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);

                int pct = (int)(total * 100 / setup.Size);
                if (pct != lastReported)
                {
                    lastReported = pct;
                    UpdateProgress = pct;
                    onProgress?.Invoke(pct);
                }
            }
            if (total != setup.Size) return false;
        }

        return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), setup.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<NestingReleaseModel?> ReadSiteCatalogAsync()
    {
        using var doc = JsonDocument.Parse(await ApiClient.GetStringAsync(Site + CatalogPath).ConfigureAwait(false));
        var root = doc.RootElement;
        if (!root.TryGetProperty("schema", out var schema) || schema.GetInt32() != 1 ||
            !root.TryGetProperty("products", out var products) || !products.TryGetProperty("nesting", out var nesting) ||
            !TryGetVersion(nesting, "version", out var version) || !nesting.TryGetProperty("assets", out var assets))
            return null;

        NestingReleaseAsset? installer = null;
        foreach (var item in assets.EnumerateArray())
        {
            if (GetString(item, "role") != "installer") continue;
            var name = GetString(item, "name");
            var sha256 = GetString(item, "sha256");
            var siteUrl = GetString(item, "siteUrl");
            if (name is null || sha256 is null || siteUrl is null ||
                !siteUrl.StartsWith(SiteFilesPrefix, StringComparison.Ordinal) ||
                !item.TryGetProperty("size", out var size) || !size.TryGetInt64(out var length) || length <= 0)
                continue;

            var mirror = GetString(item, "githubUrl") is { } gh && gh.StartsWith(GitHubDownloadPrefix, StringComparison.Ordinal)
                ? new Uri(gh)
                : null;
            installer = new NestingReleaseAsset(name, length, sha256, new Uri(Site + siteUrl), mirror);
            break;
        }

        return new NestingReleaseModel(version, installer, new Uri(Site + "/downloads.html?product=nesting"), FromSite: true);
    }

    private static async Task<NestingReleaseModel?> ReadGitHubReleaseAsync(string address)
    {
        using var doc = JsonDocument.Parse(await ApiClient.GetStringAsync(address).ConfigureAwait(false));
        var root = doc.RootElement;
        if (!TryGetVersion(root, "tag_name", out var version) || !root.TryGetProperty("assets", out var assets))
            return null;

        NestingReleaseAsset? installer = null;
        foreach (var item in assets.EnumerateArray())
        {
            var name = GetString(item, "name");
            var digest = GetString(item, "digest");
            var url = GetString(item, "browser_download_url");
            if (name is null || digest is null || url is null ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                !url.StartsWith(GitHubDownloadPrefix, StringComparison.Ordinal) ||
                !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !item.TryGetProperty("size", out var size) || !size.TryGetInt64(out var length) || length <= 0)
                continue;

            installer = new NestingReleaseAsset(name, length, digest["sha256:".Length..], new Uri(url), null);
            break;
        }

        var page = GetString(root, "html_url") is { } pageUrl && pageUrl.StartsWith("https://github.com/" + Repository + "/", StringComparison.Ordinal)
            ? new Uri(pageUrl)
            : new Uri(GitHubReleasesPage);

        return new NestingReleaseModel(version, installer, page, FromSite: false);
    }

    private static string? ExtractReleaseNotes(string body, bool english)
    {
        var parts = new List<StringBuilder> { new() };
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal)) continue;
            if (trimmed == "---")
            {
                parts.Add(new());
                continue;
            }
            parts[^1].AppendLine(raw);
        }
        var texts = parts.Select(x => x.ToString().Trim()).Where(x => x.Length > 0).ToList();
        if (texts.Count == 0) return null;
        return english && texts.Count > 1 ? texts[1] : texts[0];
    }

    private static bool TryGetVersion(JsonElement el, string prop, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (GetString(el, prop) is not { } text || !Version.TryParse(text.TrimStart('v', 'V'), out var parsed))
            return false;
        version = NormalizeVersion(parsed);
        return true;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static async Task<T?> TryAsync<T>(Func<Task<T?>> action) where T : class
    {
        try { return await action().ConfigureAwait(false); }
        catch { return null; }
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.Add("User-Agent", "ConsystoNesting/" + FormatVersion(CurrentVersion));
        client.DefaultRequestHeaders.Add("Accept", "application/json, application/vnd.github+json");
        return client;
    }
}
