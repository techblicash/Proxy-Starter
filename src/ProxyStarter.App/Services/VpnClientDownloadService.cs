using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed record VpnClientEnsureResult(
    string ExecutablePath,
    bool WasDownloaded,
    string Source);

/// <summary>
/// Automatically discovers locally installed OpenConnect / OpenVPN Windows clients,
/// and if none is found, downloads and configures the official Windows client core
/// under <c>%LocalAppData%\ProxyStarter\runtime\vpn\</c>.
/// </summary>
public sealed class VpnClientDownloadService
{
    private const string OpenConnectGitLabJobsUrl =
        "https://gitlab.com/api/v4/projects/openconnect%2Fopenconnect/jobs?scope[]=success&per_page=100";

    private const string OpenConnectTagArtifactFallbackUrl64 =
        "https://gitlab.com/openconnect/openconnect/-/jobs/artifacts/v9.12/download?job=MinGW64/GnuTLS";

    private const string OpenConnectTagArtifactFallbackUrl32 =
        "https://gitlab.com/openconnect/openconnect/-/jobs/artifacts/v9.12/download?job=MinGW32/GnuTLS";

    private const string VpncScriptWinUrl =
        "https://gitlab.com/openconnect/vpnc-scripts/-/raw/master/vpnc-script-win.js";

    private readonly IHttpClientFactory _httpClientFactory;

