using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Client.Core.Services;

public partial class UpdateService
{
    private static readonly HashSet<string> AllowedUpdateHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "tunnel.darkblue.tech",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    [GeneratedRegex("^[A-Za-z0-9._-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeFileNameRegex();

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;

    public static string CurrentVersion
    {
        get
        {
            try
            {
                var infoVer = System.Reflection.Assembly.GetEntryAssembly()?
                    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion;
                if (!string.IsNullOrEmpty(infoVer))
                {
                    var plusIndex = infoVer.IndexOf('+');
                    var cleanVer = (plusIndex >= 0 ? infoVer[..plusIndex] : infoVer).Trim().TrimStart('v', '.');
                    if (!string.IsNullOrEmpty(cleanVer)) return cleanVer;
                }

                var configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
                if (!File.Exists(configPath) && File.Exists("appsettings.json")) configPath = "appsettings.json";
                if (File.Exists(configPath))
                {
                    var json = File.ReadAllText(configPath);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("AppInfo", out var appInfo) &&
                        appInfo.TryGetProperty("FullVersionDisplay", out var verProp))
                    {
                        var vStr = verProp.GetString()?.Trim().TrimStart('v', '.');
                        if (!string.IsNullOrEmpty(vStr)) return vStr;
                    }
                }

                var entryVer = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
                if (entryVer != null && entryVer != new Version(0, 0, 0, 0))
                {
                    return entryVer.ToString(3);
                }
            }
            catch { }

            return "1.0.3r";
        }
    }

    public UpdateService()
    {
        _baseUrl = Environment.GetEnvironmentVariable("TUNNEL_API_URL") ?? "https://tunnel.darkblue.tech/api";
        _httpClient = new HttpClient();
    }

    public static bool IsVersionNewer(string latest, string current)
    {
        if (string.IsNullOrWhiteSpace(latest) || string.IsNullOrWhiteSpace(current))
            return false;

        var l = latest.Trim().TrimStart('v', '.');
        var c = current.Trim().TrimStart('v', '.');

        if (string.Equals(l, c, StringComparison.OrdinalIgnoreCase))
            return false;

        var cleanL = l.TrimEnd('r', 'R');
        var cleanC = c.TrimEnd('r', 'R');

        if (string.Equals(cleanL, cleanC, StringComparison.OrdinalIgnoreCase))
            return false;

        if (Version.TryParse(cleanL, out var vl) && Version.TryParse(cleanC, out var vc))
        {
            return vl > vc;
        }

        return string.Compare(l, c, StringComparison.OrdinalIgnoreCase) > 0;
    }

    public async Task<UpdateCheckResult?> CheckForUpdatesAsync()
    {
        try
        {
            var rid = GetCurrentPlatformRID();
            var checkUri = ResolveAbsoluteUrl($"version/check?current={CurrentVersion}&platform={rid}");
            var response = await _httpClient.GetAsync(checkUri);
            if (!response.IsSuccessStatusCode) return null;

            var result = await response.Content.ReadFromJsonAsync<UpdateCheckResult>();
            if (result != null && result.HasUpdate)
            {
                if (!IsVersionNewer(result.LatestVersion, CurrentVersion))
                {
                    result.HasUpdate = false;
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Update check failed: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> ApplyUpdateAsync(
        UpdateCheckResult updateInfo,
        IProgress<UpdateProgress>? progress = null,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(updateInfo.WebSetupUrl) && string.IsNullOrEmpty(updateInfo.DownloadUrl))
        {
            return false;
        }

        var primaryUrl = !string.IsNullOrEmpty(updateInfo.WebSetupUrl) ? updateInfo.WebSetupUrl : updateInfo.DownloadUrl;
        var fallbackUrl = updateInfo.FallbackUrl;

        var resolvedPrimary = ResolveAbsoluteUrl(primaryUrl);
        var rawFileName = Path.GetFileName(resolvedPrimary.LocalPath);
        var fileName = (!string.IsNullOrEmpty(rawFileName) && rawFileName.Contains('.') &&
                        !rawFileName.Contains("..", StringComparison.Ordinal) && SafeFileNameRegex().IsMatch(rawFileName))
            ? rawFileName
            : (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "DarkTunnel-Setup.exe"
                : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "DarkTunnel.AppImage" : "DarkTunnel.dmg");

        var updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "darkblue.tech", "Tunnel", "updates");
        Directory.CreateDirectory(updatesDir);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(updatesDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        }

        var targetFile = Path.Combine(updatesDir, $"{Guid.NewGuid():N}_{fileName}");

        var downloaded = await DownloadUpdateWithProgressAsync(primaryUrl, fallbackUrl, targetFile, progress, cancellationToken);
        if (!downloaded || !File.Exists(targetFile))
        {
            OpenUrl(resolvedPrimary.ToString());
            return false;
        }

        if (!string.IsNullOrWhiteSpace(updateInfo.Sha256))
        {
            try
            {
                var expectedHash = Convert.FromHexString(updateInfo.Sha256.Trim());
                await using var verifyStream = File.OpenRead(targetFile);
                var actualHash = await SHA256.HashDataAsync(verifyStream, cancellationToken);
                if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                {
                    Console.WriteLine("[UpdateService] Update SHA-256 verification failed. Aborting update.");
                    try { File.Delete(targetFile); } catch { }
                    return false;
                }
            }
            catch
            {
                try { File.Delete(targetFile); } catch { }
                return false;
            }
        }

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (targetFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = targetFile,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add("/S");
                    Process.Start(psi);
                    Environment.Exit(0);
                    return true;
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (targetFile.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.SetUnixFileMode(targetFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        var currentAppImage = Environment.GetEnvironmentVariable("APPIMAGE");
                        if (!string.IsNullOrEmpty(currentAppImage) && File.Exists(currentAppImage))
                        {
                            try
                            {
                                File.Copy(targetFile, currentAppImage, overwrite: true);
                                var appPsi = new ProcessStartInfo(currentAppImage) { UseShellExecute = false };
                                Process.Start(appPsi);
                                Environment.Exit(0);
                                return true;
                            }
                            catch { }
                        }

                        var targetPsi = new ProcessStartInfo(targetFile) { UseShellExecute = false };
                        Process.Start(targetPsi);
                        Environment.Exit(0);
                        return true;
                    }
                    catch { }
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                if (targetFile.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase))
                {
                    var macPsi = new ProcessStartInfo("open") { UseShellExecute = false };
                    macPsi.ArgumentList.Add(targetFile);
                    Process.Start(macPsi);
                    return true;
                }
            }

            OpenUrl(resolvedPrimary.ToString());
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to apply update directly: {ex.Message}");
            try
            {
                OpenUrl(resolvedPrimary.ToString());
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task<bool> DownloadUpdateWithProgressAsync(
        string primaryUrl,
        string? fallbackUrl,
        string targetFilePath,
        IProgress<UpdateProgress>? progress = null,
        System.Threading.CancellationToken cancellationToken = default)
    {
        var urlsToTry = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrEmpty(primaryUrl)) urlsToTry.Add(primaryUrl);
        if (!string.IsNullOrEmpty(fallbackUrl) && !string.Equals(primaryUrl, fallbackUrl, StringComparison.OrdinalIgnoreCase))
            urlsToTry.Add(fallbackUrl);

        foreach (var url in urlsToTry)
        {
            var resolvedUri = ResolveAbsoluteUrl(url);
            try
            {
                using var response = await _httpClient.GetAsync(resolvedUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode) continue;

                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var fileStream = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    totalRead += bytesRead;

                    if (totalBytes > 0)
                    {
                        var pct = Math.Clamp((double)totalRead / totalBytes * 100.0, 0.0, 100.0);
                        progress?.Report(new UpdateProgress(totalRead, totalBytes, pct));
                    }
                    else
                    {
                        progress?.Report(new UpdateProgress(totalRead, -1, 0.0));
                    }
                }

                progress?.Report(new UpdateProgress(totalRead, totalBytes > 0 ? totalBytes : totalRead, 100.0));
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UpdateService] Error downloading from {resolvedUri}: {ex.Message}");
                try { if (File.Exists(targetFilePath)) File.Delete(targetFilePath); } catch { }
            }
        }

        return false;
    }

    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to open non-HTTPS or invalid URL.");
        }

        var safeUrl = uri.AbsoluteUri;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(safeUrl);
            Process.Start(psi);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var psi = new ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add(safeUrl);
            Process.Start(psi);
        }
        else
        {
            Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
        }
    }

    public Uri ResolveAbsoluteUrl(string url)
    {
        var baseUri = new Uri(_baseUrl.EndsWith("/") ? _baseUrl : _baseUrl + "/");
        var isLocalDevBase = baseUri.Scheme == Uri.UriSchemeHttp &&
                             (string.Equals(baseUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(baseUri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase));

        if (url.StartsWith("/") && !url.StartsWith("//", StringComparison.Ordinal))
        {
            var origin = new Uri(baseUri.GetLeftPart(UriPartial.Authority));
            return new Uri(origin, url);
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var absUri))
        {
            var isAllowedScheme = string.Equals(absUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                                  (isLocalDevBase && string.Equals(absUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
            var isAllowedHost = string.Equals(absUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
                                AllowedUpdateHosts.Contains(absUri.Host);

            if (!isAllowedScheme || !isAllowedHost)
            {
                throw new InvalidOperationException($"Untrusted update URL rejected: {absUri}");
            }

            return absUri;
        }

        return new Uri(baseUri, url);
    }

    public static string GetCurrentPlatformRID()
    {
        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return $"win-{arch}";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return $"linux-{arch}";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return $"osx-{arch}";
        return $"win-{arch}";
    }
}

public readonly record struct UpdateProgress(long DownloadedBytes, long TotalBytes, double Percentage);

public class UpdateCheckResult
{
    [JsonPropertyName("hasUpdate")]
    public bool HasUpdate { get; set; }

    [JsonPropertyName("latestVersion")]
    public string LatestVersion { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("fallbackUrl")]
    public string? FallbackUrl { get; set; }

    [JsonPropertyName("webSetupUrl")]
    public string? WebSetupUrl { get; set; }

    [JsonPropertyName("releaseNotes")]
    public string ReleaseNotes { get; set; } = string.Empty;

    [JsonPropertyName("mandatory")]
    public bool Mandatory { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }
}
