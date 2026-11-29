using System.Diagnostics;
using System.Collections.Concurrent;
using Cuepoint.Audio.Analysis;

namespace Cuepoint.Music;

/// <summary>
/// Analyses the library's songs in the background as they're asked for, a few at a time, and records the results in
/// a <see cref="LibraryDatabase"/>, saving it whenever one comes in. The most recent request goes first, so the songs
/// on screen now come before ones scrolled past earlier. Call <see cref="Request"/>, <see cref="ProgressOf"/> and
/// <see cref="Update"/> from the UI thread only.
/// </summary>
sealed class LibraryAnalyser : IDisposable
{
    public const int MAX_CONCURRENT = 4;

    /// <summary>
    /// A song was analysed, or failed to be; raised from <see cref="Update"/>.
    /// </summary>
    public event Action<Song>? Analysed;

    /// <summary>
    /// Why the database couldn't be saved last time, if it couldn't.
    /// </summary>
    public string? SaveError { get; private set; }

    public LibraryDatabase Database { get; }

    /// <summary>
    /// Songs being analysed right now, never more than the number of workers.
    /// </summary>
    public int ActiveCount => _active.Values.Count(job => !job.IsDone);

    public int QueuedCount
    {
        get
        {
            lock (_lock)
                return _queue.Count;
        }
    }

    /// <summary>
    /// Whether songs queued with <see cref="QueueAll"/> are still waiting or being analysed.
    /// </summary>
    public bool IsBulkActive => _bulk.Count > 0;

    /// <summary>
    /// How many songs the current <see cref="QueueAll"/> run has to analyse, and how many of them are done; both 0
    /// when none is running.
    /// </summary>
    public int BulkTotal { get; private set; }

    public int BulkDone { get; private set; }

    sealed class Job
    {
        public volatile float Progress;

        /// <summary>
        /// Its worker has moved on, though <see cref="Update"/> may not have collected the result yet.
        /// </summary>
        public volatile bool IsDone;
    }

    readonly object _lock = new();

    bool _savePending;
    long _lastSave;

    /// <summary>
    /// The least time between saving what's been analysed.
    /// </summary>
    public TimeSpan SaveInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Songs waiting, the next at the end. Guarded by <see cref="_lock"/>.
    /// </summary>
    readonly List<Song> _queue = [];

    /// <summary>
    /// Every song asked for that hasn't had its result applied: waiting, being analysed, or finished. UI thread only.
    /// </summary>
    readonly HashSet<Song> _requested = [];

    /// <summary>
    /// Songs already looked up in the database, so each is looked up once. UI thread only.
    /// </summary>
    readonly HashSet<Song> _lookedUp = [];

    /// <summary>
    /// Songs from <see cref="QueueAll"/> not yet analysed. UI thread only.
    /// </summary>
    readonly HashSet<Song> _bulk = [];

    readonly ConcurrentDictionary<Song, Job> _active = new();
    readonly ConcurrentQueue<(Song Song, TrackAnalysis? Analysis, string? Error)> _finished = new();
    readonly CancellationTokenSource _stop = new();
    readonly Thread[] _workers;
    bool _stopping;

    /// <summary>
    /// Puts what <paramref name="database"/> already knows onto <paramref name="songs"/>, and starts
    /// <paramref name="workers"/> threads to analyse more as they're asked for.
    /// </summary>
    public LibraryAnalyser(IEnumerable<Song> songs, LibraryDatabase database, int workers = MAX_CONCURRENT)
    {
        Database = database;
        LookUp(songs);

        // Below normal priority, so decoding four songs at once never gets in the way of drawing or the audio.
        _workers = Enumerable
            .Range(1, workers)
            .Select(i => new Thread(Work)
            {
                Name = $"Analysis {i}",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            })
            .ToArray();
        foreach (var worker in _workers)
            worker.Start();
    }

