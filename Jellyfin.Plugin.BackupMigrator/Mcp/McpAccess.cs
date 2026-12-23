using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.BackupMigrator.Configuration;

namespace Jellyfin.Plugin.BackupMigrator.Mcp;

/// <summary>The MCP key, without the key itself.</summary>
/// <param name="Expires">When the key stops working; null when there is no valid key.</param>
/// <param name="AllowStart">Whether the key may start and cancel migrations.</param>
/// <param name="DeletionNotSaved">Whether a deleted key is still in the configuration file, so that it would work again after a restart.</param>
public sealed record McpKeyInfo(DateTime? Expires, bool AllowStart, bool DeletionNotSaved = false);

/// <summary>A new MCP key. This is the only time the key can be read.</summary>
/// <param name="Key">The key.</param>
/// <param name="Expires">When it stops working.</param>
/// <param name="AllowStart">Whether it may start and cancel migrations.</param>
public sealed record NewMcpKey(string Key, DateTime Expires, bool AllowStart);

/// <summary>
/// Decides who may use the MCP endpoint. It has a key of its own, because a Jellyfin
/// API key would give an AI assistant control over the whole server. Without a key
/// the endpoint is off.
/// </summary>
public sealed class McpAccess
{
    /// <summary>How long a key works. A move is done once, so access ends by itself.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    internal const int RequestsPerMinute = 60;

    // Every start writes a full backup, so an assistant that retries could fill the disk.
    internal const int StartsPerHour = 3;
    internal const int StartsPerKey = 10;

    private const string Prefix = "bmcp_";

    private readonly Func<PluginConfiguration?> _configuration;
    private readonly Action _save;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _requests = new();
    private readonly Queue<DateTimeOffset> _starts = new();
    private bool _deletionNotSaved;

    public McpAccess()
        : this(() => Plugin.Instance?.Configuration, () => Plugin.Instance?.SaveConfiguration(), TimeProvider.System)
    {
    }

    internal McpAccess(Func<PluginConfiguration?> configuration, Action save, TimeProvider time)
    {
        _configuration = configuration;
        _save = save;
        _time = time;
    }

    /// <summary>Returns what the page shows about the key.</summary>
    public McpKeyInfo GetInfo()
    {
        lock (_lock)
        {
            return GetValid() is { } c ? new(c.McpKeyExpires, c.McpAllowStart) : new(null, false, _deletionNotSaved);
        }
    }

    /// <summary>Creates a key; the one from before stops working.</summary>
    public NewMcpKey Create(bool allowStart)
    {
        var key = Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        lock (_lock)
        {
            var config = _configuration() ?? throw new InvalidOperationException("The plugin is not loaded.");
            var expires = _time.GetUtcNow().UtcDateTime + Lifetime;
            var previous = (config.McpKeyHash, config.McpKeyExpires, config.McpAllowStart, config.McpStarts);
            (config.McpKeyHash, config.McpKeyExpires, config.McpAllowStart, config.McpStarts) = (Convert.ToHexString(Hash(key)), expires, allowStart, 0);
            try
            {
                _save();
            }
            catch
            {
                // Nobody gets to see the new key, so the old one stays.
                (config.McpKeyHash, config.McpKeyExpires, config.McpAllowStart, config.McpStarts) = previous;
                throw;
            }

            _deletionNotSaved = false;
            return new(key, expires, allowStart);
        }
    }

    /// <summary>Removes the key, which turns the endpoint off.</summary>
    public void Revoke()
    {
        lock (_lock)
        {
            if (_configuration() is { } config)
            {
                config.McpKeyHash = string.Empty;
                config.McpKeyExpires = default;
                config.McpAllowStart = false;

                // The key stays refused if this fails, but only until the next restart.
                _deletionNotSaved = true;
                _save();
                _deletionNotSaved = false;
            }
        }
    }

    /// <summary>Returns the rights of the key in an Authorization header, or null when it is not valid.</summary>
    public McpKeyInfo? Authenticate(string? authorization)
    {
        const string Scheme = "Bearer ";
        if (authorization is null || !authorization.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hash = Hash(authorization[Scheme.Length..].Trim());
        lock (_lock)
        {
            return GetValid() is { } c && CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(c.McpKeyHash))
                ? new(c.McpKeyExpires, c.McpAllowStart)
                : null;
        }
    }

    /// <summary>Counts a request; returns false when there were too many.</summary>
    public bool TryRequest() => IsBelowLimit(_requests, RequestsPerMinute, TimeSpan.FromMinutes(1), count: true);

    /// <summary>Returns why no other migration may start now, or null.</summary>
    public string? FindStartProblem()
    {
        lock (_lock)
        {
            if (_configuration() is not { } config || config.McpStarts >= StartsPerKey)
            {
                return $"An assistant may start at most {StartsPerKey} migrations with one key, because each one creates a full backup. The user can delete old backups and create a new key on the plugin's page.";
            }

            return IsBelowLimit(_starts, StartsPerHour, TimeSpan.FromHours(1), count: false)
                ? null
                : $"An assistant may start at most {StartsPerHour} migrations per hour, because each one creates a full backup. The user can start it on the plugin's page.";
        }
    }

    /// <summary>Counts a migration that started.</summary>
    public void CountStart()
    {
        lock (_lock)
        {
            IsBelowLimit(_starts, StartsPerHour, TimeSpan.FromHours(1), count: true);
            if (_configuration() is { } config)
            {
                config.McpStarts++;
                try
                {
                    _save();
                }
                catch (Exception)
                {
                    // The migration is running already, and the count holds until a restart.
                }
            }
        }
    }

    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private PluginConfiguration? GetValid()
        => _configuration() is { } c
            && c.McpKeyHash is { Length: SHA256.HashSizeInBytes * 2 } hash
            && hash.All(char.IsAsciiHexDigit)
            && c.McpKeyExpires > _time.GetUtcNow().UtcDateTime
                ? c
                : null;

    private bool IsBelowLimit(Queue<DateTimeOffset> taken, int limit, TimeSpan window, bool count)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            while (taken.TryPeek(out var oldest) && now - oldest >= window)
            {
                taken.Dequeue();
            }

            if (taken.Count >= limit)
            {
                return false;
            }

            if (count)
            {
                taken.Enqueue(now);
            }

            return true;
        }
    }
}
