using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ChipForge.Gui.Services;

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? WindowsInstallerUrl,
    string? WindowsSha256Url);

/// <summary>
/// Checks GitHub Releases for newer ChipForge Studio versions and downloads,
/// SHA-256-verifies, and launches the Windows Inno Setup installer.
/// </summary>
public static class UpdateCheckService
{
    private const string ReleasesApiUrl = "https://api.github.com/repos/AndreR/chipforge-studio/releases?per_page=25";
    private const string DefaultReleasesPageUrl = "https://github.com/AndreR/chipforge-studio/releases";

    private static readonly HttpClient ApiHttp = CreateHttpClient(TimeSpan.FromSeconds(10));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromMinutes(10));

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("ChipForgeStudio", NormalizeVersion(GetCurrentVersion())));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string GetCurrentVersion()
    {
        var asm = typeof(UpdateCheckService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
            return NormalizeVersion(infoVer);
        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.2.0-beta";
    }

    public static string NormalizeVersion(string raw)
    {
        string trimmed = raw.Trim().TrimStart('v', 'V');
        int plus = trimmed.IndexOf('+');
        return plus >= 0 ? trimmed[..plus] : trimmed;
    }

    public static bool IsTrustedGitHubUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns &gt; 0 if <paramref name="a"/> is newer than <paramref name="b"/>.</summary>
    public static int CompareSemVer(string a, string b)
    {
        var (aCore, aPre) = SplitSemVer(NormalizeVersion(a));
        var (bCore, bPre) = SplitSemVer(NormalizeVersion(b));

        for (int i = 0; i < 3; i++)
        {
            int cmp = aCore[i].CompareTo(bCore[i]);
            if (cmp != 0) return cmp;
        }

        // Stable release (no pre-release tag) is always newer than a pre-release of the same core version.
        if (string.IsNullOrEmpty(aPre) && string.IsNullOrEmpty(bPre)) return 0;
        if (string.IsNullOrEmpty(aPre)) return 1;
        if (string.IsNullOrEmpty(bPre)) return -1;

        var aParts = aPre.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var bParts = bPre.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int len = Math.Max(aParts.Length, bParts.Length);
        for (int i = 0; i < len; i++)
        {
            if (i >= aParts.Length) return -1;
            if (i >= bParts.Length) return 1;

            bool aIsNum = int.TryParse(aParts[i], out int aNum);
            bool bIsNum = int.TryParse(bParts[i], out int bNum);
            int cmp = (aIsNum, bIsNum) switch
            {
                (true, true) => aNum.CompareTo(bNum),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(aParts[i], bParts[i], StringComparison.OrdinalIgnoreCase)
            };
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    private static (int[] Core, string Pre) SplitSemVer(string version)
    {
        string clean = NormalizeVersion(version);
        int dash = clean.IndexOf('-');
        string coreStr = dash >= 0 ? clean[..dash] : clean;
        string pre = dash >= 0 ? clean[(dash + 1)..] : "";

        var parts = coreStr.Split('.');
        var core = new int[3];
        for (int i = 0; i < 3 && i < parts.Length; i++)
            int.TryParse(parts[i], out core[i]);
        return (core, pre);
    }

    /// <summary>
    /// Returns true when <paramref name="tag"/> is a ChipForge Studio app release tag
    /// (excluding asset-only releases such as <c>sidfont-assets-v*</c> and non-version tags).
    /// </summary>
    public static bool IsAppReleaseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        string trimmed = tag.Trim();
        if (trimmed.StartsWith("sidfont-assets-", StringComparison.OrdinalIgnoreCase))
            return false;
        string norm = NormalizeVersion(trimmed);
        return norm.Length >= 3
            && char.IsAsciiDigit(norm[0])
            && norm.Contains('.', StringComparison.Ordinal);
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        string current = GetCurrentVersion();

        using var response = await ApiHttp.GetAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        return SelectBestRelease(
            doc.RootElement,
            current,
            OperatingSystem.IsWindows(),
            RuntimeInformation.ProcessArchitecture);
    }

    internal static UpdateCheckResult SelectBestRelease(
        JsonElement releasesArray,
        string currentVersion,
        bool isWindows,
        Architecture arch)
    {
        string current = NormalizeVersion(currentVersion);
        bool currentIsPre = current.Contains('-', StringComparison.Ordinal);

        string bestVer = current;
        string bestUrl = DefaultReleasesPageUrl;
        string? bestExeUrl = null;
        string? bestShaUrl = null;

        string rid = arch == Architecture.Arm64 ? "win-arm64" : "win-x64";

        foreach (var rel in releasesArray.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean())
                continue;
            bool isPre = rel.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean();
            if (isPre && !currentIsPre)
                continue;

            string? tag = rel.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            if (!IsAppReleaseTag(tag))
                continue;

            string ver = NormalizeVersion(tag!);
            if (CompareSemVer(ver, bestVer) <= 0)
                continue;

            bestVer = ver;
            string? htmlUrl = rel.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() : null;
            bestUrl = IsTrustedGitHubUrl(htmlUrl) ? htmlUrl! : DefaultReleasesPageUrl;

            bestExeUrl = null;
            bestShaUrl = null;
            if (isWindows && rel.TryGetProperty("assets", out var assetsProp))
            {
                string expectedExeSuffix = $"-{rid}.exe";
                string expectedShaSuffix = $"-{rid}.exe.sha256";
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                    string? dl = asset.TryGetProperty("browser_download_url", out var dlProp) ? dlProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || !IsTrustedGitHubUrl(dl))
                        continue;

                    if (name.StartsWith("ChipForgeStudio-Setup-", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name.EndsWith(expectedExeSuffix, StringComparison.OrdinalIgnoreCase))
                            bestExeUrl = dl;
                        else if (name.EndsWith(expectedShaSuffix, StringComparison.OrdinalIgnoreCase))
                            bestShaUrl = dl;
                    }
                }
            }
        }

        bool available = CompareSemVer(bestVer, current) > 0;
        return new UpdateCheckResult(available, current, bestVer, bestUrl, bestExeUrl, bestShaUrl);
    }

    public static Task<string> DownloadAndVerifyWindowsInstallerAsync(
        string installerUrl,
        string? sha256Url,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        DownloadAndVerifyWindowsInstallerAsync(installerUrl, sha256Url, ApiHttp, DownloadHttp, progress, ct);

    internal static async Task<string> DownloadAndVerifyWindowsInstallerAsync(
        string installerUrl,
        string? sha256Url,
        HttpClient apiHttp,
        HttpClient downloadHttp,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsTrustedGitHubUrl(installerUrl))
            throw new InvalidOperationException("Untrusted installer URL.");
        if (!IsTrustedGitHubUrl(sha256Url))
            throw new InvalidOperationException("Missing or untrusted SHA-256 checksum URL.");

        string shaText = await apiHttp.GetStringAsync(sha256Url, ct).ConfigureAwait(false);
        string expectedHex = shaText.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (expectedHex.Length != 64 || !expectedHex.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid SHA-256 checksum file format.");

        string tempDir = Path.Combine(Path.GetTempPath(), "ChipForgeStudio-Update");
        Directory.CreateDirectory(tempDir);

        string fileName = Path.GetFileName(new Uri(installerUrl).LocalPath);
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            fileName = "ChipForgeStudio-Setup.exe";

        string targetPath = Path.Combine(tempDir, fileName);

        try
        {
            using (var resp = await downloadHttp.GetAsync(installerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long? totalBytes = resp.Content.Headers.ContentLength;
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(targetPath);

                var buffer = new byte[65536];
                long copied = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    copied += read;
                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp((double)copied / totalBytes.Value, 0.0, 1.0));
                }
            }

            await using var fs = File.OpenRead(targetPath);
            byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
            string actualHex = Convert.ToHexStringLower(hash);
            if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 mismatch for {fileName}: expected {expectedHex}, got {actualHex}");

            return targetPath;
        }
        catch
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            throw;
        }
    }

    public static void LaunchWindowsInstaller(string exePath)
    {
        Process.Start(new ProcessStartInfo(exePath, "/SILENT /RELAUNCH=1")
        {
            UseShellExecute = true
        });
    }
}
