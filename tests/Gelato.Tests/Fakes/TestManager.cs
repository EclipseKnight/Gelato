using Gelato.Config;
using Gelato.Decorators;
using Gelato.RemuxDb;
using Gelato.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gelato.Tests.Fakes;

/// <summary>
/// Tests that need the plugin's settings: <see cref="GelatoPlugin.Instance"/> is one per process,
/// so these run one after the other.
/// </summary>
[CollectionDefinition(Name)]
public class PluginTests
{
    public const string Name = "plugin settings";
}

/// <summary>A <see cref="GelatoManager"/> on a faked Jellyfin, with the plugin's settings set.</summary>
public static class TestManager
{
    private const string MoviePath = "test-movies";

    public static GelatoManager Create(
        ILibraryManager library,
        Func<IEnumerable<SessionInfo>> sessions,
        IItemRepository? repository = null,
        string addonUrl = "",
        ILoggerFactory? logs = null,
        OfferedVersions? offered = null
    )
    {
        // The movie folder is found in the cache, so no folder is made on disk.
        var cache = new MemoryCache(new MemoryCacheOptions());
        cache.Set($"rootfolder:{MoviePath}", new Folder { Id = Guid.NewGuid() });

        var paths = Fake.Of<IApplicationPaths>((_, _) => AppContext.BaseDirectory);
        var manager = new GelatoManager(
            logs ?? NullLoggerFactory.Instance,
            null!,
            new GelatoItemRepository(repository!, new HttpContextAccessor()),
            Fake.Of<IItemPersistenceService>((_, _) => null),
            null!,
            cache,
            library,
            null!,
            paths,
            Fake.Of<IUserManager>(
                (_, _) => Array.Empty<Jellyfin.Database.Implementations.Entities.User>()
            ),
            null!,
            new RemuxDbService(
                null!,
                null!,
                Fake.Of<IMediaStreamRepository>((_, _) => Array.Empty<MediaStream>()),
                null!,
                library,
                paths,
                NullLogger<RemuxDbService>.Instance
            ),
            null!,
            null!,
            null!,
            new Lazy<ISessionManager>(Fake.Of<ISessionManager>((_, _) => sessions())),
            offered ?? new OfferedVersions()
        );

        var config = new PluginConfiguration
        {
            Url = addonUrl,
            MoviePath = MoviePath,
            SeriesPath = "",
            MediaInfoCacheEnabled = false,
            RemuxDbEnabled = false,
        };
        // Sets GelatoPlugin.Instance.
        _ = new GelatoPlugin(
            paths,
            manager,
            Fake.Of<IXmlSerializer>((_, _) => config),
            NullLogger<GelatoPlugin>.Instance,
            new GelatoStremioProviderFactory(
                new PlainHttpClientFactory(),
                NullLoggerFactory.Instance
            ),
            null!
        );
        return manager;
    }

    public static SessionInfo Session(
        Guid? itemId,
        string? mediaSourceId = null,
        bool paused = false,
        Guid userId = default
    )
    {
        var session = new SessionInfo(null!, NullLogger.Instance) { UserId = userId };
        if (itemId is { } id)
            session.NowPlayingItem = new BaseItemDto { Id = id };
        session.PlayState.MediaSourceId = mediaSourceId;
        session.PlayState.IsPaused = paused;
        return session;
    }
}

/// <summary>A clock that only moves when a test moves it.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Keeps what is logged, for tests that check it.</summary>
public sealed class LogList : ILoggerFactory, ILogger
{
    private readonly List<(LogLevel Level, string Text)> _entries = [];

    /// <summary>The entries of this level and above.</summary>
    public string[] From(LogLevel level) =>
        [.. _entries.Where(e => e.Level >= level).Select(e => e.Text)];

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider) { }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        lock (_entries)
            _entries.Add((logLevel, formatter(state, exception)));
    }

    public void Dispose() { }
}
