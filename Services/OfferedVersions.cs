namespace Gelato.Services;

/// <summary>
/// Remembers which versions (stream rows) of a movie/episode were handed to which user, so a
/// lookup or purge between a page's answer and the first playback report doesn't delete the one
/// the player is about to ask for. In memory only: a restart forgets it, which costs nothing but
/// that protection.
/// </summary>
/// <remarks>
/// Reopening the page extends the time of the versions the add-on lists. One it no longer lists
/// keeps the time it has and is left out of the page after it, or a title opened now and then
/// would keep it for good. Only playback extends that one.
/// </remarks>
public sealed class OfferedVersions(TimeProvider? clock = null)
{
    /// <summary>
    /// How long a version stays after it was offered: a page left open for a while before Play.
    /// Under the default <c>StreamTTL</c> (an hour), so the visit that makes the next lookup
    /// normally finds it over.
    /// </summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);

    /// <summary>Movies/episodes remembered; past it the ones offered longest ago are forgotten.</summary>
    public const int MaxTitles = 1000;

    /// <summary>
    /// Play sessions remembered per user and title: enough for a few devices, each of which starts
    /// a new one when it switches a track, say.
    /// </summary>
    private const int MaxPlaySessions = 10;

    private sealed class Title
    {
        public DateTimeOffset LastOffered;
        public readonly Dictionary<Guid, Viewer> Viewers = [];
    }

    private sealed class Viewer
    {
        /// <summary>When each version was last offered.</summary>
        public readonly Dictionary<Guid, DateTimeOffset> Offered = [];

        /// <summary>Kept versions the user's last lookup didn't list.</summary>
        public readonly HashSet<Guid> Unlisted = [];

        /// <summary>The version offered under the movie/episode's own id, and when.</summary>
        public Guid First;
        public DateTimeOffset FirstOffered;

        /// <summary>The play sessions of the user's last playback info answers.</summary>
        public readonly List<string> PlaySessions = [];
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Title> _titles = [];

    /// <summary>
    /// The user's versions in the order to list them: the listed ones, then the kept ones. The
    /// first is played by the movie/episode's id, so the one offered under that id stays first
    /// for as long as it is kept, whatever order a lookup brought since.
    /// </summary>
    /// <param name="versions">The versions the user has, in the add-on's order.</param>
    /// <param name="offer">
    /// The answer is a page: what it lists is remembered, and a kept version whose time is over
    /// is left out. A player still finds that one while its row exists.
    /// </param>
    /// <param name="isPlaying">
    /// Whether the title is being played, which holds everything as it is. Asked only when some
    /// time is over.
    /// </param>
    public IReadOnlyList<Guid> Arrange(
        Guid titleId,
        Guid userId,
        IReadOnlyList<Guid> versions,
        bool offer,
        Func<bool> isPlaying
    )
    {
        lock (_lock)
        {
            if ((offer ? GetOrAdd(titleId, userId) : Find(titleId, userId)) is not { } viewer)
                return versions;

            var playing = new Lazy<bool>(isPlaying);
            var ordered = versions
                .Where(v => !offer || !IsOver(viewer, v) || playing.Value)
                .OrderBy(viewer.Unlisted.Contains)
                .ToList();

            var first = ordered.FirstOrDefault();
            if (
                viewer.First != first
                && ordered.Contains(viewer.First)
                && (IsRecent(viewer.FirstOffered) || playing.Value)
            )
            {
                ordered.Remove(viewer.First);
                ordered.Insert(0, viewer.First);
            }
            else if (offer)
            {
                viewer.First = first;
                viewer.FirstOffered = _clock.GetUtcNow();
            }

            if (offer)
            {
                foreach (var gone in viewer.Offered.Keys.Except(versions).ToList())
                    viewer.Offered.Remove(gone);
                viewer.Unlisted.IntersectWith(versions);
                foreach (var version in ordered.Where(v => !viewer.Unlisted.Contains(v)))
                    viewer.Offered[version] = _clock.GetUtcNow();
            }

            return ordered;
        }
    }

    /// <summary>
    /// A playback info answer hands the user this version, under the movie/episode's own id when
    /// <paramref name="asFirst"/>.
    /// </summary>
    public void OfferToPlay(Guid titleId, Guid userId, Guid version, bool asFirst)
    {
        lock (_lock)
        {
            var viewer = GetOrAdd(titleId, userId);
            viewer.Offered[version] = _clock.GetUtcNow();
            if (!asFirst)
                return;
            viewer.First = version;
            viewer.FirstOffered = _clock.GetUtcNow();
        }
    }