    /// <summary>
    /// Asks for <paramref name="song"/> to be analysed, ahead of everything already waiting. Does nothing if it's
    /// already analysed, failed, or being analysed now.
    /// </summary>
    public void Request(Song song) => Request([song]);

    /// <summary>
    /// Keeps every worker busy while nothing else is going on: asks for as many of the first of
    /// <paramref name="songs"/> that need it as there are workers free, <paramref name="atOnce"/> at most being
    /// analysed or waiting, which is the number of workers unless given. Returns the songs asked for. Once none is
    /// left unanalysed, the first analysed before energy was worked out are analysed again for it, keeping a grid
    /// fixed by hand.
    /// </summary>
    public IReadOnlyList<Song> RequestIdle(IEnumerable<Song> songs, int? atOnce = null)
    {
        var free = (atOnce ?? _workers.Length) - ActiveCount - QueuedCount;
        if (free <= 0)
            return [];
        var unanalysed = new List<Song>();
        var withoutEnergy = new List<Song>();
        var anyUnanalysed = false;
        foreach (var song in songs)
        {
            lock (_lock)
                LookUp(song);
            if (song.AnalysisError is not null)
                continue;
            if (song.Analysis is null)
                anyUnanalysed = true;
            // Waiting or being analysed already, from an earlier call or the list on screen.
            if (_requested.Contains(song) || _active.ContainsKey(song))
                continue;
            if (song.Analysis is null)
            {
                unanalysed.Add(song);
                if (unanalysed.Count == free)
                    break;
            }
            else if (song.Analysis.Energy is null && withoutEnergy.Count < free)
                withoutEnergy.Add(song);
        }
        if (unanalysed.Count > 0)
        {
            Request(unanalysed);
            return unanalysed;
        }
        if (anyUnanalysed || withoutEnergy.Count == 0)
            return [];
        Reanalyse(withoutEnergy);
        return withoutEnergy;
    }

    /// <summary>
    /// Analyses <paramref name="songs"/> again, analysed already or not, ahead of everything waiting. Each keeps its
    /// analysis until the new one's in, and a beat grid fixed by hand stays fixed. Songs being analysed right now are
    /// left to finish. Returns how many were queued.
    /// </summary>
    public int Reanalyse(IReadOnlyList<Song> songs)
    {
        lock (_lock)
        {
            var queued = 0;
            for (var i = songs.Count - 1; i >= 0; i--)
            {
                var song = songs[i];
                _lookedUp.Add(song);
                if (_active.ContainsKey(song))
                    continue;
                _queue.Remove(song);
                _requested.Add(song);
                _queue.Add(song);
                queued++;
            }
            if (queued > 0)
                Monitor.PulseAll(_lock);
            return queued;
        }
    }