    public VpnClientDownloadService(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public static string ManagedVpnRuntimeRoot =>
        Path.Combine(ProxyCorePath.UserRuntimeDirectory, "runtime", "vpn");

    public static string ManagedOpenConnectDirectory =>
        Path.Combine(ManagedVpnRuntimeRoot, "openconnect");

    public static string ManagedOpenVpnDirectory =>
        Path.Combine(ManagedVpnRuntimeRoot, "openvpn");

    public string? FindExistingClient(VpnProtocolType protocol, string? configuredPath = null)
    {
        if (VpnProtocols.UsesOpenConnect(protocol))
        {
            return FindClientExecutable(
                configuredPath,
                "openconnect.exe",
                GetOpenConnectSearchDirectories());
        }

        if (protocol == VpnProtocolType.OpenVpn)
        {
            return FindClientExecutable(
                configuredPath,
                "openvpn.exe",
                GetOpenVpnSearchDirectories());
        }

        return null;
    }

    public async Task<VpnClientEnsureResult> EnsureClientAvailableAsync(
        VpnProtocolType protocol,
        string? configuredPath = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var existing = FindExistingClient(protocol, configuredPath);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            onProgress?.Invoke($"Detected local VPN client: {existing}");
            if (VpnProtocols.UsesOpenConnect(protocol))
            {
                await EnsureVpncScriptBesideAsync(Path.GetDirectoryName(existing), onProgress, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new VpnClientEnsureResult(existing, WasDownloaded: false, Source: "Local");
        }

        if (VpnProtocols.UsesOpenConnect(protocol))
        {
            onProgress?.Invoke("OpenConnect client not found locally. Downloading and configuring OpenConnect core...");
            return await DownloadAndConfigureOpenConnectAsync(onProgress, cancellationToken).ConfigureAwait(false);
        }

        if (protocol == VpnProtocolType.OpenVpn)
        {
            onProgress?.Invoke("OpenVPN client not found locally. Downloading and configuring OpenVPN core...");
            return await DownloadAndConfigureOpenVpnAsync(onProgress, cancellationToken).ConfigureAwait(false);
        }

        throw new NotSupportedException($"Protocol {protocol} does not require an external VPN client core.");
    }

    private async Task<VpnClientEnsureResult> DownloadAndConfigureOpenConnectAsync(
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        var targetDir = ManagedOpenConnectDirectory;
        Directory.CreateDirectory(targetDir);

        var tempDir = Path.Combine(AppPaths.DataDirectory, "vpn-downloads", $"openconnect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        Exception? primaryError = null;
        try
        {
            var artifactUrls = await ResolveOpenConnectArtifactUrlsAsync(onProgress, cancellationToken).ConfigureAwait(false);
            foreach (var artifactUrl in artifactUrls)
            {
                try
                {
                    var archivePath = Path.Combine(tempDir, "openconnect-artifacts.zip");
                    TryDeleteFile(archivePath);
                    onProgress?.Invoke($"Downloading OpenConnect package from {artifactUrl} ...");
                    await DownloadFileWithFallbackAsync(artifactUrl, archivePath, cancellationToken).ConfigureAwait(false);

                    var extractDir = Path.Combine(tempDir, "extract");
                    if (Directory.Exists(extractDir))
                    {
                        Directory.Delete(extractDir, recursive: true);
                    }

                    ExtractZipSafely(archivePath, extractDir);

                    var installed = await InstallOpenConnectFromExtractedAsync(extractDir, targetDir, onProgress, cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(installed))
                    {
                        await EnsureVpncScriptBesideAsync(Path.GetDirectoryName(installed), onProgress, cancellationToken)
                            .ConfigureAwait(false);
                        onProgress?.Invoke($"OpenConnect core ready: {installed}");
                        return new VpnClientEnsureResult(installed, WasDownloaded: true, Source: artifactUrl);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    primaryError = ex;
                    CrashLogger.Log(ex, "VpnClientDownloadService: OpenConnect artifact attempt");
                    onProgress?.Invoke($"OpenConnect download source failed ({ex.Message}), trying next source...");
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }

        // Fallback: try winget silent install on Windows
        if (OperatingSystem.IsWindows())
        {
            onProgress?.Invoke("Trying Windows Package Manager (winget) to install OpenConnect...");
            var installedViaWinget = await TryWingetInstallAsync(
                new[] { "OpenConnect.OpenConnect", "OpenConnect.OpenConnect-GUI" },
                onProgress,
                cancellationToken).ConfigureAwait(false);

            if (installedViaWinget)
            {
                var found = FindExistingClient(VpnProtocolType.ArraySsl);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    await EnsureVpncScriptBesideAsync(Path.GetDirectoryName(found), onProgress, cancellationToken)
                        .ConfigureAwait(false);
                    onProgress?.Invoke($"OpenConnect installed via winget: {found}");
                    return new VpnClientEnsureResult(found, WasDownloaded: true, Source: "winget");
                }
            }
        }

        throw new InvalidOperationException(
            "Automatic OpenConnect download and configuration failed. " +
            "You can install OpenConnect manually or specify openconnect.exe path in the VPN profile.",
            primaryError);
    }

    private async Task<VpnClientEnsureResult> DownloadAndConfigureOpenVpnAsync(
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        var targetDir = ManagedOpenVpnDirectory;
        Directory.CreateDirectory(targetDir);

        var tempDir = Path.Combine(AppPaths.DataDirectory, "vpn-downloads", $"openvpn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        Exception? primaryError = null;
        try
        {
            var msiUrls = GetOpenVpnDownloadUrls(RuntimeInformation.OSArchitecture);
            foreach (var url in msiUrls)
            {
                try
                {
                    var msiPath = Path.Combine(tempDir, Path.GetFileName(new Uri(url).AbsolutePath));
                    TryDeleteFile(msiPath);
                    onProgress?.Invoke($"Downloading official OpenVPN MSI from {url} ...");
                    await DownloadFileWithFallbackAsync(url, msiPath, cancellationToken).ConfigureAwait(false);

                    onProgress?.Invoke("Extracting OpenVPN core into managed runtime directory...");
                    await ExtractOpenVpnMsiAsync(msiPath, targetDir, cancellationToken).ConfigureAwait(false);

                    var exe = SearchExecutableRecursively(targetDir, "openvpn.exe");
                    if (!string.IsNullOrWhiteSpace(exe))
                    {
                        onProgress?.Invoke($"OpenVPN core ready: {exe}");
                        return new VpnClientEnsureResult(exe, WasDownloaded: true, Source: url);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    primaryError = ex;
                    CrashLogger.Log(ex, "VpnClientDownloadService: OpenVPN MSI attempt");
                    onProgress?.Invoke($"OpenVPN download source failed ({ex.Message}), trying next source...");
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }

        if (OperatingSystem.IsWindows())
        {
            onProgress?.Invoke("Trying Windows Package Manager (winget) to install OpenVPN...");
            var installedViaWinget = await TryWingetInstallAsync(
                new[] { "OpenVPNTechnologies.OpenVPN" },
                onProgress,
                cancellationToken).ConfigureAwait(false);

            if (installedViaWinget)
            {
                var found = FindExistingClient(VpnProtocolType.OpenVpn);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    onProgress?.Invoke($"OpenVPN installed via winget: {found}");
                    return new VpnClientEnsureResult(found, WasDownloaded: true, Source: "winget");
                }
            }
        }

        throw new InvalidOperationException(
            "Automatic OpenVPN download and configuration failed. " +
            "You can install OpenVPN manually or specify openvpn.exe path in the VPN profile.",
            primaryError);
    }

    private async Task<List<string>> ResolveOpenConnectArtifactUrlsAsync(
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        var urls = new List<string>();
        var arch = RuntimeInformation.OSArchitecture;

        try
        {
            onProgress?.Invoke("Querying official OpenConnect GitLab CI Windows builds...");
            var json = await DownloadStringWithFallbackAsync(OpenConnectGitLabJobsUrl, cancellationToken)
                .ConfigureAwait(false);
            var jobId = SelectOpenConnectGitLabJob(json, arch);
            if (jobId.HasValue)
            {
                urls.Add($"https://gitlab.com/openconnect/openconnect/-/jobs/{jobId.Value}/artifacts/download");
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            CrashLogger.Log(ex, "VpnClientDownloadService: Query OpenConnect GitLab jobs");
        }

        urls.Add(arch == Architecture.X86
            ? OpenConnectTagArtifactFallbackUrl32
            : OpenConnectTagArtifactFallbackUrl64);

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<string?> InstallOpenConnectFromExtractedAsync(
        string extractDir,
        string targetDir,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        // Case 1: Archive directly contains openconnect.exe and DLLs.
        var directExe = SearchExecutableRecursively(extractDir, "openconnect.exe");
        if (!string.IsNullOrWhiteSpace(directExe))
        {
            var sourceDir = Path.GetDirectoryName(directExe)!;
            CopyDirectoryContents(sourceDir, targetDir);
            return SearchExecutableRecursively(targetDir, "openconnect.exe");
        }

        // Case 2: Archive contains the official NSIS installer openconnect-installer*.exe.
        var installer = Directory.EnumerateFiles(extractDir, "*openconnect*installer*.exe", SearchOption.AllDirectories)
                            .FirstOrDefault()
                        ?? Directory.EnumerateFiles(extractDir, "*.exe", SearchOption.AllDirectories)
                            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(installer) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        onProgress?.Invoke($"Configuring OpenConnect via silent installer ({Path.GetFileName(installer)})...");
        var startInfo = new ProcessStartInfo
        {
            FileName = installer,
            Arguments = BuildNsisSilentArgs(targetDir),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = extractDir
        };

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

        return SearchExecutableRecursively(targetDir, "openconnect.exe");
    }

    private static async Task ExtractOpenVpnMsiAsync(
        string msiPath,
        string targetDir,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Extracting OpenVPN MSI requires Windows.");
        }

        Directory.CreateDirectory(targetDir);
        var startInfo = new ProcessStartInfo
        {
            FileName = "msiexec.exe",
            Arguments = BuildMsiAdminExtractArguments(msiPath, targetDir),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to launch msiexec.exe.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"msiexec administrative extraction failed with exit code {process.ExitCode}.");
        }
    }

    private async Task EnsureVpncScriptBesideAsync(
        string? directory,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var scriptPath = Path.Combine(directory, "vpnc-script-win.js");
        if (File.Exists(scriptPath) || File.Exists(Path.Combine(directory, "vpnc-script.js")))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
            onProgress?.Invoke("Downloading official vpnc-script-win.js for OpenConnect split-tunneling...");
            await DownloadFileWithFallbackAsync(VpncScriptWinUrl, scriptPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            CrashLogger.Log(ex, "VpnClientDownloadService: Download vpnc-script-win.js");
        }
    }

    private static async Task<bool> TryWingetInstallAsync(
        IReadOnlyList<string> packageIds,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        foreach (var packageId in packageIds)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "winget.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                startInfo.ArgumentList.Add("install");
                startInfo.ArgumentList.Add("--id");
                startInfo.ArgumentList.Add(packageId);
                startInfo.ArgumentList.Add("--exact");
                startInfo.ArgumentList.Add("--silent");
                startInfo.ArgumentList.Add("--accept-source-agreements");
                startInfo.ArgumentList.Add("--accept-package-agreements");

                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    continue;
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (process.ExitCode == 0)
                {
                    return true;
                }

                onProgress?.Invoke($"winget install {packageId} exited with code {process.ExitCode}.");
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    internal static long? SelectOpenConnectGitLabJob(string jobsJson, Architecture arch)
    {
        if (string.IsNullOrWhiteSpace(jobsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(jobsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var preferredPrefix = arch == Architecture.X86 ? "mingw32" : "mingw64";
            long? bestJobId = null;
            var bestScore = 0;

            foreach (var job in doc.RootElement.EnumerateArray())
            {
                var name = job.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (!job.TryGetProperty("artifacts_file", out var artifactsEl)
                    || artifactsEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!job.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id))
                {
                    continue;
                }

                var lower = name.ToLowerInvariant();
                var score = 0;
                if (lower.Contains(preferredPrefix, StringComparison.Ordinal))
                {
                    score += 20;
                }
                else if (lower.Contains("mingw64", StringComparison.Ordinal))
                {
                    score += 10;
                }
                else if (lower.Contains("mingw32", StringComparison.Ordinal))
                {
                    score += 5;
                }
                else
                {
                    continue;
                }

                if (lower.Contains("gnutls", StringComparison.Ordinal))
                {
                    score += 5;
                }
                else if (lower.Contains("openssl", StringComparison.Ordinal))
                {
                    score += 3;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestJobId = id;
                }
            }

            return bestJobId;
        }
        catch
        {
            return null;
        }
    }

    internal static IReadOnlyList<string> GetOpenVpnDownloadUrls(Architecture arch)
    {
        var urls = new List<string>();
        switch (arch)
        {
            case Architecture.Arm64:
                urls.Add("https://build.openvpn.net/downloads/releases/latest/openvpn-latest-stable-arm64.msi");
                urls.Add("https://build.openvpn.net/downloads/releases/latest/openvpn-latest-stable-amd64.msi");
                break;
            case Architecture.X86:
                urls.Add("https://build.openvpn.net/downloads/releases/latest/openvpn-latest-stable-x86.msi");
                break;
            default:
                urls.Add("https://build.openvpn.net/downloads/releases/latest/openvpn-latest-stable-amd64.msi");
                break;
        }

        return urls;
    }

    internal static string BuildNsisSilentArgs(string targetDirectory)
    {
        // Per NSIS documentation, /D=<path> must be the last argument and must NOT be wrapped in quotes.
        var trimmed = targetDirectory.Trim().TrimEnd('\\', '/');
        return $"/S /D={trimmed}";
    }

    internal static string BuildMsiAdminExtractArguments(string msiPath, string targetDirectory)
    {
        var trimmedTarget = targetDirectory.Trim().TrimEnd('\\');
        return $"/a \"{msiPath}\" /qn TARGETDIR=\"{trimmedTarget}\"";
    }

    internal static string? FindClientExecutable(
        string? configuredPath,
        string executableName,
        IReadOnlyList<string> searchDirectories)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath.Trim()))
        {
            return configuredPath.Trim();
        }

        foreach (var dir in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            var direct = Path.Combine(dir, executableName);
            if (File.Exists(direct))
            {
                return direct;
            }

            var nested = SearchExecutableRecursively(dir, executableName);
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir, executableName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var fromRegistry = FindExecutableFromRegistry(executableName);
            if (!string.IsNullOrWhiteSpace(fromRegistry))
            {
                return fromRegistry;
            }
        }

        return null;
    }

    private static List<string> GetOpenConnectSearchDirectories()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new List<string>
        {
            ManagedOpenConnectDirectory,
            Path.Combine(AppPaths.RuntimeDirectory, "vpn", "openconnect"),
            Path.Combine(AppPaths.RuntimeDirectory, "vpn"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenConnect"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenConnect"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenConnect-GUI"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenConnect-GUI"),
            Path.Combine(localAppData, "Programs", "OpenConnect"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin"),
            Path.Combine(userProfile, "scoop", "shims")
        };
    }

    private static List<string> GetOpenVpnSearchDirectories()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new List<string>
        {
            ManagedOpenVpnDirectory,
            Path.Combine(AppPaths.RuntimeDirectory, "vpn", "openvpn"),
            Path.Combine(AppPaths.RuntimeDirectory, "vpn"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenVPN", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenVPN", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenVPN"),
            Path.Combine(localAppData, "Programs", "OpenVPN"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin"),
            Path.Combine(userProfile, "scoop", "shims")
        };
    }

    private static string? FindExecutableFromRegistry(string executableName)
    {
        try
        {
            var appPathSubKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{executableName}";
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var key = root.OpenSubKey(appPathSubKey);
                var value = key?.GetValue(null) as string;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var trimmed = value.Trim('"');
                    if (File.Exists(trimmed))
                    {
                        return trimmed;
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? SearchExecutableRecursively(string rootDirectory, string executableName)
    {
        try
        {
            return Directory.EnumerateFiles(rootDirectory, executableName, SearchOption.AllDirectories)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static void ExtractZipSafely(string archivePath, string extractDirectory)
    {
        Directory.CreateDirectory(extractDirectory);
        var fullExtractRoot = Path.GetFullPath(extractDirectory);
        if (!fullExtractRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullExtractRoot += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(extractDirectory, entry.FullName));
            if (!destinationPath.StartsWith(fullExtractRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry escapes extraction directory: {entry.FullName}");
            }

            var entryDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(entryDir))
            {
                Directory.CreateDirectory(entryDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    private static void CopyDirectoryContents(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, file);
            var target = Path.Combine(destinationDir, relative);
            var targetSubDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(targetSubDir))
            {
                Directory.CreateDirectory(targetSubDir);
            }

            File.Copy(file, target, overwrite: true);
        }
    }

    private async Task<string> DownloadStringWithFallbackAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var proxyClient = CreateClient("SubscriptionSystemProxy");
            using var response = await proxyClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            using var directClient = CreateClient("SubscriptionDirect");
            using var response = await directClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DownloadFileWithFallbackAsync(string url, string targetPath, CancellationToken cancellationToken)
    {
        try
        {
            using var proxyClient = CreateClient("SubscriptionSystemProxy");
            await DownloadFileAsync(proxyClient, url, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(targetPath);
            using var directClient = CreateClient("SubscriptionDirect");
            await DownloadFileAsync(directClient, url, targetPath, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DownloadFileAsync(HttpClient client, string url, string targetPath, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = File.Create(targetPath);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private HttpClient CreateClient(string clientName)
    {
        var client = _httpClientFactory.CreateClient(clientName);
        client.Timeout = TimeSpan.FromMinutes(5);
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProxyStarter", "1.2"));
        return client;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
