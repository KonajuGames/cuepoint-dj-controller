using Brutal.Numerics;
using Cuepoint.Audio;
using Cuepoint.Audio.Analysis;
using Cuepoint.Audio.Stems;

namespace Cuepoint.Music;

/// <summary>
/// A deck's song's sections, intro to outro, as worked out from its sound (see <see cref="StructureDetector"/>) or as
/// set by hand, and the changing of them: while <see cref="Unlocked"/>, the waveforms let the borders between them be
/// dragged, and a section right-clicked to change its kind or split it. Changes are saved with the song, and can be
/// undone. UI thread only.
/// </summary>
sealed class StructureEditor(Deck deck, LibraryDatabase database)
{
    public Deck Deck { get; } = deck;

    /// <summary>
    /// Whether the sections can be changed on the waveforms. Locked to start with, so a set isn't changed by a slip.
    /// </summary>
    public bool Unlocked { get; set; }

    /// <summary>
    /// What's happened, worth a line on the status bar.
    /// </summary>
    public event Action<string>? Log;

    /// <summary>
    /// A song's sections were changed: its path, and what they'd been set to by hand before, for undoing; null if they
    /// were as analysed.
    /// </summary>
    public event Action<string, IReadOnlyList<SongSection>?>? Edited;

    /// <summary>
    /// A section was right-clicked while unlocked, at this many seconds into the song, at that point on screen: for a
    /// menu of what it can be, and to split it.
    /// </summary>
    public event Action<StructureEditor, double, float2>? MenuRequested;

    // The song's sections as last worked out, and what from, to be worked out again only when that changes.
    (string? Path, TrackAnalysis? Analysis, DetailWaveform? Detail, double Duration, IReadOnlyList<SongSection>? Edited, SongStems? Stems, SongStructure? Structure) _cache;

    // A border being dragged: the song, its sections as the drag began, which border, and where it's got to.
    (string Path, SongStructure Start, int Border, SongStructure Now)? _drag;

    /// <summary>
    /// The deck's song's sections: as set by hand if they have been, otherwise as worked out from its sound, and its
    /// vocals once its stems are on the deck (those already on disk are put there as it loads; it's never separated for
    /// this); mid-drag, as they'd be. Null without a song analysed, with its waveform.
    /// </summary>
    public SongStructure? Structure
    {
        get
        {
            if (_drag is { } drag && drag.Path == Deck.FilePath)
                return drag.Now;
            var (path, analysis, detail, duration, stems) = (Deck.FilePath, Deck.Analysis, Deck.Detail, Deck.Duration.TotalSeconds, Deck.Stems);
            var edited = path is null ? null : database.GetStructure(path);
            if (
                _cache.Path != path
                || _cache.Analysis != analysis
                || _cache.Detail != detail
                || _cache.Duration != duration
                || _cache.Edited != edited
                || _cache.Stems != stems
            )
                _cache = (path, analysis, detail, duration, edited, stems, WorkOut(analysis, detail, duration, edited, stems));
            return _cache.Structure;
        }
    }

    /// <summary>
    /// Whether the deck's song's sections have been set by hand.
    /// </summary>
    public bool IsEdited => Deck.FilePath is { } path && database.GetStructure(path) is not null;

    /// <summary>
    /// Whether a border's being dragged.
    /// </summary>
    public bool IsDragging => _drag is not null;

    static SongStructure? WorkOut(TrackAnalysis? analysis, DetailWaveform? detail, double duration, IReadOnlyList<SongSection>? edited, SongStems? stems)
    {
        if (duration <= 0)
            return null;
        if (edited is not null)
            return new SongStructure(edited, duration);
        if (analysis is null || detail is null)
            return null;
        return Analyse(analysis, detail.Between, duration, stems is null ? null : new VocalLevels(stems).Between);
    }

    /// <summary>
    /// A song's sections as worked out from its sound: with the intro and outro the auto-mix would find. Its vocals'
    /// level between two times is <paramref name="vocals"/>, from its stems; null if it hasn't any.
    /// </summary>
    public static SongStructure Analyse(
        TrackAnalysis analysis,
        Func<double, double, (float Peak, float Bass, float Mids, float Treble)> levels,
        double duration,
        Func<double, double, float>? vocals = null
    )
    {
        var song = new MixSong(
            analysis,
            duration,
            0,
            (start, end) =>
            {
                var (peak, bass, mids, treble) = levels(start, end);
                return new BandLevels(peak, bass, mids, treble);
            }
        );
        var (introEnd, outroStart) = TransitionPlanner.Sections(song);
        return StructureDetector.Detect(analysis.Grid, duration, levels, introEnd, outroStart, vocals);
    }

