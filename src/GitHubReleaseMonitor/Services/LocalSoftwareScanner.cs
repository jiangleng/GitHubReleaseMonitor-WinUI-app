using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GitHubReleaseMonitor.Models;
using Microsoft.Win32;

namespace GitHubReleaseMonitor.Services;

/// <summary>
/// 扫描本机已安装的程序、常见程序目录与用户指定目录，识别对应的 GitHub 仓库和本地版本。
/// 直接证据（Git remote、Electron app-update.yml、package.json、注册表 URL、README 链接）优先；
/// 无法直连的软件按名称调用 GitHub 仓库搜索进行匹配。
/// </summary>
public sealed class LocalSoftwareScanner
{
    private readonly GitHubService _github;

    public LocalSoftwareScanner(GitHubService github) => _github = github;

    /// <summary>可选 GitHub API 地址（用于搜索匹配与 Release 校验）。</summary>
    public string? ApiBaseUrl { get; set; }

    private const int MaxSearchQueries = 15;
    private const int MaxPendingCandidates = 80;
    private const int MaxReleaseVerifications = 12;
    private const int MaxReadmeBytes = 128 * 1024;
    private const int MaxVisitedDirectoriesPerRoot = 4000;

    private sealed record PendingCandidate(string Name, string Version, string SourcePath, string Evidence, bool Prefer, string Company = "");

    private sealed record DirectHit(string Owner, string Repo, string Version, string Evidence);

    private sealed record ExeInfo(string Name, string Version, string Company = "");

