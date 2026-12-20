using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProxyManager.Core;

/// <summary>保存不可变订阅快照并合并相同 URL 的并发刷新；Codex，2026-11-12。</summary>
public sealed class SubscriptionCache : IDisposable
{
    private const string UserAgent = "mihomo/1.19.30";
    private const string DownloadPolicy = "direct";
    private const int MaximumContentBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private readonly string _dataRoot;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly TimeProvider _timeProvider;
    private readonly object _flightsGate = new();
    private readonly Dictionary<string, Task<SubscriptionSnapshot>> _inflight = new(StringComparer.Ordinal);
    // 区分强刷与普通缓存读取，避免并发时强刷误复用旧快照；Codex，2026-12-06。
    private readonly HashSet<string> _forcedFlights = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _metadataGate = new(1, 1);

    /// <summary>创建订阅缓存；默认 HTTP 处理器禁用系统代理；Codex，2026-11-12。</summary>
    public SubscriptionCache(string dataRoot, HttpClient? client = null, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            throw new ArgumentException("数据目录不能为空", nameof(dataRoot));
        }

        _dataRoot = Path.GetFullPath(dataRoot);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsClient = client is null;
        _client = client ?? new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>返回缓存快照或直接下载新的原始订阅字节；同一 URL 的并发强刷也共享一次请求；Codex，2026-11-12。</summary>
    public Task<SubscriptionSnapshot> GetAsync(string url, bool forceRefresh, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUrl) || parsedUrl.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("订阅地址必须是 HTTP 或 HTTPS", nameof(url));
        }

        string key = HashText(url + "\n" + UserAgent + "\n" + DownloadPolicy);
        Task<SubscriptionSnapshot> flight;
        lock (_flightsGate)
        {
            if (!_inflight.TryGetValue(key, out flight!))
            {
                flight = RefreshAsync(key, url, forceRefresh);
                _inflight[key] = flight;
                if (forceRefresh) { _forcedFlights.Add(key); }
                _ = flight.ContinueWith(
                    completed => RemoveFlight(key, completed),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else if (forceRefresh && !_forcedFlights.Contains(key))
            {
                flight = RefreshAfterOrdinaryFlightAsync(key, url, flight, cancellationToken);
            }
        }

        if (cancellationToken.CanBeCanceled)
        {
            return flight.WaitAsync(cancellationToken);
        }

        return flight;
    }

    /// <summary>普通读取完成后再执行真实强刷，同 URL 的强刷仍可合并；Codex，2026-12-06。</summary>
    private async Task<SubscriptionSnapshot> RefreshAfterOrdinaryFlightAsync(string key, string url, Task<SubscriptionSnapshot> previous, CancellationToken cancellationToken)
    {
        try { _ = await previous.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* 普通读取失败不应阻止用户明确要求的强刷。 */ }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_flightsGate)
        {
            if (_inflight.TryGetValue(key, out Task<SubscriptionSnapshot>? current) && ReferenceEquals(current, previous))
            {
                _inflight.Remove(key);
                _forcedFlights.Remove(key);
            }
        }
        return await GetAsync(url, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>把核心已验证的候选快照原子提升为最后有效版本；Codex，2026-11-12。</summary>
    public async Task PromoteAsync(SubscriptionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        (string key, string hash) = await ValidateSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        CacheMetadata metadata = new(hash, snapshot.DownloadedAt, snapshot.UserInfo ?? "");
        await _metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteMetadataAsync(key, metadata, "current.json", cancellationToken).ConfigureAwait(false);
            await RemoveMatchingCandidateAsync(key, hash).ConfigureAwait(false);
            return;
        }
        finally
        {
            _metadataGate.Release();
        }
    }

    /// <summary>拒绝候选指针但保留不可变内容与最后有效版本；Codex，2026-11-12。</summary>
    public async Task RejectAsync(SubscriptionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        (string key, string hash) = GetSnapshotIdentity(snapshot);
        await _metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RemoveMatchingCandidateAsync(key, hash).ConfigureAwait(false);
            return;
        }
        finally
        {
            _metadataGate.Release();
        }
    }

    /// <summary>释放缓存自行创建的 HTTP 客户端；Codex，2026-11-12。</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }

        return;
    }

    /// <summary>合并 TTL 命中与下载路径，并在完整下载后更新缓存索引；Codex，2026-11-12。</summary>
    private async Task<SubscriptionSnapshot> RefreshAsync(string key, string url, bool forceRefresh)
    {
        CacheMetadata? cached = await ReadMetadataAsync(key, "current.json").ConfigureAwait(false);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (!forceRefresh && IsFresh(cached, now))
        {
            string cachedPath = GetContentPath(key, cached!.Hash);
            if (File.Exists(cachedPath))
            {
                return new SubscriptionSnapshot(key, cachedPath, cached.DownloadedAt, cached.UserInfo ?? "");
            }
        }

        CacheMetadata? pending = await ReadMetadataAsync(key, "pending.json").ConfigureAwait(false);
        if (!forceRefresh && IsFresh(pending, now))
        {
            string pendingPath = GetContentPath(key, pending!.Hash);
            if (File.Exists(pendingPath))
            {
                return new SubscriptionSnapshot(key, pendingPath, pending.DownloadedAt, pending.UserInfo ?? "");
            }
        }

        using CancellationTokenSource timeout = new(RequestTimeout);
        byte[] content;
        string userInfo;
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException("订阅服务器返回 HTTP 状态码 " + (int)response.StatusCode);
            }

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaximumContentBytes)
            {
                throw new IOException("订阅内容超过 20 MiB 限制");
            }

            content = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            userInfo = ReadUserInfo(response);
        }
        catch (HttpRequestException)
        {
            throw new IOException("订阅请求失败");
        }

        if (content.Length == 0)
        {
            throw new IOException("订阅响应内容为空");
        }

        string contentHash = HashBytes(content);
        string contentPath = GetContentPath(key, contentHash);
        Directory.CreateDirectory(Path.GetDirectoryName(contentPath)!);
        await WriteImmutableContentAsync(contentPath, content, timeout.Token).ConfigureAwait(false);
        DateTimeOffset downloadedAt = _timeProvider.GetUtcNow();
        CacheMetadata metadata = new(contentHash, downloadedAt, userInfo);
        await WriteMetadataAsync(key, metadata, "pending.json", timeout.Token).ConfigureAwait(false);
        return new SubscriptionSnapshot(key, contentPath, downloadedAt, userInfo);
    }

    /// <summary>流式读取响应并在超过 20 MiB 时立即中止；Codex，2026-11-12。</summary>
    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream output = new();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaximumContentBytes)
                {
                    throw new IOException("订阅内容超过 20 MiB 限制");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>从响应头提取订阅用量元信息；Codex，2026-11-12。</summary>
    private static string ReadUserInfo(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("subscription-userinfo", out IEnumerable<string>? values) ||
            response.Content.Headers.TryGetValues("subscription-userinfo", out values))
        {
            return string.Join(",", values);
        }

        return "";
    }

    /// <summary>只读已验证缓存，不因界面状态检查下载或改写订阅；Codex，2026-12-06。</summary>
    internal Task<SubscriptionSnapshot?> ReadCurrentSnapshotAsync(string url, CancellationToken cancellationToken)
    {
        return ReadSnapshotAsync(url, "current.json", cancellationToken);
    }

    /// <summary>只读待提交的订阅快照，用于避免缓存提交失败时误报旧版；Codex，2026-12-06。</summary>
    internal Task<SubscriptionSnapshot?> ReadPendingSnapshotAsync(string url, CancellationToken cancellationToken)
    {
        return ReadSnapshotAsync(url, "pending.json", cancellationToken);
    }

    /// <summary>从已有索引读取快照，不触发下载或修改；Codex，2026-12-06。</summary>
    private async Task<SubscriptionSnapshot?> ReadSnapshotAsync(string url, string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string key = HashText(url + "\n" + UserAgent + "\n" + DownloadPolicy);
        CacheMetadata? metadata = await ReadMetadataAsync(key, fileName).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return metadata is null ? null : new SubscriptionSnapshot(key, GetContentPath(key, metadata.Hash), metadata.DownloadedAt, metadata.UserInfo);
    }

    /// <summary>读取当前哈希索引并确认对应不可变文件存在；Codex，2026-11-12。</summary>
    private async Task<CacheMetadata?> ReadMetadataAsync(string key, string fileName)
    {
        string path = GetMetadataPath(key, fileName);
        try
        {
            string json = await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(false);
            CacheMetadata? metadata = JsonSerializer.Deserialize<CacheMetadata>(json, JsonDefaults.Options);
            if (metadata is null || !IsHash(metadata.Hash) || metadata.DownloadedAt == default || !File.Exists(GetContentPath(key, metadata.Hash)))
            {
                return null;
            }

            return metadata with { UserInfo = metadata.UserInfo ?? "" };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>只在内容文件缺失时写入其哈希命名版本，避免覆盖已有快照；Codex，2026-11-12。</summary>
    private static async Task WriteImmutableContentAsync(string contentPath, byte[] content, CancellationToken cancellationToken)
    {
        if (File.Exists(contentPath))
        {
            return;
        }

        string temporaryPath = contentPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, content, cancellationToken).ConfigureAwait(false);
            try
            {
                File.Move(temporaryPath, contentPath);
            }
            catch (IOException) when (File.Exists(contentPath))
            {
                // 同内容并发写入时使用已完成的哈希文件；Codex，2026-11-12。
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }

        return;
    }

    /// <summary>原子替换当前元数据索引，旧索引仅在新响应完全保存后更新；Codex，2026-11-12。</summary>
    private async Task WriteMetadataAsync(string key, CacheMetadata metadata, string fileName, CancellationToken cancellationToken)
    {
        string path = GetMetadataPath(key, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(metadata, JsonDefaults.Options);
            await File.WriteAllTextAsync(temporaryPath, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }

        return;
    }

    /// <summary>按 URL 哈希定位订阅缓存目录，不把原 URL 写入磁盘路径；Codex，2026-11-12。</summary>
    private string GetKeyDirectory(string key)
    {
        if (!IsHash(key))
        {
            throw new InvalidDataException("订阅缓存键无效");
        }

        return Path.Combine(_dataRoot, "subscriptions", key);
    }

    /// <summary>构造元数据文件绝对路径；Codex，2026-11-12。</summary>
    private string GetMetadataPath(string key, string fileName)
    {
        if (fileName is not ("current.json" or "pending.json"))
        {
            throw new InvalidDataException("订阅元数据文件名无效");
        }

        return Path.Combine(GetKeyDirectory(key), fileName);
    }

    /// <summary>构造不可变订阅内容的哈希版本路径；Codex，2026-11-12。</summary>
    private string GetContentPath(string key, string hash)
    {
        if (!IsHash(hash))
        {
            throw new InvalidDataException("订阅版本哈希无效");
        }

        return Path.Combine(GetKeyDirectory(key), hash + ".yaml");
    }

    /// <summary>移除已完成的同 URL 请求，避免清除后续新建的请求；Codex，2026-11-12。</summary>
    private void RemoveFlight(string key, Task<SubscriptionSnapshot> completed)
    {
        lock (_flightsGate)
        {
            if (_inflight.TryGetValue(key, out Task<SubscriptionSnapshot>? current) && ReferenceEquals(current, completed))
            {
                _inflight.Remove(key);
                _forcedFlights.Remove(key);
            }
        }

        return;
    }

    /// <summary>只移除哈希仍匹配的待验证指针；Codex，2026-11-12。</summary>
    private async Task RemoveMatchingCandidateAsync(string key, string hash)
    {
        CacheMetadata? pending = await ReadMetadataAsync(key, "pending.json").ConfigureAwait(false);
        if (pending is not null && string.Equals(pending.Hash, hash, StringComparison.Ordinal))
        {
            string pendingPath = GetMetadataPath(key, "pending.json");
            if (File.Exists(pendingPath))
            {
                File.Delete(pendingPath);
            }
        }

        return;
    }

    /// <summary>确认快照来自其键控哈希路径且内容摘要一致；Codex，2026-11-12。</summary>
    private async Task<(string Key, string Hash)> ValidateSnapshotAsync(SubscriptionSnapshot snapshot, CancellationToken cancellationToken)
    {
        (string key, string hash) = GetSnapshotIdentity(snapshot);
        string expectedPath = GetContentPath(key, hash);
        byte[] content = await File.ReadAllBytesAsync(expectedPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(HashBytes(content), hash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("订阅快照校验失败");
        }

        return (key, hash);
    }

    /// <summary>从快照路径提取并校验缓存键与内容哈希；Codex，2026-11-12。</summary>
    private (string Key, string Hash) GetSnapshotIdentity(SubscriptionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string key = snapshot.Key;
        string hash = Path.GetFileNameWithoutExtension(snapshot.ContentPath);
        if (!IsHash(key) || !IsHash(hash) || !string.Equals(Path.GetFullPath(snapshot.ContentPath), GetContentPath(key, hash), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("订阅快照路径无效");
        }

        return (key, hash);
    }

    /// <summary>判断当前或候选版本是否仍处于 24 小时有效期；Codex，2026-11-12。</summary>
    private static bool IsFresh(CacheMetadata? metadata, DateTimeOffset now)
    {
        return metadata is not null && now >= metadata.DownloadedAt && now - metadata.DownloadedAt < CacheLifetime;
    }

    /// <summary>验证十六进制 SHA-256 字符串；Codex，2026-11-12。</summary>
    private static bool IsHash(string? value)
    {
        return value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    /// <summary>为 URL 生成不含凭据的缓存键；Codex，2026-11-12。</summary>
    private static string HashText(string value)
    {
        return HashBytes(Encoding.UTF8.GetBytes(value));
    }

    /// <summary>生成小写内容哈希；Codex，2026-11-12。</summary>
    private static string HashBytes(byte[] value)
    {
        return Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    }

    /// <summary>仅包含快照哈希、获取时间和用量头，不持久化订阅地址；Codex，2026-11-12。</summary>
    private sealed record CacheMetadata(string Hash, DateTimeOffset DownloadedAt, string UserInfo);
}
