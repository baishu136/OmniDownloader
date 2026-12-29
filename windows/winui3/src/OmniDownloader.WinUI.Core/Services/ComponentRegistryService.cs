using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>组件仓库地址规范化结果。</summary>
public sealed record ComponentRepositoryUrl(string Url, string? FallbackUrl = null);

/// <summary>组件下载进度。</summary>
public readonly record struct ComponentDownloadProgress(long BytesReceived, long TotalBytes)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)BytesReceived / TotalBytes, 0, 1) : 0;
}

/// <summary>组件兼容性检查结果。</summary>
public sealed record ComponentCompatibilityResult(bool Compatible, string? Reason = null);

/// <summary>组件版本历史条目。</summary>
public sealed class ComponentVersionHistoryEntry
{
    public string Version { get; set; } = string.Empty;
    public string EntryPoint { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset InstalledAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>组件活动版本指针与可回滚历史文档（持久化于 components/&lt;id&gt;/active.json）。</summary>
public sealed class ComponentActiveState
{
    public string Id { get; set; } = string.Empty;
    public string ActiveVersion { get; set; } = string.Empty;
    public string ActiveEntryPoint { get; set; } = string.Empty;
    public List<ComponentVersionHistoryEntry> History { get; set; } = new();
}

/// <summary>组件回滚结果。</summary>
public sealed record ComponentRollbackResult(string Id, string FromVersion, string RolledBackToVersion, string EntryPoint);

/// <summary>
/// 组件仓库服务：registry.json 地址规范化、拉取缓存、关键词搜索、兼容性检查、SHA-256 事务暂存安装、版本回滚、中断恢复与本地导入。
/// 所有网络与文件系统操作均可注入（测试使用假 HttpMessageHandler 与临时目录）。
/// </summary>
public sealed class ComponentRegistryService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly string _componentsRoot;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, (DateTimeOffset At, ComponentRegistryDocument Doc)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public ComponentRegistryService(HttpClient? httpClient = null, string? componentsRoot = null, Func<DateTimeOffset>? clock = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _componentsRoot = componentsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OmniDownloader",
            "components");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        RecoverInterruptedInstalls();
    }

    public string ComponentsRoot => _componentsRoot;

    // ---------------- 地址规范化 ----------------

    /// <summary>
    /// 规范化用户输入的仓库地址：owner/repo、https://github.com/owner/repo、https://.../registry.json。
    /// 仅允许 https（本地调试放行 http://localhost 与 http://127.0.0.1）。
    /// </summary>
    public static bool TryNormalizeRepositoryUrl(string? input, out ComponentRepositoryUrl result, out string? error)
    {
        return TryNormalizeRepositoryUrl(input, out result, out error, out _);
    }

    /// <summary>
    /// 同上，并返回稳定数字错误码（3001 地址无效，0 表示成功）。
    /// </summary>
    public static bool TryNormalizeRepositoryUrl(string? input, out ComponentRepositoryUrl result, out string? error, out int errorCode)
    {
        result = new ComponentRepositoryUrl(string.Empty);
        error = null;
        errorCode = 0;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = LocalizationService.Instance.T("请输入仓库地址");
            errorCode = OmniErrorCode.RepositoryUrlInvalid;
            return false;
        }

