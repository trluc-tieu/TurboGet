using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using TurboGet.Models;

namespace TurboGet.Services;

public sealed class DownloadManagerService : IAsyncDisposable
{
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TurboGet");

    private static readonly string StateFilePath = Path.Combine(DataDir, "state.json");
    private static readonly string SettingsFilePath = Path.Combine(DataDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly HttpDownloadEngine _httpEngine;
    private readonly TorrentDownloadEngine _torrentEngine;
    private readonly object _saveLock = new();

    public ObservableCollection<DownloadItem> Downloads { get; } = new();
    public AppSettings Settings { get; private set; }
    public event Action<DownloadItem>? DownloadCompleted;

    public DownloadManagerService()
    {
        Directory.CreateDirectory(DataDir);
        Settings = LoadSettings();
        Settings.StartWithWindows = StartupHelper.IsEnabled();
        Directory.CreateDirectory(Settings.DefaultSaveDirectory);

        _httpEngine = new HttpDownloadEngine(
            () => Settings.SpeedLimitKbps,
            SaveState);

        _torrentEngine = new TorrentDownloadEngine(
            () => Settings,
            SaveState);

        LoadState();
    }

    private void AttachItemWatcher(DownloadItem item)
    {
        var lastStatus = item.Status;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(DownloadItem.Status)) return;
            var newStatus = item.Status;
            if (newStatus == DownloadStatus.Completed && lastStatus != DownloadStatus.Completed)
            {
                DownloadCompleted?.Invoke(item);
            }
            lastStatus = newStatus;
        };
    }

    public async Task<DownloadItem> AddHttpDownloadAsync(
        string url,
        string? saveDir = null,
        int? threadCount = null,
        bool startImmediately = true,
        string? fileName = null,
        string? referer = null,
        string? cookieHeader = null,
        string? userAgent = null)
    {
        var dir = string.IsNullOrWhiteSpace(saveDir) ? Settings.DefaultSaveDirectory : saveDir;
        var threads = Math.Clamp(threadCount ?? Settings.DefaultThreadCount, 1, 32);

        var item = new DownloadItem
        {
            Type = DownloadType.Http,
            Source = url.Trim(),
            Name = !string.IsNullOrWhiteSpace(fileName) ? FormatHelper.SanitizeFileName(Path.GetFileName(fileName)) : url.Trim(),
            SaveDirectory = dir,
            ThreadCount = threads,
            Referer = referer,
            CookieHeader = cookieHeader,
            CustomUserAgent = userAgent,
            Status = DownloadStatus.Queued
        };

        AttachItemWatcher(item);
        Downloads.Insert(0, item);
        SaveState();

        if (startImmediately)
        {
            await _httpEngine.StartOrResumeAsync(item);
        }

        return item;
    }

    public async Task<DownloadItem> AddTorrentDownloadAsync(string torrentPathOrMagnet, string? saveDir = null, bool startImmediately = true)
    {
        var defaultTorrentDir = string.IsNullOrWhiteSpace(Settings.DefaultTorrentSaveDirectory)
            ? Settings.DefaultSaveDirectory
            : Settings.DefaultTorrentSaveDirectory;
        var dir = string.IsNullOrWhiteSpace(saveDir) ? defaultTorrentDir : saveDir;
        var source = torrentPathOrMagnet.Trim();

        string initialName = source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
            ? "Đang lấy metadata Magnet..."
            : Path.GetFileNameWithoutExtension(source);

        var item = new DownloadItem
        {
            Type = DownloadType.Torrent,
            Source = source,
            Name = initialName,
            SaveDirectory = dir,
            ThreadCount = 1,
            SupportsResume = true,
            Status = DownloadStatus.Queued
        };

        AttachItemWatcher(item);
        Downloads.Insert(0, item);
        SaveState();

        if (startImmediately)
        {
            await _torrentEngine.StartOrResumeAsync(item);
        }

        return item;
    }

    public async Task<DownloadItem?> FindExistingHttpDownloadAsync(
        string url,
        string? saveDir = null,
        string? fileName = null,
        string? referer = null,
        string? cookieHeader = null,
        string? userAgent = null,
        CancellationToken ct = default)
    {
        var trimmedUrl = url.Trim();
        var httpItems = Downloads.Where(d => d.Type == DownloadType.Http).ToList();
        if (httpItems.Count == 0) return null;

        // 1. Exact URL match (prefer incomplete, then same directory)
        var exactMatches = httpItems
            .Where(d => string.Equals(d.Source, trimmedUrl, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Status == DownloadStatus.Completed ? 1 : 0)
            .ThenBy(d => !string.IsNullOrWhiteSpace(saveDir) && string.Equals(d.SaveDirectory, saveDir, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        if (exactMatches.Count > 0)
            return exactMatches[0];

        // 2. Match by filename (and size if available) so refreshed/new links can resume existing downloads
        string? candidateName = !string.IsNullOrWhiteSpace(fileName)
            ? FormatHelper.SanitizeFileName(Path.GetFileName(fileName))
            : HttpDownloadEngine.TryGetFileNameFromUrl(trimmedUrl) is { } urlName
                ? FormatHelper.SanitizeFileName(urlName)
                : null;

        long probedLength = -1;
        bool probed = false;

        if (string.IsNullOrWhiteSpace(candidateName))
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                var probe = await _httpEngine.ProbeUrlInfoAsync(trimmedUrl, referer, cookieHeader, userAgent, timeoutCts.Token);
                probed = true;
                probedLength = probe.ContentLength;
                if (!probe.FileName.StartsWith("download_", StringComparison.OrdinalIgnoreCase))
                    candidateName = probe.FileName;
            }
            catch
            {
                // Ignore probe failure during duplicate check
            }
        }

        if (string.IsNullOrWhiteSpace(candidateName))
            return null;

        var nameMatches = httpItems
            .Where(d =>
                string.Equals(d.Name, candidateName, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(d.FilePath) &&
                 string.Equals(Path.GetFileName(d.FilePath), candidateName, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => d.Status == DownloadStatus.Completed ? 1 : 0)
            .ThenBy(d => !string.IsNullOrWhiteSpace(saveDir) && string.Equals(d.SaveDirectory, saveDir, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        if (nameMatches.Count == 0)
            return null;

        // If we haven't probed yet and any candidate has known TotalBytes, verify size to avoid false positives
        if (!probed && nameMatches.Any(d => d.TotalBytes > 0))
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                var probe = await _httpEngine.ProbeUrlInfoAsync(trimmedUrl, referer, cookieHeader, userAgent, timeoutCts.Token);
                probedLength = probe.ContentLength;
            }
            catch
            {
                // Ignore probe failure
            }
        }

        return nameMatches.FirstOrDefault(d =>
            probedLength <= 0 || d.TotalBytes <= 0 || probedLength == d.TotalBytes);
    }

    public DownloadItem? FindExistingTorrentDownload(string torrentPathOrMagnet)
    {
        var source = torrentPathOrMagnet.Trim();
        var torrentItems = Downloads.Where(d => d.Type == DownloadType.Torrent).ToList();
        if (torrentItems.Count == 0) return null;

        var exact = torrentItems
            .Where(d => string.Equals(d.Source, source, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Status == DownloadStatus.Completed ? 1 : 0)
            .FirstOrDefault();
        if (exact is not null) return exact;

        var btih = ExtractMagnetBtih(source);
        if (!string.IsNullOrWhiteSpace(btih))
        {
            var hashMatch = torrentItems
                .Where(d => string.Equals(ExtractMagnetBtih(d.Source), btih, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Status == DownloadStatus.Completed ? 1 : 0)
                .FirstOrDefault();
            if (hashMatch is not null) return hashMatch;
        }

        if (source.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(source);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return torrentItems
                    .Where(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(d => d.Status == DownloadStatus.Completed ? 1 : 0)
                    .FirstOrDefault();
            }
        }

        return null;
    }

    private static string? ExtractMagnetBtih(string source)
    {
        if (!source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            return null;
        var m = Regex.Match(source, @"xt=urn:btih:([a-fA-F0-9]{40}|[a-zA-Z2-7]{32})", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    public async Task ResumeWithUpdatedSourceAsync(
        DownloadItem item,
        string newSource,
        int? threadCount = null,
        string? referer = null,
        string? cookieHeader = null,
        string? userAgent = null,
        bool clearOldHeadersWhenNull = false)
    {
        if (item.Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Seeding)
            return;

        if (item.Type == DownloadType.Http)
        {
            var trimmed = newSource.Trim();
            bool sourceChanged = !string.Equals(item.Source, trimmed, StringComparison.OrdinalIgnoreCase);
            if (sourceChanged)
            {
                item.Source = trimmed;
                item.NeedsReprobe = true;
            }
            else if (item.Status == DownloadStatus.Error && !item.SupportsResume)
            {
                item.NeedsReprobe = true;
            }

            if (referer is not null || (sourceChanged && clearOldHeadersWhenNull))
                item.Referer = referer;
            if (cookieHeader is not null || (sourceChanged && clearOldHeadersWhenNull))
                item.CookieHeader = cookieHeader;
            if (userAgent is not null || (sourceChanged && clearOldHeadersWhenNull))
                item.CustomUserAgent = userAgent;

            if (threadCount.HasValue && item.Segments.Count == 0)
                item.ThreadCount = Math.Clamp(threadCount.Value, 1, 32);

            SaveState();
        }

        await StartOrResumeAsync(item);
    }

    public async Task<DownloadItem> RestartDownloadAsync(
        DownloadItem item,
        string? newSource = null,
        string? saveDir = null,
        int? threadCount = null,
        string? referer = null,
        string? cookieHeader = null,
        string? userAgent = null)
    {
        await PauseAsync(item);

        if (item.Type == DownloadType.Http)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(item.FilePath) && File.Exists(item.FilePath + ".tgpart"))
                    File.Delete(item.FilePath + ".tgpart");
            }
            catch { }

            var trimmed = string.IsNullOrWhiteSpace(newSource) ? item.Source : newSource.Trim();
            bool sourceChanged = !string.Equals(item.Source, trimmed, StringComparison.OrdinalIgnoreCase);

            item.Source = trimmed;
            if (!string.IsNullOrWhiteSpace(saveDir))
                item.SaveDirectory = saveDir;
            if (threadCount.HasValue)
                item.ThreadCount = Math.Clamp(threadCount.Value, 1, 32);
            if (referer is not null || sourceChanged)
                item.Referer = referer;
            if (cookieHeader is not null || sourceChanged)
                item.CookieHeader = cookieHeader;
            if (userAgent is not null || sourceChanged)
                item.CustomUserAgent = userAgent;

            item.FilePath = string.Empty;
            item.Segments.Clear();
            item.TotalBytes = 0;
            item.DownloadedBytes = 0;
            item.ProgressPercent = 0;
            item.DownloadSpeedBytesPerSec = 0;
            item.EtaText = "-";
            item.ErrorMessage = string.Empty;
            item.SupportsResume = true;
            item.NeedsReprobe = false;
            item.Status = DownloadStatus.Queued;

            SaveState();
            await _httpEngine.StartOrResumeAsync(item);
            return item;
        }
        else
        {
            var src = string.IsNullOrWhiteSpace(newSource) ? item.Source : newSource.Trim();
            var dir = string.IsNullOrWhiteSpace(saveDir) ? item.SaveDirectory : saveDir;
            await RemoveAsync(item, deleteFilesFromDisk: false);
            return await AddTorrentDownloadAsync(src, dir);
        }
    }

    public async Task<DownloadItem?> AddOrResumeHttpDownloadAsync(
        string url,
        Func<DownloadItem, Task<bool>> confirmRedownloadAsync,
        string? saveDir = null,
        int? threadCount = null,
        string? fileName = null,
        string? referer = null,
        string? cookieHeader = null,
        string? userAgent = null,
        bool clearOldHeadersWhenNull = false)
    {
        var existing = await FindExistingHttpDownloadAsync(url, saveDir, fileName, referer, cookieHeader, userAgent);
        if (existing is not null)
        {
            if (existing.Status == DownloadStatus.Completed)
            {
                if (!await confirmRedownloadAsync(existing))
                    return existing;

                return await RestartDownloadAsync(
                    existing,
                    newSource: url,
                    saveDir: saveDir,
                    threadCount: threadCount,
                    referer: referer,
                    cookieHeader: cookieHeader,
                    userAgent: userAgent);
            }

            await ResumeWithUpdatedSourceAsync(
                existing,
                url,
                threadCount: threadCount,
                referer: referer,
                cookieHeader: cookieHeader,
                userAgent: userAgent,
                clearOldHeadersWhenNull: clearOldHeadersWhenNull);
            return existing;
        }

        return await AddHttpDownloadAsync(
            url: url,
            saveDir: saveDir,
            threadCount: threadCount,
            startImmediately: true,
            fileName: fileName,
            referer: referer,
            cookieHeader: cookieHeader,
            userAgent: userAgent);
    }

    public async Task<DownloadItem?> AddOrResumeTorrentDownloadAsync(
        string torrentPathOrMagnet,
        Func<DownloadItem, Task<bool>> confirmRedownloadAsync,
        string? saveDir = null)
    {
        var existing = FindExistingTorrentDownload(torrentPathOrMagnet);
        if (existing is not null)
        {
            if (existing.Status == DownloadStatus.Completed)
            {
                if (!await confirmRedownloadAsync(existing))
                    return existing;

                return await RestartDownloadAsync(existing, newSource: torrentPathOrMagnet, saveDir: saveDir);
            }

            await ResumeWithUpdatedSourceAsync(existing, torrentPathOrMagnet);
            return existing;
        }

        return await AddTorrentDownloadAsync(torrentPathOrMagnet, saveDir);
    }

    public async Task StartOrResumeAsync(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Completed) return;

        if (item.Type == DownloadType.Http)
            await _httpEngine.StartOrResumeAsync(item);
        else
            await _torrentEngine.StartOrResumeAsync(item);
    }

    public async Task PauseAsync(DownloadItem item)
    {
        if (item.Type == DownloadType.Http)
        {
            _httpEngine.Pause(item.Id);
            if (item.Status == DownloadStatus.Queued)
                item.Status = DownloadStatus.Paused;
        }
        else
        {
            await _torrentEngine.PauseAsync(item.Id);
        }
        SaveState();
    }

    public async Task RemoveAsync(DownloadItem item, bool deleteFilesFromDisk = false)
    {
        if (item.Type == DownloadType.Http)
        {
            _httpEngine.Pause(item.Id);
        }
        else
        {
            await _torrentEngine.RemoveAsync(item.Id);
        }

        Downloads.Remove(item);

        if (deleteFilesFromDisk)
        {
            try
            {
                if (item.Type == DownloadType.Http && !string.IsNullOrWhiteSpace(item.FilePath))
                {
                    if (File.Exists(item.FilePath)) File.Delete(item.FilePath);
                    if (File.Exists(item.FilePath + ".tgpart")) File.Delete(item.FilePath + ".tgpart");
                }
            }
            catch
            {
                // Ignore file deletion errors (e.g. locked by another process)
            }
        }

        SaveState();
    }

    public async Task UpdateSettingsAsync(AppSettings newSettings)
    {
        Settings = newSettings;
        Directory.CreateDirectory(Settings.DefaultSaveDirectory);
        if (!string.IsNullOrWhiteSpace(Settings.DefaultTorrentSaveDirectory))
            Directory.CreateDirectory(Settings.DefaultTorrentSaveDirectory);
        StartupHelper.SetEnabled(Settings.StartWithWindows);
        SaveSettings();
        await _torrentEngine.ApplySpeedLimitAsync(Settings.SpeedLimitKbps);
    }

    public void SaveState()
    {
        lock (_saveLock)
        {
            try
            {
                var list = Downloads.Select(d => new PersistedDownloadState
                {
                    Id = d.Id,
                    Type = d.Type,
                    Name = d.Name,
                    Source = d.Source,
                    SaveDirectory = d.SaveDirectory,
                    FilePath = d.FilePath,
                    Status = d.Status is DownloadStatus.Downloading or DownloadStatus.Seeding or DownloadStatus.Queued
                        ? DownloadStatus.Paused
                        : d.Status,
                    TotalBytes = d.TotalBytes,
                    DownloadedBytes = d.DownloadedBytes,
                    ProgressPercent = d.ProgressPercent,
                    ThreadCount = d.ThreadCount,
                    SupportsResume = d.SupportsResume,
                    CreatedAt = d.CreatedAt,
                    Segments = d.Segments.Select(s => new PersistedSegmentState
                    {
                        Index = s.Index,
                        StartByte = s.StartByte,
                        EndByte = s.EndByte,
                        DownloadedBytes = s.DownloadedBytes
                    }).ToList()
                }).ToList();

                File.WriteAllText(StateFilePath, JsonSerializer.Serialize(list, JsonOptions));
            }
            catch
            {
                // Ignore persistence failures
            }
        }
    }

    private void LoadState()
    {
        if (!File.Exists(StateFilePath)) return;

        try
        {
            var json = File.ReadAllText(StateFilePath);
            var list = JsonSerializer.Deserialize<List<PersistedDownloadState>>(json);
            if (list is null) return;

            foreach (var p in list)
            {
                var item = new DownloadItem
                {
                    Id = p.Id,
                    Type = p.Type,
                    Name = p.Name,
                    Source = p.Source,
                    SaveDirectory = p.SaveDirectory,
                    FilePath = p.FilePath,
                    Status = p.Status,
                    TotalBytes = p.TotalBytes,
                    DownloadedBytes = p.DownloadedBytes,
                    ProgressPercent = p.ProgressPercent,
                    ThreadCount = p.ThreadCount,
                    SupportsResume = p.SupportsResume,
                    CreatedAt = p.CreatedAt
                };

                foreach (var s in p.Segments)
                {
                    item.Segments.Add(new SegmentInfo
                    {
                        Index = s.Index,
                        StartByte = s.StartByte,
                        EndByte = s.EndByte,
                        DownloadedBytes = s.DownloadedBytes,
                        StatusText = p.Status == DownloadStatus.Completed ? "Hoàn thành" : "Tạm dừng"
                    });
                }

                AttachItemWatcher(item);
                Downloads.Add(item);
            }
        }
        catch
        {
            // Ignore corrupted state file
        }
    }

    private static AppSettings LoadSettings()
    {
        if (!File.Exists(SettingsFilePath))
            return new AppSettings();

        try
        {
            var json = File.ReadAllText(SettingsFilePath);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(Settings, JsonOptions));
        }
        catch
        {
            // Ignore
        }
    }

    public async ValueTask DisposeAsync()
    {
        _httpEngine.PauseAll();
        SaveState();
        _httpEngine.Dispose();
        await _torrentEngine.DisposeAsync();
    }
}