    /// <summary>
    /// <paramref name="seconds"/> on the beat nearest it, if the song has a grid.
    /// </summary>
    double OnBeat(double seconds) =>
        Deck.Analysis?.Grid is { } grid ? Math.Clamp(grid.TimeOfBeat(Math.Round(grid.BeatNumberAt(seconds))), 0, Deck.Duration.TotalSeconds) : seconds;

    /// <summary>
    /// Starts dragging the border at the start of section <paramref name="border"/> (from 1). Returns whether it can
    /// be: only while unlocked, with sections.
    /// </summary>
    public bool BeginDrag(int border)
    {
        if (!Unlocked || Deck.FilePath is not { } path || Structure is not { } structure || border < 1 || border >= structure.Count)
            return false;
        _drag = (path, structure, border, structure);
        return true;
    }

    /// <summary>
    /// The border being dragged is now at <paramref name="seconds"/>, on the nearest beat: kept between the borders
    /// either side, and a section between it and one of them that's left with no length goes. Nothing's saved until
    /// <see cref="EndDrag"/>.
    /// </summary>
    public void DragTo(double seconds)
    {
        if (_drag is not { } drag || drag.Path != Deck.FilePath)
            return;
        var (low, high) = (drag.Start.StartOf(drag.Border - 1), drag.Start.EndOf(drag.Border));
        // Onto a border either side exactly, past it, so the section between can be dragged away even off the beat.
        var at = seconds <= low || seconds >= high ? seconds : OnBeat(seconds);
        _drag = drag with { Now = drag.Start.MoveBorder(drag.Border, at) };
    }

    /// <summary>
    /// Lets go of the border being dragged, saving where it was left.
    /// </summary>
    public void EndDrag()
    {
        if (_drag is not { } drag)
            return;
        _drag = null;
        if (drag.Path != Deck.FilePath || drag.Now.SameAs(drag.Start))
            return;
        var gone = drag.Start.Count - drag.Now.Count;
        Save(drag.Path, drag.Now, gone > 0 ? $"Deck {Deck.Name}: section taken out" : $"Deck {Deck.Name}: section border moved to {Format(drag.Now.StartOf(drag.Border))}");
    }

    /// <summary>
    /// The section was right-clicked at <paramref name="seconds"/>, at <paramref name="at"/> on screen: asks for its
    /// menu while unlocked.
    /// </summary>
    public void RequestMenu(double seconds, float2 at)
    {
        if (Unlocked && Structure is not null)
            MenuRequested?.Invoke(this, seconds, at);
    }

    /// <summary>
    /// Makes the section at <paramref name="seconds"/> a <paramref name="kind"/>.
    /// </summary>
    public void SetKind(double seconds, SectionKind kind)
    {
        if (Deck.FilePath is not { } path || Structure is not { } structure)
            return;
        var index = structure.IndexAt(seconds);
        if (index < 0 || structure.Sections[index].Kind == kind)
            return;
        Save(path, structure.WithKind(index, kind), $"Deck {Deck.Name}: section at {Format(structure.StartOf(index))} is now {SongStructure.Name(kind)}");
    }

    /// <summary>
    /// Cuts the section at <paramref name="seconds"/> in two there, on the nearest beat.
    /// </summary>
    public void Split(double seconds)
    {
        if (Deck.FilePath is not { } path || Structure is not { } structure)
            return;
        var at = OnBeat(seconds);
        var split = structure.SplitAt(at);
        if (split.Count == structure.Count)
        {
            Log?.Invoke($"Deck {Deck.Name}: too near the section's edge to split it there");
            return;
        }
        Save(path, split, $"Deck {Deck.Name}: section split at {Format(at)}");
    }

    /// <summary>
    /// Forgets the sections set by hand, for them to be as worked out from the sound again.
    /// </summary>
    public void Reset()
    {
        if (Deck.FilePath is not { } path || !IsEdited)
            return;
        var before = database.GetStructure(path);
        database.SetStructure(path, null);
        Edited?.Invoke(path, before);
        SaveDatabase();
        Log?.Invoke($"Deck {Deck.Name}: sections back as analysed");
    }

    void Save(string path, SongStructure structure, string said)
    {
        var before = database.GetStructure(path);
        database.SetStructure(path, structure.Sections);
        Edited?.Invoke(path, before);
        SaveDatabase();
        Log?.Invoke(said);
    }

    void SaveDatabase()
    {
        try
        {
            database.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"Couldn't save the sections to {database.FilePath}: {e.Message}");
        }
    }

    static string Format(double seconds) => $"{(int)(seconds / 60)}:{seconds % 60:00.0}";
}