        // 1) owner/repo
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            var parts = text.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && IsSlug(parts[0]) && IsSlug(parts[1]))
            {
                result = GithubRawUrls(parts[0], parts[1]);
                return true;
            }
            error = LocalizationService.Instance.T("无法识别，请输入 owner/repo 或完整的 registry.json 地址");
            errorCode = OmniErrorCode.RepositoryUrlInvalid;
            return false;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            error = LocalizationService.Instance.T("地址格式无效");
            errorCode = OmniErrorCode.RepositoryUrlInvalid;
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        bool localOk = host is "localhost" or "127.0.0.1";
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && localOk))
        {
            error = LocalizationService.Instance.T("仅允许 https:// 地址（本地调试可用 http://localhost 或 http://127.0.0.1）");
            errorCode = OmniErrorCode.RepositoryUrlInvalid;
            return false;
        }

        // 2) https://github.com/owner/repo（可带 .git 或 /tree/branch）
        if (host is "github.com" or "www.github.com")
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                var owner = segments[0];
                var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segments[1][..^4] : segments[1];
                if (IsSlug(owner) && IsSlug(repo))
                {
                    result = GithubRawUrls(owner, repo);
                    return true;
                }
            }
            error = LocalizationService.Instance.T("GitHub 仓库地址应形如 https://github.com/owner/repo");
            errorCode = OmniErrorCode.RepositoryUrlInvalid;
            return false;
        }

        // 3) 直接填写的 registry.json 完整地址
        if (!uri.AbsolutePath.EndsWith("registry.json", StringComparison.OrdinalIgnoreCase))
        {
            // 允许仓库根地址：自动补 /registry.json
            var normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/registry.json";
            result = new ComponentRepositoryUrl(normalized);
            return true;
        }

        result = new ComponentRepositoryUrl(uri.AbsoluteUri);
        return true;

        static bool IsSlug(string value) =>
            value.Length is > 0 and <= 64 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');
    }

    private static ComponentRepositoryUrl GithubRawUrls(string owner, string repo) => new(
        $"https://raw.githubusercontent.com/{owner}/{repo}/main/registry.json",
        $"https://raw.githubusercontent.com/{owner}/{repo}/master/registry.json");

    // ---------------- 拉取与缓存 ----------------

    public async Task<ComponentRegistryDocument> FetchRegistryAsync(
        ComponentRepositoryEntry repository,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var key = repository.Url;
        if (!forceRefresh && _cache.TryGetValue(key, out var cached) && _clock() - cached.At < CacheTtl)
        {
            return cached.Doc;
        }

        var doc = await FetchDocumentAsync(repository.Url, ct).ConfigureAwait(false);
        _cache[key] = (_clock(), doc);
        return doc;
    }

    private async Task<ComponentRegistryDocument> FetchDocumentAsync(string url, CancellationToken ct)
    {
        var (body, status) = await GetStringAsync(url, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound && url.Contains("/main/", StringComparison.OrdinalIgnoreCase))
        {
            var fallback = url.Replace("/main/", "/master/", StringComparison.OrdinalIgnoreCase);
            (body, status) = await GetStringAsync(fallback, ct).ConfigureAwait(false);
        }
        if (status == HttpStatusCode.NotFound)
        {
            throw new OmniCodedException(OmniErrorCode.RepositoryManifestMissing, LocalizationService.Instance.T("组件仓库清单不存在 (404)"));
        }
        if (body is null)
        {
            throw new OmniCodedException(OmniErrorCode.RepositoryFetchFailed, LocalizationService.Instance.T("组件仓库清单拉取失败"));
        }

        ComponentRegistryDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<ComponentRegistryDocument>(body, JsonOptions);
        }
        catch (Exception ex)
        {
            throw new OmniCodedException(OmniErrorCode.RepositoryManifestInvalid, LocalizationService.Instance.T("组件仓库清单不是合法 JSON：%s", ex.Message), ex);
        }
        if (doc is null || doc.SchemaVersion != 1)
        {
            throw new OmniCodedException(OmniErrorCode.RepositoryManifestInvalid, LocalizationService.Instance.T("组件仓库清单 schemaVersion 必须为 1"));
        }
        doc.Components ??= new();
        return doc;
    }

    private async Task<(string? Body, HttpStatusCode Status)> GetStringAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return (null, HttpStatusCode.NotFound);
        if (!response.IsSuccessStatusCode) return (null, response.StatusCode);
        return (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), response.StatusCode);
    }

    public void InvalidateCache(string? url = null)
    {
        if (string.IsNullOrWhiteSpace(url)) _cache.Clear();
        else _cache.Remove(url);
    }

    // ---------------- 搜索与状态 ----------------

    /// <summary>按仓库与关键词过滤组件（关键词不区分大小写匹配 name/description/id/kind）。</summary>
    public static IReadOnlyList<ComponentMarketplaceEntry> Search(
        IEnumerable<(ComponentRepositoryEntry Repository, ComponentRegistryDocument Document)> sources,
        string? repositoryId,
        string? keyword,
        IReadOnlyList<CustomComponentEntry> installed)
    {
        var filterRepo = string.IsNullOrWhiteSpace(repositoryId)
            || string.Equals(repositoryId, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : repositoryId;
        var term = (keyword ?? string.Empty).Trim();

        var results = new List<ComponentMarketplaceEntry>();
        foreach (var (repo, doc) in sources)
        {
            if (filterRepo is not null && !string.Equals(repo.Id, filterRepo, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var item in doc.Components)
            {
                if (term.Length > 0 && !Matches(item, term)) continue;
                var (state, version) = ResolveState(item, installed);
                results.Add(new ComponentMarketplaceEntry
                {
                    Item = item,
                    Repository = repo,
                    State = state,
                    InstalledVersion = version
                });
            }
        }
        return results
            .OrderByDescending(e => e.IsOfficial)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static bool Matches(ComponentRegistryItem item, string term) =>
        item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
        || item.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
        || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
        || item.Kind.Contains(term, StringComparison.OrdinalIgnoreCase);

    /// <summary>判定组件安装状态：未安装 / 已安装 / 可更新 / 不可获取（占位项）。</summary>
    public static (ComponentInstallState State, string InstalledVersion) ResolveState(
        ComponentRegistryItem item, IReadOnlyList<CustomComponentEntry> installed)
    {
        var existing = installed.FirstOrDefault(c =>
            string.Equals(c.Id, item.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.PackageId, item.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var installedVersion = existing.Version;
            if (!string.IsNullOrWhiteSpace(installedVersion) && CompareVersions(item.Version, installedVersion) > 0)
            {
                return (ComponentInstallState.UpdateAvailable, installedVersion);
            }
            return (ComponentInstallState.Installed, installedVersion);
        }
        return item.IsDownloadable
            ? (ComponentInstallState.NotInstalled, string.Empty)
            : (ComponentInstallState.Unavailable, string.Empty);
    }

    /// <summary>版本比较：按点分隔的数字段逐段比较，非数字段退化为字符串比较。</summary>
    public static int CompareVersions(string? left, string? right)
    {
        var a = SplitVersion(left);
        var b = SplitVersion(right);
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            var av = i < a.Count ? a[i] : "0";
            var bv = i < b.Count ? b[i] : "0";
            if (long.TryParse(av, out var an) && long.TryParse(bv, out var bn))
            {
                if (an != bn) return an.CompareTo(bn);
                continue;
            }
            var cmp = string.Compare(av, bv, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
        }
        return 0;

        static List<string> SplitVersion(string? value) =>
            (value ?? string.Empty).Trim().TrimStart('v', 'V')
                .Split(new[] { '.', '-', '+' }, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    // ---------------- 安装、兼容性检查、事务回滚与中断恢复 ----------------

    /// <summary>检查组件与当前宿主版本及 CPU 架构的兼容性。</summary>
    public static ComponentCompatibilityResult CheckCompatibility(
        ComponentRegistryItem item,
        string hostAppVersion = "1.7.65",
        string hostArch = "win-x64")
    {
        if (!string.IsNullOrWhiteSpace(item.MinAppVersion)
            && CompareVersions(hostAppVersion, item.MinAppVersion) < 0)
        {
            return new ComponentCompatibilityResult(
                false,
                LocalizationService.Instance.T("组件要求应用版本 >= %s（当前 %s）", item.MinAppVersion, hostAppVersion));
        }

        var arch = (item.Arch ?? "any").Trim().ToLowerInvariant();
        var host = (hostArch ?? "win-x64").Trim().ToLowerInvariant();
        if (arch.Length > 0 && arch != "any" && arch != host)
        {
            return new ComponentCompatibilityResult(
                false,
                LocalizationService.Instance.T("组件架构 %s 与当前系统架构 %s 不兼容", item.Arch ?? string.Empty, hostArch ?? string.Empty));
        }

        return new ComponentCompatibilityResult(true);
    }

    public string ResolveInstallRoot(string id, string version) =>
        Path.Combine(_componentsRoot, SanitizeSegment(id), SanitizeSegment(version));

    private string ResolveActivePointerPath(string id) =>
        Path.Combine(_componentsRoot, SanitizeSegment(id), "active.json");

    /// <summary>启动或安装前恢复异常中断的切换事务（优先从 .replace-* 恢复缺失版本目录，再清理残留 .staging-* 与 .replace-*）。</summary>
    public int RecoverInterruptedInstalls()
    {
        if (!Directory.Exists(_componentsRoot)) return 0;
        var cleaned = 0;
        IEnumerable<string> compDirs;
        try
        {
            compDirs = Directory.EnumerateDirectories(_componentsRoot);
        }
        catch (Exception)
        {
            return 0;
        }
        foreach (var compDir in compDirs)
        {
            try
            {
                // 1. 先检查 .replace-__<version>__<guid> 备份目录：若对应版本目录在切换崩溃中丢失，则原子恢复
                foreach (var bak in Directory.EnumerateDirectories(compDir, ".replace-*"))
                {
                    var name = Path.GetFileName(bak);
                    var parts = name.Split("__", StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        var origVerDir = Path.Combine(compDir, parts[1]);
                        if (!Directory.Exists(origVerDir))
                        {
                            try
                            {
                                Directory.Move(bak, origVerDir);
                                cleaned++;
                                continue;
                            }
                            catch { }
                        }
                    }
                    try { Directory.Delete(bak, recursive: true); cleaned++; } catch { }
                }
                // 2. 清理全部残留 .staging-* 暂存目录
                foreach (var sub in Directory.EnumerateDirectories(compDir, ".staging-*"))
                {
                    try
                    {
                        Directory.Delete(sub, recursive: true);
                        cleaned++;
                    }
                    catch { }
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return cleaned;
    }

    public ComponentActiveState? GetComponentVersionHistory(string id)
    {
        var path = ResolveActivePointerPath(id);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ComponentActiveState>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>将已安装组件原子回滚至上一个或指定的历史版本（要求目标版本入口文件完整存在）。</summary>
    public ComponentRollbackResult RollbackComponent(string id, string? targetVersion = null)
    {
        var state = GetComponentVersionHistory(id)
            ?? throw new OmniCodedException(OmniErrorCode.ComponentUnavailable, LocalizationService.Instance.T("该组件暂无可回滚的历史版本"));

        ComponentVersionHistoryEntry? candidate = null;
        for (var i = state.History.Count - 1; i >= 0; i--)
        {
            var h = state.History[i];
            if (!string.IsNullOrWhiteSpace(targetVersion))
            {
                if (string.Equals(h.Version, targetVersion, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = h;
                    break;
                }
            }
            else if (!string.Equals(h.Version, state.ActiveVersion, StringComparison.OrdinalIgnoreCase))
            {
                candidate = h;
                break;
            }
        }

        if (candidate is null || string.IsNullOrWhiteSpace(candidate.EntryPoint) || !File.Exists(candidate.EntryPoint))
        {
            throw new OmniCodedException(OmniErrorCode.ComponentEntryMissing, LocalizationService.Instance.T("未找到可恢复的历史版本文件"));
        }

        var prevVersion = state.ActiveVersion;
        state.ActiveVersion = candidate.Version;
        state.ActiveEntryPoint = candidate.EntryPoint;
        WriteActivePointerAtomic(id, state);
        return new ComponentRollbackResult(id, prevVersion, candidate.Version, candidate.EntryPoint);
    }

    private void RecordCommittedVersion(ComponentRegistryItem item, string installedEntry)
    {
        var state = GetComponentVersionHistory(item.Id) ?? new ComponentActiveState { Id = item.Id };
        state.History.RemoveAll(h => string.Equals(h.Version, item.Version, StringComparison.OrdinalIgnoreCase));
        state.History.Add(new ComponentVersionHistoryEntry
        {
            Version = item.Version,
            EntryPoint = installedEntry,
            Sha256 = item.Sha256.Trim().ToLowerInvariant(),
            InstalledAtUtc = _clock()
        });
        if (state.History.Count > 5)
        {
            var evicted = state.History.Take(state.History.Count - 5).ToList();
            state.History.RemoveRange(0, state.History.Count - 5);
            var activeEntryDir = Path.GetDirectoryName(installedEntry) ?? string.Empty;
            var keptDirs = new HashSet<string>(
                state.History.Select(h => Path.GetDirectoryName(h.EntryPoint) ?? string.Empty),
                StringComparer.OrdinalIgnoreCase);
            foreach (var old in evicted)
            {
                var oldDir = Path.GetDirectoryName(old.EntryPoint);
                if (!string.IsNullOrWhiteSpace(oldDir)
                    && !string.Equals(oldDir, activeEntryDir, StringComparison.OrdinalIgnoreCase)
                    && !keptDirs.Contains(oldDir)
                    && Directory.Exists(oldDir))
                {
                    try { Directory.Delete(oldDir, recursive: true); } catch { }
                }
            }
        }
        state.ActiveVersion = item.Version;
        state.ActiveEntryPoint = installedEntry;
        WriteActivePointerAtomic(item.Id, state);
    }

    private void WriteActivePointerAtomic(string id, ComponentActiveState state)
    {
        var pointerPath = ResolveActivePointerPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(pointerPath)!);
        var tmp = pointerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, pointerPath, overwrite: true);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    /// <summary>
    /// 事务性下载并安装组件：兼容性检查 -> 独立暂存目录下载与 SHA-256 校验 -> 解压与入口健康检查 -> 原子切换至不可变版本目录与活动指针。
    /// 任何一步校验失败均立即清理暂存目录，绝不破坏已安装的旧活动版本。
    /// </summary>
    public async Task<string> DownloadAndInstallAsync(
        ComponentRegistryItem item,
        IProgress<ComponentDownloadProgress>? progress = null,
        CancellationToken ct = default,
        string? hostAppVersion = null,
        string? hostArch = null)
    {
        if (!item.IsDownloadable)
        {
            throw new OmniCodedException(OmniErrorCode.ComponentUnavailable, LocalizationService.Instance.T("该组件当前不可下载（占位或缺少 sha256/urls）"));
        }

        var compat = CheckCompatibility(item, hostAppVersion ?? "1.7.65", hostArch ?? "win-x64");
        if (!compat.Compatible)
        {
            throw new OmniCodedException(OmniErrorCode.ComponentUnavailable, compat.Reason ?? LocalizationService.Instance.T("组件与当前环境不兼容"));
        }

        var compDir = Path.Combine(_componentsRoot, SanitizeSegment(item.Id));
        var baseTargetRoot = ResolveInstallRoot(item.Id, item.Version);
        // 若同版本目录已存在，改落内容寻址不可变目录 <version>__<sha8>，绝不覆盖或删除可能被运行中进程占用的旧版本目录
        var shaPrefix = item.Sha256.Trim().Length >= 8 ? item.Sha256.Trim()[..8].ToLowerInvariant() : Guid.NewGuid().ToString("N")[..8];
        var targetRoot = Directory.Exists(baseTargetRoot)
            ? Path.Combine(compDir, $"{SanitizeSegment(item.Version)}__{shaPrefix}")
            : baseTargetRoot;
        Directory.CreateDirectory(compDir);
        string? installedEntry = null;
        Exception? lastError = null;

        foreach (var url in item.Urls)
        {
            ct.ThrowIfCancellationRequested();
            var stageRoot = Path.Combine(compDir, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageRoot);
            var temp = Path.Combine(stageRoot, ".download-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await DownloadWithHashAsync(url, temp, item.Sha256, item.SizeBytes, progress, ct).ConfigureAwait(false);
                var stagedEntry = await ExtractAsync(temp, url, item, stageRoot, ct).ConfigureAwait(false);
                if (stagedEntry is null)
                {
                    throw new OmniCodedException(OmniErrorCode.ComponentEntryMissing, LocalizationService.Instance.T("组件包内未找到入口文件：%s", item.EntryPoint));
                }

                // 原子切换暂存目录至版本目录，保留同组件其它历史版本目录供回滚与运行中任务使用
                var relEntry = Path.GetRelativePath(stageRoot, stagedEntry);
                if (Directory.Exists(targetRoot))
                {
                    var targetLeaf = Path.GetFileName(targetRoot);
                    var oldBackup = Path.Combine(compDir, $".replace-__{targetLeaf}__{Guid.NewGuid():N}");
                    Directory.Move(targetRoot, oldBackup);
                    try
                    {
                        Directory.Move(stageRoot, targetRoot);
                    }
                    catch
                    {
                        if (!Directory.Exists(targetRoot) && Directory.Exists(oldBackup)) Directory.Move(oldBackup, targetRoot);
                        throw;
                    }
                    finally
                    {
                        try { if (Directory.Exists(oldBackup)) Directory.Delete(oldBackup, recursive: true); } catch { }
                    }
                }
                else
                {
                    Directory.Move(stageRoot, targetRoot);
                }

                installedEntry = Path.Combine(targetRoot, relEntry);
                RecordCommittedVersion(item, installedEntry);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                TryDelete(temp);
            }
            finally
            {
                try { if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, recursive: true); } catch { }
            }
        }

        if (installedEntry is null)
        {
            throw lastError is not null
                ? new OmniCodedException(
                    lastError is OmniCodedException coded ? coded.NumericCode : OmniErrorCode.ComponentDownloadFailed,
                    LocalizationService.Instance.T("组件下载或校验失败：%s", lastError.Message),
                    lastError)
                : new OmniCodedException(OmniErrorCode.ComponentEntryMissing, LocalizationService.Instance.T("组件包内未找到入口文件：%s", item.EntryPoint));
        }
        return installedEntry;
    }

    private async Task DownloadWithHashAsync(
        string url, string tempPath, string expectedSha256, long expectedSize,
        IProgress<ComponentDownloadProgress>? progress, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new OmniCodedException(OmniErrorCode.ComponentDownloadFailed, LocalizationService.Instance.T("仅允许 https:// 下载地址"));
        }
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? expectedSize;
        using var sha = SHA256.Create();
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (var output = File.Create(tempPath))
        {
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    received += read;
                    progress?.Report(new ComponentDownloadProgress(received, total));
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        }
        var actual = Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
        {
            TryDelete(tempPath);
            throw new OmniCodedException(OmniErrorCode.ComponentHashMismatch, LocalizationService.Instance.T("SHA-256 校验失败，已拒绝安装"));
        }
    }

    private static async Task<string?> ExtractAsync(string tempPath, string url, ComponentRegistryItem item, string targetRoot, CancellationToken ct)
    {
        var extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
        var targetFull = EnsureTrailingSeparator(Path.GetFullPath(targetRoot));
        if (extension is ".zip" or ".whl")
        {
            using var archive = System.IO.Compression.ZipFile.OpenRead(tempPath);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (IsDirectoryEntry(entry)) continue;
                var dest = ResolveContainedPath(targetFull, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
            TryDelete(tempPath);
        }
        else
        {
            var fileName = string.IsNullOrWhiteSpace(item.EntryPoint)
                ? Path.GetFileName(new Uri(url).AbsolutePath)
                : item.EntryPoint.Replace('/', Path.DirectorySeparatorChar);
            // registry.json 可能被投毒：entryPoint 为 "../../evil.exe" 或 "C:\\..." 时不得逃逸安装目录。
            var dest = ResolveContainedPath(targetFull, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(tempPath, dest, overwrite: true);
            if (string.IsNullOrWhiteSpace(item.EntryPoint)) return dest;
        }

        var entryPath = ResolveContainedPath(targetFull, item.EntryPoint ?? string.Empty);
        return string.IsNullOrWhiteSpace(item.EntryPoint) || File.Exists(entryPath) ? entryPath : null;
    }

    /// <summary>本地导入：把 zip 解压到 components/local/&lt;id&gt; 或复制单文件，返回安装目录与入口路径。</summary>
    public async Task<(string Directory, string EntryPoint)> ImportLocalPackageAsync(
        string sourceFile, string id, CancellationToken ct = default)
    {
        var source = Path.GetFullPath(sourceFile);
        if (!File.Exists(source))
        {
            throw new OmniCodedException(OmniErrorCode.ComponentImportFailed, LocalizationService.Instance.T("找不到本地组件文件"), new FileNotFoundException(LocalizationService.Instance.T("找不到本地组件文件"), source));
        }
        var target = Path.Combine(_componentsRoot, "local", SanitizeSegment(id));
        Directory.CreateDirectory(target);

        if (string.Equals(Path.GetExtension(source), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var archive = System.IO.Compression.ZipFile.OpenRead(source);
                var targetFull = EnsureTrailingSeparator(Path.GetFullPath(target));
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsDirectoryEntry(entry)) continue;
                    var dest = ResolveContainedPath(targetFull, entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (OmniCodedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new OmniCodedException(OmniErrorCode.ComponentImportFailed, LocalizationService.Instance.T("本地组件包解压失败：%s", ex.Message), ex);
            }
            await Task.CompletedTask.ConfigureAwait(false);
            var first = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).FirstOrDefault() ?? target;
            return (target, first);
        }

        var destFile = Path.Combine(target, Path.GetFileName(source));
        try
        {
            File.Copy(source, destFile, overwrite: true);
        }
        catch (Exception ex)
        {
            throw new OmniCodedException(OmniErrorCode.ComponentImportFailed, LocalizationService.Instance.T("本地组件文件复制失败：%s", ex.Message), ex);
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return (target, destFile);
    }

    public async Task<byte[]?> TryLoadIconAsync(string iconUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(iconUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        try
        {
            return await _http.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((value ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        // "." / ".." / 含连续 ".." / 以 "." 结尾 的段名一律回退，避免 ResolveInstallRoot("..", "..") 逃逸组件根目录。
        return IsUnsafeSegment(clean) ? "component" : clean;
    }

    /// <summary>判断单个路径段是否可用于拼接目录（阻止相对回溯与以点结尾的异常段名）。</summary>
    internal static bool IsUnsafeSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return true;
        var value = segment.Trim();
        if (value is "." or "..") return true;
        if (value.Contains("..", StringComparison.Ordinal)) return true;
        return value.EndsWith('.');
    }

    /// <summary>把包内相对路径解析为 rootFull 内的绝对路径，越界立即抛 InvalidDataException。</summary>
    internal static string ResolveContainedPath(string rootFull, string? relative)
    {
        var root = EnsureTrailingSeparator(Path.GetFullPath(rootFull));
        var candidate = (relative ?? string.Empty).Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(root, candidate));
        }
        catch (Exception error)
        {
            throw new OmniCodedException(OmniErrorCode.ComponentPathEscape, LocalizationService.Instance.T("压缩包包含非法路径：%s", relative ?? string.Empty), error);
        }

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new OmniCodedException(OmniErrorCode.ComponentPathEscape, LocalizationService.Instance.T("压缩包包含越界路径：%s", relative ?? string.Empty));
        }

        return full;
    }

    /// <summary>ZIP 目录项判定：兼容 Windows 压缩工具生成的反斜杠结尾目录项。</summary>
    internal static bool IsDirectoryEntry(System.IO.Compression.ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name)
        || entry.FullName.EndsWith('/')
        || entry.FullName.EndsWith('\\');

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
}