    /// <summary>The play session a playback info answer gave the user for this title.</summary>
    public void SetPlaySession(Guid titleId, Guid userId, string playSessionId)
    {
        lock (_lock)
        {
            var sessions = GetOrAdd(titleId, userId).PlaySessions;
            sessions.Add(playSessionId);
            if (sessions.Count > MaxPlaySessions)
                sessions.RemoveAt(0);
        }
    }

    /// <summary>
    /// The version a request that names no user gets under the movie/episode's own id, or null for
    /// the add-on's first one. A player may ask for the stream without a token, and must get the
    /// version its playback info described.
    /// </summary>
    /// <remarks>
    /// The play session tells whose request it is, for as long as it is remembered: what playback
    /// info described doesn't change with time. Without one it is the version everybody has who
    /// was offered one lately or plays the title. When theirs differ nothing says which is meant,
    /// and the add-on's first version is as good a guess as any: it is what a new visitor gets,
    /// and choosing one user's would only move the mistake to another.
    /// </remarks>
    /// <param name="playing">The users who play the title. Asked only when some time is over.</param>
    public Guid? FirstWithoutUser(
        Guid titleId,
        string? playSessionId,
        Func<IReadOnlySet<Guid>> playing
    )
    {
        lock (_lock)
        {
            if (!_titles.TryGetValue(titleId, out var title))
                return null;

            var offered = title.Viewers.Where(v => v.Value.First != Guid.Empty).ToList();
            if (
                playSessionId is not null
                && offered.Find(v => v.Value.PlaySessions.Contains(playSessionId)).Value
                    is { } viewer
            )
            {
                return viewer.First;
            }

            var players = new Lazy<IReadOnlySet<Guid>>(playing);
            var firsts = offered
                .Where(v => IsRecent(v.Value.FirstOffered) || players.Value.Contains(v.Key))
                .Select(v => v.Value.First)
                .Distinct()
                .ToList();
            return firsts.Count == 1 ? firsts[0] : null;
        }
    }

    /// <summary>
    /// What the user's lookup listed, and which versions stay although it didn't list them.
    /// </summary>
    public void SetListed(
        Guid titleId,
        Guid userId,
        IEnumerable<Guid> listed,
        IEnumerable<Guid> unlisted
    )
    {
        lock (_lock)
        {
            if (Find(titleId, userId) is not { } viewer)
                return;
            viewer.Unlisted.ExceptWith(listed);
            viewer.Unlisted.UnionWith(unlisted);
        }
    }

    /// <summary>Whether the version was offered to the user lately.</summary>
    public bool IsOffered(Guid titleId, Guid userId, Guid version)
    {
        lock (_lock)
            return Find(titleId, userId) is { } viewer && IsRecent(viewer, version);
    }

    /// <summary>
    /// Whether the version, or any version of the title, was offered to anyone lately.
    /// </summary>
    public bool IsOffered(Guid titleId, Guid? version = null)
    {
        lock (_lock)
        {
            return _titles.TryGetValue(titleId, out var title)
                && title.Viewers.Values.Any(viewer =>
                    version is { } id
                        ? IsRecent(viewer, id)
                        : viewer.Offered.Values.Any(IsRecent)
                );
        }
    }

    /// <summary>Whether the version is only there until the next lookup: not listed, time over.</summary>
    public bool IsOver(Guid titleId, Guid userId, Guid version)
    {
        lock (_lock)
            return Find(titleId, userId) is { } viewer && IsOver(viewer, version);
    }

    private bool IsOver(Viewer viewer, Guid version) =>
        viewer.Unlisted.Contains(version) && !IsRecent(viewer, version);

    private bool IsRecent(Viewer viewer, Guid version) =>
        viewer.Offered.TryGetValue(version, out var at) && IsRecent(at);

    private bool IsRecent(DateTimeOffset at) => _clock.GetUtcNow() - at < KeptFor;

    private Viewer? Find(Guid titleId, Guid userId) =>
        _titles.TryGetValue(titleId, out var title) ? title.Viewers.GetValueOrDefault(userId) : null;

    private Viewer GetOrAdd(Guid titleId, Guid userId)
    {
        if (!_titles.TryGetValue(titleId, out var title))
        {
            if (_titles.Count >= MaxTitles)
                _titles.Remove(_titles.MinBy(t => t.Value.LastOffered).Key);
            _titles[titleId] = title = new Title();
        }

        title.LastOffered = _clock.GetUtcNow();
        if (!title.Viewers.TryGetValue(userId, out var viewer))
            title.Viewers[userId] = viewer = new Viewer();
        return viewer;
    }
}
