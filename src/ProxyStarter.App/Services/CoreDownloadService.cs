using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyStarter.App.Services;

public sealed class CoreDownloadService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly CoreController _coreController;

    public CoreDownloadService(IHttpClientFactory httpClientFactory, CoreController coreController)
    {
        _httpClientFactory = httpClientFactory;
        _coreController = coreController;
    }

    public async Task<CoreDownloadResult> DownloadAsync(CoreDefinition core, CancellationToken cancellationToken = default)
    {
        var release = await GetLatestReleaseAsync(core, cancellationToken).ConfigureAwait(false);
        var arch = GetTargetArchitecture();
        var asset = SelectAsset(core, release.Assets, arch);
        var targetPath = ProxyCorePath.ResolveDownloadTarget(core.RelativeExecutablePath);
        var targetDirectory = Path.GetDirectoryName(targetPath) ?? AppPaths.RuntimeDirectory;
        Directory.CreateDirectory(targetDirectory);

        var tempDirectory = Path.Combine(AppPaths.DataDirectory, "core-downloads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var archivePath = Path.Combine(tempDirectory, Path.GetFileName(asset.Name));
            await DownloadFileWithFallbackAsync(asset.DownloadUrl, archivePath, cancellationToken).ConfigureAwait(false);

            await VerifyChecksumIfAvailableAsync(release.Assets, asset, archivePath, cancellationToken).ConfigureAwait(false);

            var extractedExecutable = ExtractExecutable(core, archivePath, tempDirectory);
            await ReplaceExecutableSafelyAsync(extractedExecutable, targetPath, cancellationToken).ConfigureAwait(false);

            return new CoreDownloadResult(core, release.Version, asset.Name, targetPath);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, recursive: true);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "CoreDownloadService: cleanup");
            }
        }
    }

    private async Task ReplaceExecutableSafelyAsync(
        string sourceExecutable,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var stagedPath = $"{targetPath}.{Guid.NewGuid():N}.new";
        var wasRunning = _coreController.IsRunning;

        File.Copy(sourceExecutable, stagedPath, overwrite: true);
        try
        {
            if (wasRunning)
            {
                await _coreController.StopAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(stagedPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(stagedPath);
            throw;
        }
        finally
        {
            if (wasRunning && !_coreController.IsRunning)
            {
                try
                {
                    await _coreController.StartAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "CoreDownloadService: Restart core after update");
                }
            }
        }
    }

    private async Task<GitHubRelease> GetLatestReleaseAsync(CoreDefinition core, CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{core.Repository}/releases/latest";
        var json = await DownloadStringWithFallbackAsync(url, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var version = root.TryGetProperty("tag_name", out var tagElement)
            ? tagElement.GetString() ?? "latest"
            : "latest";

        if (!root.TryGetProperty("assets", out var assetsElement) || assetsElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"No release assets found for {core.DisplayName}.");
        }

        var assets = new List<GitHubAsset>();
        foreach (var item in assetsElement.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
            var downloadUrl = item.TryGetProperty("browser_download_url", out var urlElement) ? urlElement.GetString() : null;
            var digest = item.TryGetProperty("digest", out var digestElement) ? digestElement.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(downloadUrl))
            {
                assets.Add(new GitHubAsset(name, downloadUrl, digest));
            }
        }

        return new GitHubRelease(version, assets);
    }

    private async Task VerifyChecksumIfAvailableAsync(
        IReadOnlyList<GitHubAsset> assets,
        GitHubAsset targetAsset,
        string localArchivePath,
        CancellationToken cancellationToken)
    {
        var expectedSha256 = ExtractSha256FromDigest(targetAsset.Digest);

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            var checksumAsset = assets.FirstOrDefault(asset =>
                asset.Name.Equals($"{targetAsset.Name}.sha256", StringComparison.OrdinalIgnoreCase)
                || asset.Name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase)
                || asset.Name.Contains("sha256", StringComparison.OrdinalIgnoreCase));

            if (checksumAsset is not null)
            {
                try
                {
                    var checksumText = await DownloadStringWithFallbackAsync(checksumAsset.DownloadUrl, cancellationToken)
                        .ConfigureAwait(false);
                    expectedSha256 = ParseExpectedSha256(checksumText, targetAsset.Name);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    CrashLogger.Log(ex, "CoreDownloadService: Fetch checksum");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return;
        }

        await using var stream = File.OpenRead(localArchivePath);
        var actualHash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actualSha256 = Convert.ToHexString(actualHash);
        if (!actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA256 checksum mismatch for {targetAsset.Name}. Expected {expectedSha256}, got {actualSha256}.");
        }
    }

    internal static string? ExtractSha256FromDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var hex = digest[prefix.Length..].Trim();
            return hex.Length == 64 ? hex : null;
        }

        return null;
    }

    internal static string? ParseExpectedSha256(string checksumContent, string assetName)
    {
        if (string.IsNullOrWhiteSpace(checksumContent))
        {
            return null;
        }

        foreach (var rawLine in checksumContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].Length != 64 || !IsHex(parts[0]))
            {
                continue;
            }

            if (parts.Length == 1)
            {
                return parts[0];
            }

            var fileName = parts[^1].TrimStart('*');
            if (fileName.Equals(assetName, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(fileName).Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }

        return null;
    }

    private static bool IsHex(string value)
    {
        foreach (var ch in value)
        {
            var valid = (ch >= '0' && ch <= '9')
                        || (ch >= 'a' && ch <= 'f')
                        || (ch >= 'A' && ch <= 'F');
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    private static string GetTargetArchitecture()
    {
        return RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "windows-arm64",
            Architecture.X86 => "windows-386",
            _ => "windows-amd64"
        };
    }

    private static GitHubAsset SelectAsset(CoreDefinition core, IReadOnlyList<GitHubAsset> assets, string arch)
    {
        var candidates = assets
            .Select(asset => new
            {
                Asset = asset,
                Score = ScoreAsset(core, asset.Name, arch)
            })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Asset.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 0 && !arch.Equals("windows-amd64", StringComparison.Ordinal))
        {
            candidates = assets
                .Select(asset => new
                {
                    Asset = asset,
                    Score = ScoreAsset(core, asset.Name, "windows-amd64")
                })
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score)
                .ThenBy(item => item.Asset.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException($"No {arch} asset found for {core.DisplayName}.");
        }

        return candidates[0].Asset;
    }

    private static int ScoreAsset(CoreDefinition core, string assetName, string arch)
    {
        var name = assetName.ToLowerInvariant();
        if (core.CoreType == "mihomo")
        {
            if (!name.Contains(arch, StringComparison.Ordinal)
                || (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)))
            {
                return 0;
            }

            var score = 10;
            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                score += 5;
            }
            if (name.Contains("compatible", StringComparison.Ordinal))
            {
                score += 20;
            }
            if (name.Contains("-v1", StringComparison.Ordinal))
            {
                score += 10;
            }
            if (name.Contains("go12", StringComparison.Ordinal))
            {
                score -= 1;
            }

            return score;
        }

        if (core.CoreType == "sing-box")
        {
            if (!name.Contains(arch, StringComparison.Ordinal)
                || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            return name.Contains("legacy", StringComparison.Ordinal) ? 5 : 10;
        }

        return 0;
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

    private static string ExtractExecutable(CoreDefinition core, string archivePath, string tempDirectory)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var extractDirectory = Path.Combine(tempDirectory, "extract");
            Directory.CreateDirectory(extractDirectory);
            var fullExtractRoot = Path.GetFullPath(extractDirectory);
            if (!fullExtractRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                fullExtractRoot += Path.DirectorySeparatorChar;
            }

            using (var archive = ZipFile.OpenRead(archivePath))
            {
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

            var executable = Directory.EnumerateFiles(extractDirectory, core.ExecutableName, SearchOption.AllDirectories)
                .FirstOrDefault()
                ?? Directory.EnumerateFiles(extractDirectory, "*.exe", SearchOption.AllDirectories)
                    .FirstOrDefault(file => Path.GetFileName(file).Contains(core.CoreType.Split('-')[0], StringComparison.OrdinalIgnoreCase))
                ?? Directory.EnumerateFiles(extractDirectory, "*.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();

            if (executable is null)
            {
                throw new InvalidOperationException($"{core.ExecutableName} not found in downloaded archive.");
            }

            return executable;
        }

        if (archivePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var executablePath = Path.Combine(tempDirectory, core.ExecutableName);
            using var input = File.OpenRead(archivePath);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = File.Create(executablePath);
            gzip.CopyTo(output);
            return executablePath;
        }

        if (archivePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return archivePath;
        }

        throw new InvalidOperationException($"Unsupported archive type: {Path.GetFileName(archivePath)}");
    }

    private HttpClient CreateClient(string clientName)
    {
        var client = _httpClientFactory.CreateClient(clientName);
        client.Timeout = TimeSpan.FromMinutes(5);
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProxyStarter", "1.1"));
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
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

    private sealed record GitHubRelease(string Version, IReadOnlyList<GitHubAsset> Assets);

    private sealed record GitHubAsset(string Name, string DownloadUrl, string? Digest);
}
