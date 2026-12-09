using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Cuepoint.Requests;

/// <summary>
/// Where a song request has got to.
/// </summary>
enum RequestState
{
    /// <summary>Asked for, not yet acted on.</summary>
    Waiting,

    /// <summary>Put on Up next, to come in later.</summary>
    UpNext,

    /// <summary>Loaded onto a deck.</summary>
    Played,

    /// <summary>Turned down.</summary>
    TurnedDown,
}

/// <summary>
/// A song a guest asked for.
/// </summary>
/// <param name="Guest">The phone it came from, as its cookie has it; never shown.</param>
/// <param name="Name">The name they gave, or empty.</param>
sealed record SongRequest(int Number, string Path, string Title, string Artist, string Guest, string Name, DateTime At)
{
    public RequestState State { get; set; } = RequestState.Waiting;

    /// <summary>
    /// Whether it's still to be played: waiting, or on Up next.
    /// </summary>
    public bool IsOpen => State is RequestState.Waiting or RequestState.UpNext;
}

/// <summary>
/// A song guests can ask for: what they see of it, and the file, which they don't.
/// </summary>
/// <param name="Id">What the page asks for it by: a hash of its path, so the path isn't shown.</param>
sealed record RequestableSong(string Id, string Path, string Title, string Artist, TimeSpan? Duration)
{
    internal string Words { get; } = SongRequests.Fold($"{Artist} {Title}");
}

/// <summary>
/// What's been asked for, and the songs there are to ask for. Guests' phones ask through <see cref="RequestServer"/>,
/// on its threads; the app sets the songs, takes in new requests and marks them as it acts on them. Each phone can
/// have <see cref="PerPhone"/> requests open at once.
/// </summary>
sealed class SongRequests
{
    /// <summary>
    /// The most results a search gives.
    /// </summary>
    public const int RESULTS = 40;

    /// <summary>
    /// The most requests open at once, from every phone.
    /// </summary>
    public const int MAX_OPEN = 100;

    /// <summary>
    /// The longest name a guest can give.
    /// </summary>
    public const int NAME_LENGTH = 30;

    readonly Lock _lock = new();
    readonly List<SongRequest> _requests = [];
    IReadOnlyList<RequestableSong> _songs = [];
    Dictionary<string, RequestableSong> _byId = [];
    int _taken;

    /// <summary>
    /// How many requests each phone can have open at once.
    /// </summary>
    public int PerPhone { get; set; } = 3;

    /// <summary>
    /// Goes up with each change, so the app knows to show them again.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>
    /// Sets the songs there are to ask for.
    /// </summary>
    public void SetSongs(IEnumerable<(string Path, string Title, string Artist, TimeSpan? Duration)> songs)
    {
        var list = songs
            .Select(song => new RequestableSong(IdOf(song.Path), song.Path, song.Title, song.Artist, song.Duration))
            .DistinctBy(song => song.Id)
            .OrderBy(song => song.Artist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(song => song.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var byId = list.ToDictionary(song => song.Id);
        lock (_lock)
            (_songs, _byId) = (list, byId);
    }

    /// <summary>
    /// A song's id: its path, ignoring case, hashed.
    /// </summary>
    public static string IdOf(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..16];

    /// <summary>
    /// Lower case, without accents, so "Beyonce" finds "Beyoncé".
    /// </summary>
    internal static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    /// <summary>
    /// The songs whose artist and title have every word of <paramref name="query"/>; none for an empty one.
    /// </summary>
    public IReadOnlyList<RequestableSong> Search(string query)
    {
        var words = Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return [];
        IReadOnlyList<RequestableSong> songs;
        lock (_lock)
            songs = _songs;
        return songs.Where(song => words.All(word => song.Words.Contains(word, StringComparison.Ordinal))).Take(RESULTS).ToList();
    }

    /// <summary>
    /// <paramref name="guest"/>'s request for the song <paramref name="id"/>, or why it can't be.
    /// </summary>
    public (SongRequest? Request, string Message) Ask(string guest, string name, string id)
    {
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > NAME_LENGTH)
            name = name[..NAME_LENGTH].TrimEnd();
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var song))
                return (null, "That song isn't here any more");
            var open = _requests.Where(request => request.IsOpen).ToList();
            if (open.Any(request => request.Guest == guest && request.Path == song.Path))
                return (null, "You've asked for that one already");
            if (open.Count(request => request.Guest == guest) >= PerPhone)
                return (null, PerPhone == 1 ? "You've a request waiting already: one at a time" : $"You've {PerPhone} requests waiting already: wait for one to be played");
            if (open.Count >= MAX_OPEN)
                return (null, "There are too many requests waiting: try again later");
            var request = new SongRequest(_requests.Count + 1, song.Path, song.Title, song.Artist, guest, name, DateTime.Now);
            _requests.Add(request);
            Version++;
            return (request, "Asked for");
        }
    }

    /// <summary>
    /// <paramref name="guest"/>'s requests, newest first.
    /// </summary>
    public IReadOnlyList<SongRequest> Of(string guest)
    {
        lock (_lock)
            return _requests.Where(request => request.Guest == guest).Reverse().Select(request => request with { }).ToList();
    }

    /// <summary>
    /// The requests still to be played, oldest first.
    /// </summary>
    public IReadOnlyList<SongRequest> Open
    {
        get
        {
            lock (_lock)
                return _requests.Where(request => request.IsOpen).Select(request => request with { }).ToList();
        }
    }

    /// <summary>
    /// The requests made since this was last asked, oldest first.
    /// </summary>
    public IReadOnlyList<SongRequest> TakeNew()
    {
        lock (_lock)
        {
            var news = _requests.Skip(_taken).Select(request => request with { }).ToList();
            _taken = _requests.Count;
            return news;
        }
    }

    /// <summary>
    /// Moves the open requests for the song at <paramref name="path"/> on to <paramref name="state"/>; returns how many
    /// there were.
    /// </summary>
    public int Mark(string path, RequestState state)
    {
        lock (_lock)
        {
            var marked = 0;
            foreach (var request in _requests)
            {
                if (request.IsOpen && request.State != state && string.Equals(request.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    request.State = state;
                    marked++;
                }
            }
            if (marked > 0)
                Version++;
            return marked;
        }
    }
}