    private static readonly Regex AppDataGithubIdRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9_-]*\.github\.([A-Za-z0-9-]+)\.([A-Za-z0-9._-]+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private List<(string Owner, string Repo, string DirName)>? _appDataGithubIds;

    private static readonly (RegistryHive Hive, RegistryView View, string SubKey)[] UninstallRoots =
    {
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    };

    private static readonly Regex GitHubUrlRegex = new(
        @"github\.com[/:]([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KbNameRegex = new(@"^KB\d{5,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VersionNumberRegex = new(@"\b\d+(?:\.\d+)*\b", RegexOptions.Compiled);

    private static readonly Regex VersionRegex = new(@"\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.]+)?", RegexOptions.Compiled);

    private static readonly string[] ExcludedPublisherPrefixes =
    {
        "Microsoft", "Windows", "Intel", "NVIDIA", "AMD", "Realtek", "Apple", "Google",
    };

    private static readonly string[] ExcludedNameKeywords =
    {
        "Update for", "Security Update", "Hotfix", "Service Pack", "Redistributable", "Runtime", "SDK", "Driver",
        "Language Pack", "Visual C++", ".NET", "DirectX", "Hosting Bundle", "Click-to-Run", "Patch",
        "Extension", "Component", "Plug-in", "Plugin for", "Add-in", "Templates", "Windows ", "WinRT",
        "Diagnostic", "Support Assistant",
    };

    private static readonly HashSet<string> NameStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "portable", "setup", "installer", "install", "desktop", "client", "release", "releases",
        "windows", "win", "win32", "win64", "x64", "x86", "amd64", "app", "application",
    };

    private static readonly HashSet<string> ExeNoiseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "install", "installer", "unins000", "unins001", "update", "updater", "squirrel",
        "crashpad_handler", "notification_helper", "elevation_service", "createdump", "chrome_proxy",
        "vcredist_x64", "vcredist_x86", "vc_redist.x64", "vc_redist.x86", "7za", "zstd", "ffmpeg", "ffprobe",
        "download", "elevate", "uninstall", "maintenancetool",
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".svn", ".hg", ".vs", ".idea", ".vscode", ".venv", "venv", "env",
        "obj", "bin", "packages", "target", "TestResults", "__pycache__", "dist", "build", "out",
        ".next", ".nuxt", "vendor", "third_party", "third-party",
    };

    private static readonly HashSet<string> ReservedOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "topics", "sponsors", "features", "marketplace", "settings", "login", "apps", "orgs",
        "collections", "trending", "explore", "issues", "pulls", "notifications", "new", "about",
        "pricing", "enterprise", "security", "customer-stories", "readme", "github",
    };

    private static readonly HashSet<string> ReservedRepos = new(StringComparer.OrdinalIgnoreCase)
    {
        "issues", "pulls", "releases", "actions", "sponsors", "marketplace", "apps", "features",
        "settings", "login", "signup", "notifications", "explore", "topics", "trending", "about",
    };

    /// <summary>执行一次完整扫描。</summary>
    public async Task<ScanResult> ScanAsync(
        ScanOptions options,
        string? token,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        var result = new ScanResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<PendingCandidate>();

        void Emit(ScanCandidate candidate)
        {
            if (!GitHubService.TryParseRepo($"{candidate.Owner}/{candidate.Repo}", out var owner, out var repo))
                return;
            var full = $"{owner}/{repo}";
            if (!seen.Add(full)) return;
            candidate.Owner = owner;
            candidate.Repo = repo;
            candidate.Name = CleanDisplayName(candidate.Name);
            if (candidate.Name.Length == 0) candidate.Name = repo;
            candidate.LocalVersion = CleanVersion(candidate.LocalVersion);
            result.Candidates.Add(candidate);
        }

        void AddPending(string name, string version, string sourcePath, string evidence, bool prefer, string company = "")
        {
            var clean = CleanDisplayName(name);
            if (clean.Length < 2 || IsExcludedName(clean, null)) return;
            if (pending.Count >= MaxPendingCandidates) return;
            var key = NormalizeName(clean) + "|" + CleanVersion(version);
            if (pending.Any(p => NormalizeName(p.Name) + "|" + CleanVersion(p.Version) == key)) return;
            pending.Add(new PendingCandidate(clean, CleanVersion(version), sourcePath ?? "", evidence, prefer,
                CleanDisplayName(company)));
        }

        await Task.Run(() =>
        {
            if (options.ScanInstalledPrograms)
            {
                progress?.Report("正在扫描已安装程序...");
                try
                {
                    ScanInstalledPrograms(Emit, AddPending, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"扫描已安装程序失败：{ex.Message}");
                }
            }

            if (options.ScanCommonProgramDirs)
            {
                progress?.Report("正在扫描常见程序目录...");
                try
                {
                    ScanCommonProgramDirs(Emit, AddPending, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"扫描常见程序目录失败：{ex.Message}");
                }
            }

            if (options.ScanCustomDirectories && options.CustomDirectories.Count > 0)
            {
                progress?.Report("正在扫描自定义目录...");
                try
                {
                    ScanCustomDirectories(options, Emit, AddPending, result, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"扫描自定义目录失败：{ex.Message}");
                }
            }
        }, ct).ConfigureAwait(false);

        if (options.UseGitHubSearch && pending.Count > 0)
        {
            await SearchPendingAsync(pending, token, progress, result, seen, ct).ConfigureAwait(false);
        }

        result.Candidates.Sort((a, b) =>
        {
            var c = a.Confidence.CompareTo(b.Confidence);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });

        return result;
    }

    // ── 已添加项目的本地版本同步 ─────────────────────────────────

    /// <summary>检测一个已添加项目在本机已安装软件中的当前版本。</summary>
    public sealed record LocalVersionInfo(string RepoFullName, string Version, string SourcePath, string Evidence);

    private const int LocalScanCacheMinutes = 10;

    private sealed class LocalScanCacheEntry
    {
        public string Version { get; set; } = "";
        public string SourcePath { get; set; } = "";
        public string Evidence { get; set; } = "";
        public bool Found { get; set; }
        public DateTimeOffset ScannedAt { get; set; }
    }

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string CacheKey(string owner, string repo) => $"{owner}/{repo}".Trim().ToLowerInvariant();

    private static Dictionary<string, LocalScanCacheEntry> LoadScanCache()
    {
        var map = new Dictionary<string, LocalScanCacheEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(AppPaths.LocalScanCacheFile)) return map;
            var json = File.ReadAllText(AppPaths.LocalScanCacheFile);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, LocalScanCacheEntry>>(json, CacheJsonOptions);
            if (loaded is null) return map;
            foreach (var (key, entry) in loaded)
            {
                if (entry is null || string.IsNullOrWhiteSpace(key)) continue;
                map[key] = entry;
            }
        }
        catch (Exception)
        {
            // 缓存损坏或不可读时忽略，回退到全盘扫描
        }
        return map;
    }

    private static void SaveScanCache(Dictionary<string, LocalScanCacheEntry> cache)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var temp = AppPaths.LocalScanCacheFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(cache, CacheJsonOptions));
            File.Move(temp, AppPaths.LocalScanCacheFile, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存本地扫描缓存失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 为已添加的项目检测本机已安装版本（不调用 GitHub 搜索）。
    /// 优先读取导入时保存的本地路径（快速、可覆盖便携软件），
    /// 其次使用 10 分钟内的扫描缓存；缓存未命中或过期时再扫描注册表已安装程序与常见程序目录。
    /// forceRefresh 为 true 时忽略扫描缓存（仍优先使用已保存的本地路径）。
    /// </summary>
    public async Task<Dictionary<string, LocalVersionInfo>> DetectTrackedVersionsAsync(
        IReadOnlyList<ProjectConfig> projects,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, LocalVersionInfo>(StringComparer.OrdinalIgnoreCase);
        var byRepo = new Dictionary<string, ProjectConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
        {
            if (p is null || !GitHubService.TryParseRepo($"{p.Owner}/{p.Repo}", out var owner, out var repo)) continue;
            byRepo[$"{owner}/{repo}"] = p;
        }
        if (byRepo.Count == 0) return result;

        // 即使强制刷新单个项目，也要保留其他项目的缓存条目，避免手动重扫把整份缓存清空
        var cache = LoadScanCache();
        var now = DateTimeOffset.UtcNow;
        var maxAge = TimeSpan.FromMinutes(LocalScanCacheMinutes);
        var cachedHits = 0;

        void Consider(ProjectConfig project, string? version, string sourcePath, string evidence, bool direct)
        {
            var clean = CleanVersion(version);
            if (clean.Length == 0) return;
            var key = $"{project.Owner}/{project.Repo}";
            var info = new LocalVersionInfo(key, clean, sourcePath ?? "", evidence ?? "");
            if (!result.TryGetValue(key, out var old) || VersionComparer.Compare(clean, old.Version) > 0)
            {
                if (direct || old is null) result[key] = info;
                else if (old is not null && VersionComparer.Compare(clean, old.Version) > 0) result[key] = info;
            }
        }

        // 1) 先用保存的本地路径直接读取版本（不扫描全盘）
        var remaining = new List<ProjectConfig>();
        foreach (var p in byRepo.Values)
        {
            ct.ThrowIfCancellationRequested();
            var savedPath = NormalizeDirectory(p.LocalSourcePath);
            if (savedPath.Length > 0 && Directory.Exists(savedPath))
            {
                var version = ProbeLocalVersion(savedPath, ct);
                if (version.Length > 0)
                {
                    Consider(p, version, savedPath, "已保存的本地安装路径", direct: true);
                    continue;
                }
            }
            remaining.Add(p);
        }
        if (remaining.Count == 0) return result;

        // 2) 再查 10 分钟内的扫描缓存：命中的项目本次不再全盘扫描
        var needScan = new List<ProjectConfig>();
        foreach (var p in remaining)
        {
            var key = CacheKey(p.Owner, p.Repo);
            if (!forceRefresh && cache.TryGetValue(key, out var entry) &&
                now >= entry.ScannedAt && now - entry.ScannedAt <= maxAge)
            {
                if (entry.Found && VersionComparer.IsValid(entry.Version))
                {
                    // 缓存里若带安装路径，先快速探测该路径，确保文件已更新时能读到最新版本
                    var liveVersion = "";
                    var livePath = NormalizeDirectory(entry.SourcePath);
                    if (livePath.Length > 0 && Directory.Exists(livePath))
                        liveVersion = ProbeLocalVersion(livePath, ct);
                    var version = liveVersion.Length > 0 ? liveVersion : CleanVersion(entry.Version);
                    var evidence = liveVersion.Length > 0 ? "缓存路径探测" : entry.Evidence;
                    Consider(p, version, livePath.Length > 0 ? livePath : entry.SourcePath, evidence, direct: true);
                    cachedHits++;
                    continue;
                }
                if (!entry.Found)
                {
                    cachedHits++;
                    continue;
                }
            }
            needScan.Add(p);
        }
        if (needScan.Count == 0)
        {
            AppLog.Info($"本地版本检测: 全部来自本地路径或缓存（缓存命中 {cachedHits} 项）");
            return result;
        }

        // 3) 回退扫描：注册表已安装程序 + 常见程序目录（仅识别，不联网）
        var remainingByRepo = new Dictionary<string, ProjectConfig>(StringComparer.OrdinalIgnoreCase);
        var remainingByName = new Dictionary<string, ProjectConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in needScan)
        {
            if (GitHubService.TryParseRepo($"{p.Owner}/{p.Repo}", out var owner, out var repo))
                remainingByRepo[$"{owner}/{repo}"] = p;
        }
        foreach (var group in needScan
                     .GroupBy(p => NormalizeName(p.Name), StringComparer.OrdinalIgnoreCase))
        {
            var list = group.ToList();
            if (group.Key.Length > 0 && list.Count == 1) remainingByName[group.Key] = list[0];
        }

        var pendingMatches = new Dictionary<string, List<LocalVersionInfo>>(StringComparer.OrdinalIgnoreCase);
        var directMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void EmitDirect(ScanCandidate candidate)
        {
            var key = $"{candidate.Owner}/{candidate.Repo}";
            if (!remainingByRepo.ContainsKey(key)) return;
            directMatched.Add(key);
            Consider(remainingByRepo[key], candidate.LocalVersion, candidate.SourcePath, candidate.Evidence, direct: true);
        }

        void AddPending(string name, string version, string sourcePath, string evidence, bool prefer, string company = "")
        {
            var norm = NormalizeName(name);
            if (norm.Length == 0 || !remainingByName.TryGetValue(norm, out var project)) return;
            var cleanVersion = CleanVersion(version);
            if (cleanVersion.Length == 0 && !string.IsNullOrWhiteSpace(sourcePath) && Directory.Exists(sourcePath))
                cleanVersion = ProbeLocalVersion(sourcePath, ct);
            if (cleanVersion.Length == 0) return;
            var key = $"{project.Owner}/{project.Repo}";
            if (!pendingMatches.TryGetValue(key, out var list))
            {
                list = new List<LocalVersionInfo>();
                pendingMatches[key] = list;
            }
            list.Add(new LocalVersionInfo(key, cleanVersion, sourcePath ?? "", evidence ?? ""));
        }

        await Task.Run(() =>
        {
            try { ScanInstalledPrograms(EmitDirect, AddPending, ct); }
            catch (OperationCanceledException) { throw; }
            catch { /* 扫描失败不影响检查流程 */ }
            try { ScanCommonProgramDirs(EmitDirect, AddPending, ct); }
            catch (OperationCanceledException) { throw; }
            catch { /* 扫描失败不影响检查流程 */ }
        }, ct).ConfigureAwait(false);

        // 名称匹配仅在项目没有直接命中仓库证据时作为兜底，并取最高版本
        foreach (var kv in pendingMatches)
        {
            if (directMatched.Contains(kv.Key) || result.ContainsKey(kv.Key)) continue;
            var best = kv.Value
                .OrderByDescending(v => v.Version, Comparer<string>.Create((a, b) => VersionComparer.Compare(a, b)))
                .ThenByDescending(v => string.IsNullOrWhiteSpace(v.SourcePath) ? 0 : 1)
                .First();
            result[kv.Key] = best;
        }

        // 4) 写回本次扫描项目的缓存（未匹配的写负缓存），其余项目的缓存保持不变
        var scanTime = DateTimeOffset.UtcNow;
        foreach (var p in needScan)
        {
            var key = CacheKey(p.Owner, p.Repo);
            var repoKey = $"{p.Owner}/{p.Repo}";
            if (result.TryGetValue(repoKey, out var hit))
            {
                cache[key] = new LocalScanCacheEntry
                {
                    Found = true,
                    Version = hit.Version,
                    SourcePath = hit.SourcePath,
                    Evidence = hit.Evidence,
                    ScannedAt = scanTime,
                };
            }
            else
            {
                cache[key] = new LocalScanCacheEntry { Found = false, ScannedAt = scanTime };
            }
        }
        SaveScanCache(cache);
        AppLog.Info($"本地版本检测: 扫描 {needScan.Count} 个项目，缓存命中 {cachedHits} 项，匹配 {result.Count} 项（缓存 {AppPaths.LocalScanCacheFile}）");
        return result;
    }

    /// <summary>从本地安装目录读取当前安装的版本（优先 Electron/package.json，再回退 exe 文件版本）。</summary>
    private static string ProbeLocalVersion(string dir, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(dir)) return "";
            ct.ThrowIfCancellationRequested();
            var candidates = new[]
            {
                TryReadPackageJsonVersion(Path.Combine(dir, "resources", "app", "package.json")),
                TryReadPackageJsonVersion(Path.Combine(dir, "package.json")),
                TryReadElectronInfo(dir, ct)?.Version,
                TryReadExeFromDirectory(dir, 2, ct)?.Version,
            };
            foreach (var candidate in candidates)
            {
                var clean = CleanVersion(candidate);
                if (clean.Length == 0) continue;
                // Electron 项目的 package.json 有时写入 0.0.0 占位版本，此时继续回退到 exe 版本
                if (clean is "0.0.0" or "0.0.0.0") continue;
                return clean;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 忽略无法读取的目录
        }
        return "";
    }

    // ── GitHub 搜索匹配待识别软件 ─────────────────────────────────────

    private async Task SearchPendingAsync(
        List<PendingCandidate> pending,
        string? token,
        IProgress<string>? progress,
        ScanResult result,
        HashSet<string> seen,
        CancellationToken ct)
    {
        var searchedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = pending.OrderByDescending(p => p.Prefer).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var total = 0;
        var consecutiveErrors = 0;
        var releaseBudget = new[] { MaxReleaseVerifications };

        foreach (var item in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var target = NormalizeName(item.Name);
            if (target.Length < 2) continue;
            if (!searchedNames.Add(target)) continue;

            var query = BuildSearchQuery(item.Name);
            if (query.Length == 0) continue;

            if (total >= MaxSearchQueries)
            {
                result.Warnings.Add($"GitHub 搜索次数达到上限（{MaxSearchQueries} 次），其余 {Math.Max(0, ordered.Count - total)} 个未识别软件未进行搜索匹配。");
                break;
            }

            total++;
            progress?.Report($"正在通过 GitHub 搜索匹配（{total}/{Math.Min(MaxSearchQueries, ordered.Count)}）：{item.Name} ...");

            var response = await _github.SearchRepositoriesAsync(query, token, 10, ct, ApiBaseUrl).ConfigureAwait(false);
            if (response.Error is not null)
            {
                consecutiveErrors++;
                if (!result.Warnings.Contains(response.Error)) result.Warnings.Add(response.Error);
                if (consecutiveErrors >= 2)
                {
                    result.Warnings.Add("连续搜索失败，已停止 GitHub 搜索匹配。");
                    break;
                }
                continue;
            }
            consecutiveErrors = 0;

            var (best, exact, ambiguous, versionVerified) = await PickBestAsync(item, response.Items, token, releaseBudget, ct)
                .ConfigureAwait(false);
            if (best is null) continue;
            if (!seen.Add(best.FullName)) continue;

            string evidence;
            if (ambiguous)
                evidence = "GitHub 搜索（存在多个相近仓库，请核对）";
            else if (exact)
                evidence = "GitHub 搜索（名称/厂商完全匹配）";
            else if (versionVerified)
                evidence = "GitHub 搜索（名称相近且版本一致）";
            else
                evidence = "GitHub 搜索（名称相近，请核对）";
            var trusted = (exact || versionVerified) && !ambiguous;

            result.Candidates.Add(new ScanCandidate
            {
                Name = item.Name,
                Owner = best.Owner,
                Repo = best.Repo,
                LocalVersion = CleanVersion(item.Version),
                Evidence = evidence + " · " + item.Evidence,
                SourcePath = item.SourcePath,
                Confidence = trusted ? ScanConfidence.Medium : ScanConfidence.Low,
                IsSelected = trusted,
            });
        }
    }

    private static List<(RepoSearchItem Item, int Score, bool Exact, bool VersionVerified)> ScoreRepoCandidates(
        string name, string company, IReadOnlyList<RepoSearchItem> items)
    {
        var target = NormalizeName(name);
        var companyKey = NormalizeName(company);
        var now = DateTimeOffset.UtcNow;
        var scored = new List<(RepoSearchItem Item, int Score, bool Exact, bool VersionVerified)>();
        if (target.Length < 2) return scored;

        foreach (var item in items)
        {
            var repoKey = NormalizeName(item.Repo);
            if (repoKey.Length < 2) continue;

            var exactName = repoKey == target;
            var exactCompany = companyKey.Length >= 3 && repoKey == companyKey;
            var partialName = !exactName && repoKey.Length >= 3 &&
                (repoKey.Contains(target, StringComparison.Ordinal) || target.Contains(repoKey, StringComparison.Ordinal));
            var partialCompany = !exactCompany && companyKey.Length >= 3 &&
                (repoKey.Contains(companyKey, StringComparison.Ordinal) || companyKey.Contains(repoKey, StringComparison.Ordinal));
            if (!exactName && !exactCompany && !partialName && !partialCompany) continue;

            var score = exactName ? 120 : exactCompany ? 125 : 40;
            if (partialCompany && !partialName) score += 10;
            if (item.Archived) score -= 200;
            if (item.Fork) score -= 60;
            if (item.PushedAt is { } pushed && pushed > now.AddMonths(-18)) score += 10;
            score += Math.Min(item.Stargazers, 5000) / 500;
            scored.Add((item, score, exactName || exactCompany, false));
        }

        scored.Sort((a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : b.Item.Stargazers.CompareTo(a.Item.Stargazers);
        });
        return scored;
    }

    private static bool IsAmbiguous(List<(RepoSearchItem Item, int Score, bool Exact, bool VersionVerified)> scored)
        => scored.Count > 1 && scored[1].Score >= scored[0].Score - 15 && scored[1].Score >= 40;

    private async Task<(RepoSearchItem? Best, bool Exact, bool Ambiguous, bool VersionVerified)> PickBestAsync(
        PendingCandidate pending,
        IReadOnlyList<RepoSearchItem> items,
        string? token,
        int[] releaseBudget,
        CancellationToken ct)
    {
        var scored = ScoreRepoCandidates(pending.Name, pending.Company, items);
        if (scored.Count == 0) return (null, false, false, false);

        var localVersion = CleanVersion(pending.Version);
        var needVerify = (IsAmbiguous(scored) || !scored[0].Exact || scored[0].Item.Archived || scored[0].Item.Fork) &&
                         localVersion.Length > 0 && releaseBudget[0] > 0;
        if (needVerify)
        {
            var verifyCount = Math.Min(3, scored.Count);
            for (var i = 0; i < verifyCount && releaseBudget[0] > 0; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (repo, score, exact, _) = scored[i];
                releaseBudget[0]--;
                var latest = await _github
                    .FetchLatestReleaseAsync(repo.Owner, repo.Repo, includePrerelease: true, etag: null, token, ct, ApiBaseUrl)
                    .ConfigureAwait(false);
                if (latest.Error is not null || latest.Release is null) continue;
                var delta = VersionMatchDelta(latest.Release.TagName, localVersion);
                if (delta == 0) continue;
                var verified = delta >= 140;
                scored[i] = (repo, score + delta, exact, verified);
            }
            scored.Sort((a, b) =>
            {
                var c = b.Score.CompareTo(a.Score);
                return c != 0 ? c : b.Item.Stargazers.CompareTo(a.Item.Stargazers);
            });
        }

        var best = scored[0];
        var ambiguous = IsAmbiguous(scored);
        return (best.Item, best.Exact, ambiguous, best.VersionVerified);
    }

    /// <summary>比较候选仓库最新版本与本地版本，返回评分修正值。</summary>
    private static int VersionMatchDelta(string? latestTag, string localVersion)
    {
        var latest = CleanVersion(latestTag ?? "");
        if (latest.Length == 0 || !VersionComparer.IsValid(latest) || !VersionComparer.IsValid(localVersion)) return 0;

        var cmp = VersionComparer.Compare(latest, localVersion);
        var latestMajor = MajorOf(latest);
        var localMajor = MajorOf(localVersion);
        if (cmp == 0) return 140;
        if (cmp > 0) return latestMajor == localMajor ? 70 : 20;
        return latestMajor == localMajor ? -20 : -140;
    }

    private static int MajorOf(string version)
    {
        var text = version.TrimStart('v', 'V');
        var dot = text.IndexOf('.');
        var head = dot >= 0 ? text[..dot] : text;
        var dash = head.IndexOf('-');
        if (dash >= 0) head = head[..dash];
        return int.TryParse(head, out var n) ? n : -1;
    }

    private static string BuildSearchQuery(string name)
    {
        var text = VersionNumberRegex.Replace(name, " ");
        text = Regex.Replace(text, @"[^A-Za-z0-9 ._\-]+", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length == 0) return "";
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3);
        return string.Join(' ', words) + " in:name";
    }

    // ── 扫描来源 1：已安装程序（注册表 Uninstall） ─────────────────────

    private void ScanInstalledPrograms(Action<ScanCandidate> emit, Action<string, string, string, string, bool, string> addPending, CancellationToken ct)
    {
        foreach (var root in UninstallRoots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(root.Hive, root.View);
                using var uninstall = baseKey.OpenSubKey(root.SubKey);
                if (uninstall is null) continue;

                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var key = uninstall.OpenSubKey(subName);
                        if (key is null) continue;

                        var displayName = (key.GetValue("DisplayName") as string)?.Trim();
                        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length < 2) continue;
                        if (Convert.ToInt32(key.GetValue("SystemComponent") ?? 0) == 1) continue;
                        if (!string.IsNullOrWhiteSpace(key.GetValue("ParentKeyName") as string)) continue;

                        var releaseType = (key.GetValue("ReleaseType") as string) ?? "";
                        if (releaseType.Contains("Update", StringComparison.OrdinalIgnoreCase) ||
                            releaseType.Contains("Hotfix", StringComparison.OrdinalIgnoreCase) ||
                            releaseType.Contains("Security", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var publisher = (key.GetValue("Publisher") as string)?.Trim() ?? "";
                        if (IsExcludedName(displayName, publisher)) continue;

                        var version = (key.GetValue("DisplayVersion") as string)?.Trim() ?? "";
                        var installLocation = NormalizeDirectory((key.GetValue("InstallLocation") as string) ?? "");
                        var urlInfo = (key.GetValue("URLInfoAbout") as string) ?? "";
                        var urlUpdate = (key.GetValue("URLUpdateInfo") as string) ?? "";

                        DirectHit? hit = null;
                        if (TryParseGithubUrl(urlInfo, out var uo, out var ur))
                            hit = new DirectHit(uo, ur, version, "注册表 URLInfoAbout 指向 GitHub");
                        else if (TryParseGithubUrl(urlUpdate, out uo, out ur))
                            hit = new DirectHit(uo, ur, version, "注册表 URLUpdateInfo 指向 GitHub");

                        if (hit is null && Directory.Exists(installLocation))
                        {
                            hit = TryReadElectronInfo(installLocation, ct)
                                  ?? TryReadPackageJsonRepo(installLocation, ct)
                                  ?? TryReadGitRemote(installLocation, ct)
                                  ?? TryReadAppDataIdentifier(displayName);
                            if (hit is null)
                            {
                                var readmeHit = TryFindReadmeGithubRepo(installLocation, displayName, ct);
                                if (readmeHit is not null)
                                {
                                    hit = readmeHit;
                                }
                            }

                            if (hit is not null && string.IsNullOrWhiteSpace(hit.Version))
                            {
                                var exeVersion = TryReadExeFromDirectory(installLocation, 2, ct)?.Version;
                                if (!string.IsNullOrWhiteSpace(exeVersion))
                                    hit = hit with { Version = exeVersion };
                            }
                        }

                        if (hit is not null)
                        {
                            if (string.IsNullOrWhiteSpace(hit.Version)) hit = hit with { Version = version };
                            emit(new ScanCandidate
                            {
                                Name = displayName,
                                Owner = hit.Owner,
                                Repo = hit.Repo,
                                LocalVersion = hit.Version,
                                Evidence = hit.Evidence,
                                SourcePath = installLocation,
                                Confidence = hit.Evidence.Contains("README", StringComparison.Ordinal) && !IsNameMatch(hit.Owner, hit.Repo, displayName)
                                    ? ScanConfidence.Medium
                                    : ScanConfidence.High,
                                IsSelected = true,
                            });
                        }
                        else
                        {
                            var company = Directory.Exists(installLocation)
                                ? TryReadExeFromDirectory(installLocation, 2, ct)?.Company ?? ""
                                : "";
                            addPending(displayName, version, installLocation, "已安装程序（注册表）", installLocation.Length > 0, company);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // 单个注册表项损坏或无权访问时跳过
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 某个注册表视图无法打开时继续
            }
        }
    }

    // ── 扫描来源 2：常见程序目录 ─────────────────────────────────────

    private void ScanCommonProgramDirs(Action<ScanCandidate> emit, Action<string, string, string, string, bool, string> addPending, CancellationToken ct)
    {
        var roots = new List<string>();
        AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddIfExists(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"));

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string[] children;
            try
            {
                children = Directory.GetDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (var dir in children)
            {
                ct.ThrowIfCancellationRequested();
                var dirName = Path.GetFileName(dir);
                if (dirName.Length == 0 || dirName.StartsWith('.')) continue;
                if (IsExcludedName(dirName, null)) continue;

                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch
                {
                    continue;
                }

                try
                {
                    var directHit = TryReadElectronInfo(dir, ct)
                                    ?? TryReadPackageJsonRepo(dir, ct)
                                    ?? TryReadGitRemote(dir, ct)
                                    ?? TryReadAppDataIdentifier(dirName);
                    var readmeHit = directHit is null ? TryFindReadmeGithubRepo(dir, dirName, ct) : null;
                    var hit = directHit ?? readmeHit;
                    if (hit is not null)
                    {
                        var version = hit.Version;
                        if (string.IsNullOrWhiteSpace(version))
                            version = TryReadExeFromDirectory(dir, 2, ct)?.Version ?? "";
                        var isReadmeMismatch = readmeHit is not null && !IsNameMatch(hit.Owner, hit.Repo, dirName);
                        emit(new ScanCandidate
                        {
                            Name = dirName,
                            Owner = hit.Owner,
                            Repo = hit.Repo,
                            LocalVersion = version,
                            Evidence = hit.Evidence,
                            SourcePath = dir,
                            Confidence = isReadmeMismatch ? ScanConfidence.Medium : ScanConfidence.High,
                            IsSelected = true,
                        });
                    }
                    else
                    {
                        var exe = TryReadExeFromDirectory(dir, 2, ct);
                        var name = !string.IsNullOrWhiteSpace(exe?.Name) ? exe!.Name : dirName;
                        addPending(name, exe?.Version ?? "", dir, "常见程序目录", true, exe?.Company ?? "");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 忽略无权限或解析失败的目录
                }
            }
        }
    }

    // ── 扫描来源 3：自定义目录 ───────────────────────────────────────

    private void ScanCustomDirectories(
        ScanOptions options,
        Action<ScanCandidate> emit,
        Action<string, string, string, string, bool, string> addPending,
        ScanResult result,
        CancellationToken ct)
    {
        foreach (var root in options.CustomDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                result.Warnings.Add($"目录不存在：{root}");
                continue;
            }

            var visited = 0;
            var truncated = false;

            void Walk(string dir, int depth)
            {
                if (truncated) return;
                ct.ThrowIfCancellationRequested();
                if (++visited > MaxVisitedDirectoriesPerRoot)
                {
                    truncated = true;
                    return;
                }

                var dirName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (dirName.Length == 0) dirName = dir;

                try
                {
                    var gitHit = TryReadGitRemote(dir, ct);
                    if (gitHit is not null)
                    {
                        emit(new ScanCandidate
                        {
                            Name = dirName,
                            Owner = gitHit.Owner,
                            Repo = gitHit.Repo,
                            LocalVersion = gitHit.Version,
                            Evidence = gitHit.Evidence,
                            SourcePath = dir,
                            Confidence = ScanConfidence.High,
                            IsSelected = true,
                        });
                    }
                    else
                    {
                        var directHit = TryReadElectronInfo(dir, ct)
                                        ?? TryReadPackageJsonRepo(dir, ct)
                                        ?? TryReadAppDataIdentifier(dirName);
                        var readmeHit = directHit is null ? TryFindReadmeGithubRepo(dir, dirName, ct) : null;
                        var hit = directHit ?? readmeHit;
                        if (hit is not null)
                        {
                            var match = IsNameMatch(hit.Owner, hit.Repo, dirName);
                            var version = hit.Version;
                            if (string.IsNullOrWhiteSpace(version))
                                version = TryReadExeFromDirectory(dir, 1, ct)?.Version ?? "";
                            var isReadmeMismatch = readmeHit is not null && !match;
                            emit(new ScanCandidate
                            {
                                Name = dirName,
                                Owner = hit.Owner,
                                Repo = hit.Repo,
                                LocalVersion = version,
                                Evidence = hit.Evidence,
                                SourcePath = dir,
                                Confidence = isReadmeMismatch ? ScanConfidence.Medium : ScanConfidence.High,
                                IsSelected = !isReadmeMismatch,
                            });
                        }
                        else
                        {
                            var exe = ReadTopLevelExe(dir, ct);
                            if (exe is not null)
                                addPending(exe.Name, exe.Version, dir, "自定义目录中的可执行文件", false, exe.Company);
                        }
                    }

                    if (depth + 1 >= options.MaxDepth) return;

                    string[] children;
                    try
                    {
                        children = Directory.GetDirectories(dir);
                    }
                    catch
                    {
                        return;
                    }

                    foreach (var child in children)
                    {
                        if (truncated) return;
                        var childName = Path.GetFileName(child);
                        if (IsSkippedDirectory(childName)) continue;
                        try
                        {
                            var attrs = File.GetAttributes(child);
                            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) != 0) continue;
                        }
                        catch
                        {
                            continue;
                        }
                        Walk(child, depth + 1);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 忽略无权限或解析失败的目录
                }
            }

            Walk(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), 0);
            if (truncated)
                result.Warnings.Add($"目录 {root} 的子目录过多（超过 {MaxVisitedDirectoriesPerRoot} 个），已跳过其余部分。");
        }
    }

    // ── 直接证据探测 ────────────────────────────────────────────────

    private static DirectHit? TryReadElectronInfo(string dir, CancellationToken ct)
    {
        var ymlPaths = new[]
        {
            Path.Combine(dir, "resources", "app-update.yml"),
            Path.Combine(dir, "app-update.yml"),
            Path.Combine(dir, "resources", "update.yml"),
        };

        foreach (var path in ymlPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path)) continue;
            try
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in ReadTextLimited(path, 64 * 1024).Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    var key = line[..idx].Trim();
                    var value = line[(idx + 1)..].Trim().Trim('"', '\'');
                    if (key is "provider" or "owner" or "repo") map[key] = value;
                }

                if (map.TryGetValue("provider", out var provider) &&
                    !provider.Equals("github", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!map.TryGetValue("owner", out var owner) || !map.TryGetValue("repo", out var repo))
                    continue;
                if (!GitHubService.TryParseRepo($"{owner}/{repo}", out var o, out var r))
                    continue;

                var version = TryReadPackageJsonVersion(Path.Combine(dir, "resources", "app", "package.json"))
                              ?? TryReadPackageJsonVersion(Path.Combine(dir, "package.json"))
                              ?? TryReadExeFromDirectory(dir, 1, ct)?.Version
                              ?? "";
                return new DirectHit(o, r, version, "Electron app-update.yml");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 继续尝试下一个位置
            }
        }
        return null;
    }

    private static string? TryReadPackageJsonVersion(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(ReadTextLimited(path, 256 * 1024));
            if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        catch
        {
        }
        return null;
    }

    private static DirectHit? TryReadPackageJsonRepo(string dir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(dir, "package.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(ReadTextLimited(path, 256 * 1024));
            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

            string? repoText = null;
            if (root.TryGetProperty("repository", out var repoEl))
            {
                if (repoEl.ValueKind == JsonValueKind.String) repoText = repoEl.GetString();
                else if (repoEl.ValueKind == JsonValueKind.Object &&
                         repoEl.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                    repoText = urlEl.GetString();
            }
            if (TryParseGithubUrl(repoText ?? "", out var o, out var r))
                return new DirectHit(o, r, version, "package.json repository");

            if (root.TryGetProperty("homepage", out var hp) && hp.ValueKind == JsonValueKind.String &&
                TryParseGithubUrl(hp.GetString() ?? "", out o, out r))
                return new DirectHit(o, r, version, "package.json homepage");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        return null;
    }

    private static DirectHit? TryReadGitRemote(string dir, CancellationToken ct)
    {
        try
        {
            var gitPath = Path.Combine(dir, ".git");
            string configPath;
            if (Directory.Exists(gitPath))
            {
                configPath = Path.Combine(gitPath, "config");
            }
            else if (File.Exists(gitPath))
            {
                var first = File.ReadLines(gitPath).FirstOrDefault()?.Trim() ?? "";
                if (!first.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) return null;
                var target = first["gitdir:".Length..].Trim();
                if (!Path.IsPathRooted(target)) target = Path.GetFullPath(Path.Combine(dir, target));
                configPath = Path.Combine(target, "config");
            }
            else
            {
                return null;
            }

            if (!File.Exists(configPath)) return null;

            string? originUrl = null;
            string? anyUrl = null;
            var inOrigin = false;
            foreach (var raw in File.ReadLines(configPath))
            {
                ct.ThrowIfCancellationRequested();
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    inOrigin = line.StartsWith("[remote ", StringComparison.OrdinalIgnoreCase) &&
                               line.Contains("\"origin\"", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf('=');
                    if (idx < 0) continue;
                    var url = line[(idx + 1)..].Trim();
                    if (inOrigin)
                    {
                        originUrl = url;
                        break;
                    }
                    anyUrl ??= url;
                }
            }

            var candidate = originUrl ?? anyUrl;
            if (candidate is null || !candidate.Contains("github.com", StringComparison.OrdinalIgnoreCase)) return null;
            if (!TryParseGithubUrl(candidate, out var owner, out var repo)) return null;

            var version = TryGetGitVersion(dir) ?? "";
            return new DirectHit(owner, repo, version, "本地 Git 仓库 origin");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private DirectHit? TryReadAppDataIdentifier(string appName)
    {
        var target = NormalizeName(appName);
        if (target.Length < 3) return null;

        var ids = _appDataGithubIds;
        if (ids is null)
        {
            ids = new List<(string Owner, string Repo, string DirName)>();
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            };
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                string[] dirs;
                try
                {
                    dirs = Directory.GetDirectories(root);
                }
                catch
                {
                    continue;
                }
                foreach (var dir in dirs)
                {
                    var dirName = Path.GetFileName(dir);
                    var match = AppDataGithubIdRegex.Match(dirName);
                    if (!match.Success) continue;
                    if (!GitHubService.TryParseRepo($"{match.Groups[1].Value}/{match.Groups[2].Value}", out var owner, out var repo))
                        continue;
                    if (!ids.Any(x => x.Owner.Equals(owner, StringComparison.OrdinalIgnoreCase) &&
                                      x.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)))
                        ids.Add((owner, repo, dirName));
                }
            }
            _appDataGithubIds = ids;
        }

        var matches = ids.Where(x =>
        {
            var repoKey = NormalizeName(x.Repo);
            return repoKey.Length >= 3 &&
                   (repoKey.Contains(target, StringComparison.Ordinal) || target.Contains(repoKey, StringComparison.Ordinal));
        }).ToList();
        if (matches.Count != 1) return null;

        var hit = matches[0];
        return new DirectHit(hit.Owner, hit.Repo, "", $"应用数据目录标识 {hit.DirName}");
    }

    private static string? TryGetGitVersion(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo("git", "describe --tags --abbrev=0")
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return null;
            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(4000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            var output = outputTask.GetAwaiter().GetResult().Trim();
            return process.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static DirectHit? TryFindReadmeGithubRepo(string dir, string appName, CancellationToken ct)
    {
        try
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(dir, "README*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return null;
            }

            var matches = new List<(string Owner, string Repo)>();
            var examined = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (++examined > 3) break;
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".md" or ".txt" or ".markdown" or ".rst" or "")) continue;

                string text;
                try { text = ReadTextLimited(file, MaxReadmeBytes); }
                catch { continue; }

                foreach (Match m in GitHubUrlRegex.Matches(text))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!TryParseGithubUrl($"https://github.com/{m.Groups[1].Value}/{m.Groups[2].Value}", out var o, out var r))
                        continue;
                    if (!matches.Contains((o, r))) matches.Add((o, r));
                    if (matches.Count >= 12) break;
                }
                if (matches.Count > 0) break;
            }

            if (matches.Count == 0) return null;
            var target = NormalizeName(appName.Length > 0 ? appName : Path.GetFileName(dir));
            var best = matches[0];
            if (target.Length >= 2)
            {
                foreach (var m in matches)
                {
                    if (NormalizeName(m.Repo) == target || NormalizeName(m.Owner) == target)
                    {
                        best = m;
                        break;
                    }
                }
            }
            return new DirectHit(best.Owner, best.Repo, "", "README 中的 GitHub 链接");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    // ── 可执行文件版本信息 ───────────────────────────────────────────

    private static ExeInfo? TryReadExeFromDirectory(string dir, int maxDepth, CancellationToken ct)
    {
        var exes = new List<string>();
        try
        {
            CollectExeFiles(dir, maxDepth, exes, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        if (exes.Count == 0) return null;

        var dirKey = NormalizeName(Path.GetFileName(dir));
        var ordered = exes
            .OrderBy(e => NormalizeName(Path.GetFileNameWithoutExtension(e)) == dirKey ? 0 : 1)
            .ThenBy(e => GetRelativeDepth(dir, e))
            .Take(6);

        foreach (var exe in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var info = TryReadExeInfo(exe);
            if (info is not null) return info;
        }
        return null;
    }

    private static ExeInfo? ReadTopLevelExe(string dir, CancellationToken ct)
    {
        try
        {
            var files = Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly);
            var dirKey = NormalizeName(Path.GetFileName(dir));
            var ordered = files
                .OrderBy(f => NormalizeName(Path.GetFileNameWithoutExtension(f)) == dirKey ? 0 : 1)
                .Take(4);
            foreach (var file in ordered)
            {
                ct.ThrowIfCancellationRequested();
                var info = TryReadExeInfo(file);
                if (info is not null) return info;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        return null;
    }

    private static void CollectExeFiles(string dir, int remainingDepth, List<string> output, CancellationToken ct)
    {
        if (remainingDepth < 0 || output.Count >= 16) return;
        ct.ThrowIfCancellationRequested();
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
            {
                if (output.Count >= 16) return;
                output.Add(file);
            }
        }
        catch
        {
            return;
        }
        if (remainingDepth == 0) return;

        string[] children;
        try
        {
            children = Directory.GetDirectories(dir);
        }
        catch
        {
            return;
        }
        foreach (var child in children)
        {
            if (output.Count >= 16) return;
            var name = Path.GetFileName(child);
            if (IsSkippedDirectory(name) || name.Equals("resources", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("locales", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if ((File.GetAttributes(child) & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) != 0) continue;
            }
            catch
            {
                continue;
            }
            CollectExeFiles(child, remainingDepth - 1, output, ct);
        }
    }

    private static ExeInfo? TryReadExeInfo(string exePath)
    {
        var baseName = Path.GetFileNameWithoutExtension(exePath);
        if (baseName.Length == 0 || ExeNoiseNames.Contains(baseName)) return null;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            var company = (vi.CompanyName ?? "").Trim();
            if (company.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                company.StartsWith("Windows", StringComparison.OrdinalIgnoreCase))
                return null;

            var product = (vi.ProductName ?? "").Trim();
            var desc = (vi.FileDescription ?? "").Trim();
            var name = !string.IsNullOrWhiteSpace(product) ? product
                : !string.IsNullOrWhiteSpace(desc) ? desc
                : baseName;
            if (IsExcludedName(name, company)) name = baseName;
            var version = CleanVersion(vi.ProductVersion);
            if (version.Length == 0) version = CleanVersion(vi.FileVersion);
            if (string.IsNullOrWhiteSpace(name) && version.Length == 0) return null;
            return new ExeInfo(CleanDisplayName(name), version, CleanDisplayName(company));
        }
        catch
        {
            return null;
        }
    }

    private static int GetRelativeDepth(string root, string file)
    {
        try
        {
            var rel = Path.GetRelativePath(root, Path.GetDirectoryName(file) ?? root);
            return rel is "." or "" ? 0 : rel.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar) + 1;
        }
        catch
        {
            return 0;
        }
    }

    // ── 名称 / URL / 版本 辅助 ───────────────────────────────────────

    private static bool TryParseGithubUrl(string? text, out string owner, out string repo)
    {
        owner = "";
        repo = "";
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("github.com", StringComparison.OrdinalIgnoreCase))
            return false;
        var match = GitHubUrlRegex.Match(text);
        if (!match.Success) return false;
        var o = match.Groups[1].Value;
        var r = match.Groups[2].Value;
        if (ReservedOwners.Contains(o) || ReservedRepos.Contains(r)) return false;
        return GitHubService.TryParseRepo($"{o}/{r}", out owner, out repo);
    }

    private static bool IsExcludedName(string name, string? publisher)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim();
        if (trimmed.StartsWith('{') || KbNameRegex.IsMatch(trimmed)) return true;
        if (!string.IsNullOrWhiteSpace(publisher))
        {
            foreach (var prefix in ExcludedPublisherPrefixes)
            {
                if (publisher.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        foreach (var keyword in ExcludedNameKeywords)
        {
            if (trimmed.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsNameMatch(string owner, string repo, string name)
    {
        var target = NormalizeName(name);
        return target.Length >= 2 && (NormalizeName(repo) == target || NormalizeName(owner) == target);
    }

    private static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.ToLowerInvariant();
        text = VersionNumberRegex.Replace(text, " ");
        var tokens = Regex.Split(text, @"[^a-z0-9]+");
        var sb = new StringBuilder();
        foreach (var token in tokens)
        {
            if (token.Length == 0 || NameStopWords.Contains(token)) continue;
            if (token.Length >= 6 && token.All(char.IsDigit)) continue;
            sb.Append(token);
        }
        return sb.ToString();
    }

    private static string CleanDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = Regex.Replace(name.Trim(), @"\s+", " ");
        if (s.Length > 80) s = s[..80].Trim();
        return s;
    }

    private static string CleanVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var v = value.Trim();
        var match = VersionRegex.Match(v);
        if (!match.Success) return "";
        var prefix = v.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "v" : "";
        var result = prefix + match.Value;
        return VersionComparer.IsValid(result) ? result : "";
    }

    private static string NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        try
        {
            if (File.Exists(p)) p = Path.GetDirectoryName(p) ?? p;
            if (Directory.Exists(p)) return p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
        }
        return "";
    }

    private static void AddIfExists(List<string> list, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)) list.Add(path);
    }

    private static bool IsSkippedDirectory(string name) =>
        name.Length == 0 || name.StartsWith('.') || SkippedDirectories.Contains(name);

    private static string ReadTextLimited(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = (int)Math.Min(fs.Length, maxBytes);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = fs.Read(buffer, read, length - read);
            if (n <= 0) break;
            read += n;
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }
}