    /// <summary>
    /// Asks for <paramref name="songs"/> to be analysed, ahead of everything already waiting and in the order given,
    /// such as the rows on screen from the top down. All are queued before any worker takes one, so the first is
    /// started first.
    /// </summary>
    public void Request(IReadOnlyList<Song> songs)
    {
        lock (_lock)
        {
            if (AlreadyFirst(songs))
                return;
            var added = false;
            for (var i = songs.Count - 1; i >= 0; i--)
            {
                var song = songs[i];
                // Songs from outside the library may have been analysed in an earlier run; and another copy of the
                // same song (the library's, and a folder's list's, say) may have been analysed since it was looked up.
                LookUp(song);
                if (song.Analysis is null && song.AnalysisError is null && Database.TryGet(song, out var known, out var knownError))
                    (song.Analysis, song.AnalysisError) = (known, knownError);
                if (song.Analysis is not null || song.AnalysisError is not null)
                    continue;
                // Already asked for and not waiting means it's being analysed or just finished.
                if (!_queue.Remove(song) && !_requested.Add(song))
                    continue;
                _queue.Add(song);
                added = true;
            }
            if (added)
                Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// Whether <paramref name="songs"/> that need analysing are next in the queue already, in that order, as they are
    /// from one frame to the next, so there's nothing to move. Finds that without searching the queue.
    /// </summary>
    bool AlreadyFirst(IReadOnlyList<Song> songs)
    {
        var next = _queue.Count - 1;
        for (var i = 0; i < songs.Count; i++)
        {
            var song = songs[i];
            LookUp(song);
            if (song.Analysis is not null || song.AnalysisError is not null || _active.ContainsKey(song))
                continue;
            if (next < 0 || _queue[next] != song)
                return false;
            next--;
        }
        return true;
    }

    /// <summary>
    /// Queues every one of <paramref name="songs"/> that needs analysing, in order, behind everything already waiting,
    /// so songs scrolled into view still go first. Its progress is <see cref="BulkDone"/> of <see cref="BulkTotal"/>;
    /// queued again while one's running, the songs join it. Returns how many songs were added.
    /// </summary>
    public int QueueAll(IReadOnlyList<Song> songs)
    {
        lock (_lock)
        {
            var queueing = new List<Song>();
            var added = 0;
            foreach (var song in songs)
            {
                LookUp(song);
                if (song.Analysis is not null || song.AnalysisError is not null || !_bulk.Add(song))
                    continue;
                added++;
                // Already asked for means it's waiting, being analysed, or just finished; it counts either way.
                if (_requested.Add(song))
                    queueing.Add(song);
            }

            // The next to go is at the end, so the first of these goes last into the front.
            queueing.Reverse();
            _queue.InsertRange(0, queueing);
            BulkTotal += added;
            if (queueing.Count > 0)
                Monitor.PulseAll(_lock);
            return added;
        }
    }

    /// <summary>
    /// Stops the <see cref="QueueAll"/> run: its songs still waiting are taken out of the queue, though any being
    /// analysed now finish. Songs on screen are asked for again as usual. Returns how many were left unanalysed.
    /// </summary>
    public int CancelBulk()
    {
        lock (_lock)
        {
            var left = _bulk.Count;
            _queue.RemoveAll(song =>
            {
                if (!_bulk.Contains(song))
                    return false;
                _requested.Remove(song);
                return true;
            });
            _bulk.Clear();
            BulkTotal = BulkDone = 0;
            return left;
        }
    }

    /// <summary>
    /// Puts what the database already knows onto <paramref name="songs"/>, such as a new library folder's, so the
    /// filters see their analyses before they're scrolled to.
    /// </summary>
    public void LookUp(IEnumerable<Song> songs)
    {
        lock (_lock)
        {
            foreach (var song in songs)
                LookUp(song);
        }
    }

    /// <summary>
    /// Puts what the database knows about <paramref name="song"/> on it, the first time it's seen: its analysis, and
    /// the names from its tags until they're read again.
    /// </summary>
    void LookUp(Song song)
    {
        if (!_lookedUp.Add(song))
            return;
        if (Database.TryGet(song, out var analysis, out var error))
            (song.Analysis, song.AnalysisError) = (analysis, error);
        if (!song.HasTags && Database.TryGetNames(song, out var title, out var artist, out var album, out var genre))
        {
            song.Genre = genre ?? song.Genre;
            song.Title = title ?? song.Title;
            song.Artist = artist ?? song.Artist;
            song.Album = album ?? song.Album;
        }
        song.Notes = Database.GetNotes(song.Path);
    }

    /// <summary>
    /// Puts what the database knows on every song it's been put on, again: after the tempo range is changed, say.
    /// </summary>
    public void LookAgainAll()
    {
        lock (_lock)
        {
            var songs = _lookedUp.ToList();
            _lookedUp.Clear();
            foreach (var song in songs)
                LookUp(song);
        }
    }

    /// <summary>
    /// Puts what the database knows about <paramref name="song"/> on it again, after that's changed.
    /// </summary>
    public void LookAgain(Song song)
    {
        lock (_lock)
        {
            _lookedUp.Remove(song);
            LookUp(song);
        }
    }

    /// <summary>
    /// Has the database saved along with the next analysis results, soon, without holding anything up.
    /// </summary>
    public void SaveSoon() => _savePending = true;

    /// <summary>
    /// How far through analysing <paramref name="song"/> it is, from 0 to 1, while it's being analysed.
    /// </summary>
    public float? ProgressOf(Song song) => _active.TryGetValue(song, out var job) ? job.Progress : null;

    /// <summary>
    /// Puts finished analyses on their songs and into the database, raising <see cref="Analysed"/> for each, and
    /// saves the database if anything changed. Call once a frame; returns how many songs were updated.
    /// </summary>
    public int Update()
    {
        var updated = 0;
        while (_finished.TryDequeue(out var finished))
        {
            var song = finished.Song;
            _active.TryRemove(song, out _);
            lock (_lock)
                _requested.Remove(song);

            if (finished.Analysis is { } analysis)
            {
                // Kept as analysed; the song gets its grid as fixed by hand, if it was.
                Database.Set(song, analysis);
                song.Analysis = Database.WithEdits(song.Path, analysis);
                // Analysed again, it may have failed before.
                song.AnalysisError = null;
            }
            else
            {
                song.Analysis = null;
                song.AnalysisError = finished.Error ?? "Analysis failed";
                Database.SetFailed(song, song.AnalysisError);
            }
            updated++;
            if (_bulk.Remove(song))
            {
                BulkDone++;
                if (_bulk.Count == 0)
                    BulkTotal = BulkDone = 0;
            }
            Analysed?.Invoke(song);

            // Any other copy of the same song waiting has the same result, rather than being analysed again.
            List<Song> twins;
            lock (_lock)
            {
                twins = _queue.Where(other => other != song && string.Equals(other.Path, song.Path, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var twin in twins)
                {
                    _queue.Remove(twin);
                    _requested.Remove(twin);
                }
            }
            foreach (var twin in twins)
            {
                (twin.Analysis, twin.AnalysisError) = (song.Analysis, song.AnalysisError);
                updated++;
                if (_bulk.Remove(twin))
                {
                    BulkDone++;
                    if (_bulk.Count == 0)
                        BulkTotal = BulkDone = 0;
                }
                Analysed?.Invoke(twin);
            }
        }

        // Saved in the background and no more often than this, as the whole file's written each time. What's not saved
        // yet is saved as the app closes; a failed save is kept in memory, and tried again with the next result.
        if (updated > 0)
            _savePending = true;
        if (Database.FinishSave(out var saveError))
            SaveError = saveError;
        if (_savePending && !Database.IsSaving && Stopwatch.GetElapsedTime(_lastSave) >= SaveInterval)
        {
            _savePending = false;
            _lastSave = Stopwatch.GetTimestamp();
            Database.BeginSave();
        }
        return updated;
    }

    void Work()
    {
        var stop = _stop.Token;
        while (true)
        {
            Song song;
            var job = new Job();
            lock (_lock)
            {
                while (_queue.Count == 0 && !_stopping)
                    Monitor.Wait(_lock);
                if (_stopping)
                    return;
                song = _queue[^1];
                _queue.RemoveAt(_queue.Count - 1);
                // Inside the lock, so a song is always either waiting or active, never briefly neither.
                _active[song] = job;
            }

            try
            {
                var analysis = TrackAnalyzer.Analyse(song.Path, progress => job.Progress = progress, stop);
                _finished.Enqueue((song, analysis, null));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _finished.Enqueue((song, null, e.GetBaseException().Message));
            }
            finally
            {
                job.IsDone = true;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _stopping = true;
            Monitor.PulseAll(_lock);
        }
        _stop.Cancel();
        foreach (var worker in _workers)
            worker.Join();
        _stop.Dispose();
    }
}
