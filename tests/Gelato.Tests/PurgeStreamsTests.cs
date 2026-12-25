using System.Reflection;
using Gelato.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gelato.Tests;

/// <summary>
/// The stream purge keeps every version of a title that is being played: the one played, and the
/// others the viewer can switch to.
/// </summary>
public class PurgeStreamsTests
{
    private readonly Movie _played = Film("tt1");
    private readonly Movie _other = Film("tt2");
    private readonly Movie[] _playedRows;
    private readonly Movie[] _otherRows;
    private readonly List<Guid> _deleted = [];

    public PurgeStreamsTests()
    {
        _playedRows = [Row(_played), Row(_played)];
        _otherRows = [Row(_other), Row(_other)];
    }

    private static Movie Film(string stremioId) =>
        new()
        {
            Id = Guid.NewGuid(),
            Path = $"gelato://stub/{stremioId}",
            ProviderIds = new Dictionary<string, string> { ["Stremio"] = stremioId },
        };

    private static Movie Row(Movie? film)
    {
        var row = new Movie
        {
            Id = Guid.NewGuid(),
            Path = "http://example.invalid/a.mkv",
            ProviderIds =
                film?.ProviderIds ?? new Dictionary<string, string> { ["Stremio"] = "tt3" },
            Tags = [GelatoManager.StreamTag],
        };
        row.SetPrimaryVersionId(film?.Id);
        return row;
    }

    private static SessionInfo Session(
        Guid? itemId,
        string? mediaSourceId = null,
        bool paused = false
    )
    {
        var session = new SessionInfo(null!, NullLogger.Instance);
        if (itemId is { } id)
            session.NowPlayingItem = new BaseItemDto { Id = id };
        session.PlayState.MediaSourceId = mediaSourceId;
        session.PlayState.IsPaused = paused;
        return session;
    }

    private Task Purge(params SessionInfo[] sessions) => Purge(() => sessions);

    private Task Purge(Func<IEnumerable<SessionInfo>> sessions, params Movie[] unlinked)
    {
        BaseItem[] rows = [.. _playedRows, .. _otherRows, .. unlinked];
        var library = Fake.Of<ILibraryManager>(
            (method, args) =>
            {
                switch (method)
                {
                    case nameof(ILibraryManager.GetItemList):
                        return rows;
                    case nameof(ILibraryManager.GetItemById):
                        return new[] { _played, _other }.FirstOrDefault(f => f.Id.Equals(args[0]));
                    case nameof(ILibraryManager.RerouteLinkedChildReferencesAsync):
                        return Task.FromResult(0);
                    case nameof(ILibraryManager.DeleteItem):
                        _deleted.Add(((BaseItem)args[0]!).Id);
                        return null;
                    default:
                        throw new NotSupportedException(method);
                }
            }
        );
        var persistence = Fake.Of<IItemPersistenceService>((_, _) => null);
        var manager = new GelatoManager(
            NullLoggerFactory.Instance,
            null!,
            null!,
            persistence,
            null!,
            new MemoryCache(new MemoryCacheOptions()),
            library,
            null!,
            null!,
            Fake.Of<IUserManager>(
                (_, _) => Array.Empty<Jellyfin.Database.Implementations.Entities.User>()
            ),
            null!,
            null!,
            null!,
            null!,
            null!
        );
        return new PurgeGelatoStreamsTask(
            library,
            persistence,
            Fake.Of<ISessionManager>((_, _) => sessions()),
            NullLogger<PurgeGelatoStreamsTask>.Instance,
            manager
        ).ExecuteAsync(new Progress<double>(), CancellationToken.None);
    }

    private static IEnumerable<Guid> Ids(params IEnumerable<Movie>[] rows) =>
        rows.SelectMany(r => r).Select(r => r.Id).Order();

    [Fact]
    public async Task Without_a_player_every_version_goes()
    {
        await Purge(Session(null));
        Assert.Equal(Ids(_playedRows, _otherRows), _deleted.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_playing_or_paused_keeps_all_versions_of_its_title(bool paused)
    {
        await Purge(Session(_playedRows[0].Id, paused: paused));
        Assert.Equal(Ids(_otherRows), _deleted.Order());
        Assert.All(_playedRows, r => Assert.Equal(_played.Id, r.PrimaryVersionId));
    }

    [Fact]
    public async Task A_player_that_reports_the_movie_keeps_its_versions()
    {
        await Purge(Session(null), Session(_played.Id, _playedRows[1].Id.ToString("N")));
        Assert.Equal(Ids(_otherRows), _deleted.Order());
    }

    [Fact]
    public async Task A_version_known_only_by_its_media_source_is_kept()
    {
        // Not linked to a movie yet, so only the media source names it.
        var unlinked = Row(null);
        await Purge(() => [Session(Guid.NewGuid(), unlinked.Id.ToString("N"))], unlinked);
        Assert.Equal(Ids(_playedRows, _otherRows), _deleted.Order());
    }

    [Fact]
    public async Task A_title_that_starts_playing_during_the_purge_is_kept()
    {
        await Purge(() => _deleted.Count == 0 ? [] : [Session(_other.Id)]);
        Assert.Equal(Ids(_playedRows), _deleted.Order());
    }

    [Fact]
    public async Task Sessions_that_cannot_be_read_stop_the_purge_before_it_deletes_anything()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Purge(() => throw new InvalidOperationException("no sessions"))
        );
        Assert.Empty(_deleted);
    }
}

/// <summary>A Jellyfin interface answered by one function: method name and arguments in.</summary>
public class Fake : DispatchProxy
{
    private Func<string, object?[], object?> _answer = null!;

    public static T Of<T>(Func<string, object?[], object?> answer)
        where T : class
    {
        var proxy = Create<T, Fake>();
        ((Fake)(object)proxy)._answer = answer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        _answer(method!.Name, args ?? []);
}
