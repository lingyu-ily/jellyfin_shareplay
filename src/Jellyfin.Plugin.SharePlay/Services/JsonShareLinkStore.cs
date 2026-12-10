using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.SharePlay.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Atomic JSON file-backed implementation of <see cref="IShareLinkStore"/> with O(1) in-memory token indexes.
/// </summary>
public sealed class JsonShareLinkStore : IShareLinkStore, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storeFilePath;
    private readonly ILogger<JsonShareLinkStore> _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private readonly ConcurrentDictionary<Guid, ShareLinkRecord> _linksById = new();
    private readonly ConcurrentDictionary<string, ShareLinkRecord> _linksByCode = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ShareGrantRecord> _grantsById = new();
    private readonly ConcurrentDictionary<string, ShareGrantRecord> _grantsByToken = new(StringComparer.Ordinal);

    private volatile bool _loaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonShareLinkStore"/> class using Jellyfin plugin data paths.
    /// </summary>
    public JsonShareLinkStore(
        IApplicationPaths applicationPaths,
        ILogger<JsonShareLinkStore> logger)
        : this(
            Path.Combine(applicationPaths.PluginConfigurationsPath, "SharePlay", "shareplay-store.json"),
            logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonShareLinkStore"/> class with an explicit store path (for tests).
    /// </summary>
    internal JsonShareLinkStore(string storeFilePath, ILogger<JsonShareLinkStore> logger)
    {
        _storeFilePath = storeFilePath;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_loaded)
        {
            return;
        }

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            if (File.Exists(_storeFilePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(_storeFilePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    var document = JsonSerializer.Deserialize<ShareStoreDocument>(json, SerializerOptions);
                    if (document is not null)
                    {
                        foreach (var link in document.Links)
                        {
                            if (link.Id != Guid.Empty && !string.IsNullOrWhiteSpace(link.Code))
                            {
                                _linksById[link.Id] = link;
                                _linksByCode[link.Code] = link;
                            }
                        }

                        foreach (var grant in document.Grants)
                        {
                            if (grant.GrantId != Guid.Empty && !string.IsNullOrWhiteSpace(grant.AccessToken))
                            {
                                _grantsById[grant.GrantId] = grant;
                                _grantsByToken[grant.AccessToken] = grant;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to load SharePlay store from {Path}; starting with empty store.", _storeFilePath);
                }
            }

            _loaded = true;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public ShareLinkRecord? GetLinkByCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        return _linksByCode.TryGetValue(code.Trim(), out var link) ? link : null;
    }

    /// <inheritdoc />
    public ShareLinkRecord? GetLinkById(Guid linkId)
    {
        return _linksById.TryGetValue(linkId, out var link) ? link : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<ShareLinkRecord> GetAllLinks()
    {
        return _linksById.Values
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }

    /// <inheritdoc />
    public IReadOnlyList<ShareGrantRecord> GetAllGrants()
    {
        return _grantsById.Values.ToList();
    }

    /// <inheritdoc />
    public ActiveShareGrantContext? TryGetActiveGrantByToken(string accessToken, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        if (!_grantsByToken.TryGetValue(accessToken, out var grant))
        {
            return null;
        }

        if (grant.IsRevoked || grant.ExpiresAtUtc <= utcNow)
        {
            return null;
        }

        if (!_linksById.TryGetValue(grant.ShareLinkId, out var link))
        {
            return null;
        }

        if (link.IsRevoked || link.ExpiresAtUtc <= utcNow)
        {
            return null;
        }

        return new ActiveShareGrantContext(grant, link);
    }

    /// <inheritdoc />
    public ShareGrantRecord? TryGetActiveGrantByCookieSecret(string shareCode, string cookieSecret, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(shareCode) || string.IsNullOrWhiteSpace(cookieSecret))
        {
            return null;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(cookieSecret);
        foreach (var grant in _grantsById.Values)
        {
            if (grant.IsRevoked || grant.ExpiresAtUtc <= utcNow)
            {
                continue;
            }

            if (!string.Equals(grant.ShareCode, shareCode, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrEmpty(grant.GrantCookieSecret))
            {
                continue;
            }

            var actualBytes = Encoding.UTF8.GetBytes(grant.GrantCookieSecret);
            if (actualBytes.Length == expectedBytes.Length
                && CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
            {
                if (_linksById.TryGetValue(grant.ShareLinkId, out var link)
                    && !link.IsRevoked
                    && link.ExpiresAtUtc > utcNow)
                {
                    return grant;
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public bool IsKnownShareToken(string accessToken)
    {
        return !string.IsNullOrWhiteSpace(accessToken) && _grantsByToken.ContainsKey(accessToken);
    }

    /// <inheritdoc />
    public async Task UpsertLinkAsync(ShareLinkRecord link, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _linksById[link.Id] = link;
            _linksByCode[link.Code] = link;
            await PersistUnlockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpsertGrantAsync(ShareGrantRecord grant, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _grantsById[grant.GrantId] = grant;
            if (!string.IsNullOrWhiteSpace(grant.AccessToken))
            {
                _grantsByToken[grant.AccessToken] = grant;
            }

            await PersistUnlockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveLinkAndGrantAsync(
        ShareLinkRecord link,
        ShareGrantRecord grant,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _linksById[link.Id] = link;
            _linksByCode[link.Code] = link;
            _grantsById[grant.GrantId] = grant;
            if (!string.IsNullOrWhiteSpace(grant.AccessToken))
            {
                _grantsByToken[grant.AccessToken] = grant;
            }

            await PersistUnlockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ShareGrantRecord>> DeleteLinkAsync(Guid linkId, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var removedGrants = new List<ShareGrantRecord>();
            if (_linksById.TryRemove(linkId, out var link))
            {
                _linksByCode.TryRemove(link.Code, out _);
            }

            foreach (var grant in _grantsById.Values.Where(g => g.ShareLinkId == linkId).ToList())
            {
                grant.IsRevoked = true;
                _grantsById.TryRemove(grant.GrantId, out _);
                _grantsByToken.TryRemove(grant.AccessToken, out _);
                removedGrants.Add(grant);
            }

            await PersistUnlockedAsync(cancellationToken).ConfigureAwait(false);
            return removedGrants;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PersistUnlockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<(int RemovedLinks, IReadOnlyList<ShareGrantRecord> RemovedGrants)> PurgeInactiveLinksAsync(
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var inactiveLinks = _linksById.Values
                .Where(l => l.IsRevoked || l.ExpiresAtUtc <= utcNow)
                .ToList();

            var removedGrants = new List<ShareGrantRecord>();
            foreach (var link in inactiveLinks)
            {
                _linksById.TryRemove(link.Id, out _);
                _linksByCode.TryRemove(link.Code, out _);

                foreach (var grant in _grantsById.Values.Where(g => g.ShareLinkId == link.Id).ToList())
                {
                    grant.IsRevoked = true;
                    _grantsById.TryRemove(grant.GrantId, out _);
                    _grantsByToken.TryRemove(grant.AccessToken, out _);
                    removedGrants.Add(grant);
                }
            }

            // Also prune orphaned/cleaned grants older than 1 day past expiry.
            var pruneCutoff = utcNow - TimeSpan.FromDays(1);
            foreach (var grant in _grantsById.Values
                .Where(g => g.IsDeviceCleanedUp && (g.IsRevoked || g.ExpiresAtUtc <= pruneCutoff))
                .ToList())
            {
                _grantsById.TryRemove(grant.GrantId, out _);
                _grantsByToken.TryRemove(grant.AccessToken, out _);
            }

            await PersistUnlockedAsync(cancellationToken).ConfigureAwait(false);
            return (inactiveLinks.Count, removedGrants);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _ioLock.Dispose();
    }

    private async Task PersistUnlockedAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_storeFilePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var document = new ShareStoreDocument
        {
            Links = _linksById.Values.OrderByDescending(l => l.CreatedAtUtc).ToList(),
            Grants = _grantsById.Values.OrderByDescending(g => g.CreatedAtUtc).ToList()
        };

        var json = JsonSerializer.Serialize(document, SerializerOptions);
        var tempPath = _storeFilePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, _storeFilePath, overwrite: true);
    }
}
