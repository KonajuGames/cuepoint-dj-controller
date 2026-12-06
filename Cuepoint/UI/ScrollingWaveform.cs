using Brutal.Numerics;
using Cuepoint.Audio;
using Cuepoint.Audio.Analysis;
using Cuepoint.Music;

namespace Cuepoint.UI;

/// <summary>
/// How the scrolling waveforms are coloured.
/// </summary>
enum WaveformColours
{
    /// <summary>
    /// In the deck's colour, darker where bass dominates and brighter where treble does.
    /// </summary>
    Deck,

    /// <summary>
    /// In three colours mixed by how much of each band there is: bass red, mids green and treble blue.
    /// </summary>
    ThreeBand,

    /// <summary>
    /// In the colour of the song's section there (intro, verse, chorus and so on), darker where bass dominates and
    /// brighter where treble does, over the section's colour faintly, with its name.
    /// </summary>
    Structure,
}

/// <summary>
/// A deck's song as a waveform scrolling past a fixed line in the middle, which is where the deck is playing: what's
/// coming is to the right. Drawn in the deck's colour, darker where bass dominates and brighter where treble does,
/// so kicks, vocals and hi-hats look different, with a lighter core showing the average level inside the peaks, the
/// beat grid over it with a brighter line on each bar, and the deck's hotcues as numbered lines in their colours. Drag
/// it to move through the song, or while it's playing, to push it on or hold it back, as a hand on a record does. While its <see cref="Editor"/> is fixing the grid, a beat's line can be grabbed and
/// dragged onto the music's beat instead, pinning it there, and a pin right-clicked to take it out. Sized by whoever
/// lays it out, with <see cref="FixedSize"/>.
/// </summary>
sealed class ScrollingWaveform : Element
{
    /// <summary>
    /// How close to a beat's line, in pixels either side, grabs it.
    /// </summary>
    const float GRAB = 4;

    /// <summary>
    /// How much a drag on a playing deck bends its speed for each pixel it's held from where it started, and the most
    /// it bends: 100 pixels to the left plays 5% faster.
    /// </summary>
    const double BEND_PER_PIXEL = 0.0005;
    const double MAX_DRAG_BEND = 0.2;

    // A strip at the top and bottom the waveform keeps out of, where the bar lines' tips show clear of it.
    const float TIP_LANE = 5;

    readonly Deck _deck;
    readonly Font _font;
    readonly Font _letterFont;
    double _shown;
    double _lastStep = double.NaN;
    (float X, double Position)? _drag;

    // Where a drag bending a playing deck started.
    float? _bendFrom;
    float2? _pointer;

    // A beat being dragged: how far its time was from the song's under the pointer as it was grabbed, so it doesn't
    // jump to the pointer.
    double? _beatGrabOffset;

    // A section's border being dragged, the same way.
    double? _borderGrabOffset;

    /// <param name="letterFont">The deck's letter in its badge; <paramref name="font"/> if null.</param>
    public ScrollingWaveform(Deck deck, float4 color, Font font, Font? letterFont = null)
    {
        _deck = deck;
        _font = font;
        _letterFont = letterFont ?? font;
        Color = color;
        PressEnded += _ =>
        {
            _drag = null;
            if (_bendFrom is not null)
            {
                _bendFrom = null;
                _deck.Bend = 0;
            }
            if (_beatGrabOffset is not null)
            {
                _beatGrabOffset = null;
                Editor?.EndDrag();
            }
            if (_borderGrabOffset is not null)
            {
                _borderGrabOffset = null;
                Structure?.EndDrag();
            }
        };
    }

    public float2 FixedSize { get; set; } = new(800, 64);

    /// <summary>
    /// How fast it scrolls, in pixels a second as it plays, which is how much time shows: at 100, a 1,200 pixel wide
    /// strip shows 12 seconds' playing. It's the same for every deck whatever its tempo, so two decks in sync scroll
    /// by together with their beats the same distance apart.
    /// </summary>
    public float PixelsPerSecond { get; set; } = 100;

    /// <summary>
    /// How many pixels a second of the song takes: <see cref="PixelsPerSecond"/> squeezed by the tempo fader, since a
    /// deck playing at +5% gets through 1.05 seconds of song a second. (Not by a jog wheel's momentary push, which
    /// would make the grid shiver while nudging.)
    /// </summary>
    float SongPixelsPerSecond => PixelsPerSecond / (float)_deck.TempoRatio;

    public float4 Color { get; set; }

    /// <summary>
    /// What fixes the deck's beat grid by hand: its pins are shown as markers, and while it's active, beats can be
    /// dragged and pins taken out here. None if null.
    /// </summary>
    public GridEditor? Editor { get; set; }

    public float4 Background { get; set; } = AppTheme.Screen;

    public WaveformColours Colours { get; set; }

    /// <summary>
    /// The deck's song's sections, drawn over the waveform in their colours with <see cref="Colours"/> song
    /// structure, with a padlock to unlock them for changing: their borders dragged, and a section right-clicked for
    /// its menu. None if null.
    /// </summary>
    public StructureEditor? Structure { get; set; }

    /// <summary>
    /// The sections, while they're shown.
    /// </summary>
    SongStructure? ShownStructure => Colours == WaveformColours.Structure && _deck.IsLoaded ? Structure?.Structure : null;

    /// <summary>
    /// The padlock's square, top right, while the sections are shown.
    /// </summary>
    (float2 At, float2 Size)? LockBox =>
        ShownStructure is null ? null : (new float2(MathF.Round(ScreenPosition.X + Size.X - LOCK_SIZE - 6), ScreenPosition.Y + 5), new float2(LOCK_SIZE, LOCK_SIZE));

    const float LOCK_SIZE = 18;

    bool OnLock(float2 point) =>
        LockBox is { } box && point.X >= box.At.X && point.X < box.At.X + box.Size.X && point.Y >= box.At.Y && point.Y < box.At.Y + box.Size.Y;

    /// <summary>
    /// The border (by the section it starts) within <see cref="GRAB"/> pixels of <paramref name="x"/>, while the
    /// sections are shown and unlocked and the grid isn't being fixed; null if none.
    /// </summary>
    int? BorderAt(float x)
    {
        if (ShownStructure is not { } structure || Structure is not { Unlocked: true } || Editor is { Active: true })
            return null;
        var centre = MathF.Round(ScreenPosition.X + Size.X / 2);
        int? nearest = null;
        var best = GRAB + 1;
        for (var i = 1; i < structure.Count; i++)
        {
            var distance = MathF.Abs(centre + (float)((structure.StartOf(i) - _shown) * SongPixelsPerSecond) - x);
            if (distance <= best)
                (nearest, best) = (i, distance);
        }
        return nearest;
    }

    /// <summary>
    /// Whether the beat grid's lines are drawn over the waveform. They always are while the grid's being fixed.
    /// </summary>
    public bool ShowBeatGrid { get; set; } = true;

    /// <summary>
    /// The colour of the bar lines' tips, and of the first bar of each four, where phrases start.
    /// </summary>
    public float4 BarTip { get; set; } = AppTheme.BarTip.ToLinear();
    public float4 PhraseTip { get; set; } = AppTheme.PhraseTip.ToLinear();

    /// <summary>
    /// The mouse wheel turned over the waveform, by this many notches, up to zoom in: whoever sets
    /// <see cref="PixelsPerSecond"/> zooms it.
    /// </summary>
    public event Action<float>? Zoomed;

    public override bool Wheel(float2 notches)
    {
        if (notches.Y == 0)
            return false;
        Zoomed?.Invoke(notches.Y);
        return true;
    }

    public override bool IsInteractive => _deck.IsLoaded;

    public override Cursor Cursor =>
        _pointer is { } over && OnLock(over) ? Cursor.Hand
        : _beatGrabOffset is not null || _borderGrabOffset is not null || (_pointer is { } at && (BorderAt(at.X) is not null || BeatAt(at.X) is not null)) ? Cursor.ResizeHorizontal
        : Cursor.Arrow;

    /// <summary>
    /// The song's time at <paramref name="x"/> on screen, as it's drawn.
    /// </summary>
    double TimeAt(float x) => _shown + (x - MathF.Round(ScreenPosition.X + Size.X / 2)) / SongPixelsPerSecond;

    /// <summary>
    /// The beat whose line is within <see cref="GRAB"/> pixels of <paramref name="x"/>, while the grid's being fixed;
    /// null if none, or it isn't.
    /// </summary>
    long? BeatAt(float x)
    {
        if (Editor is not { Active: true } || _deck.Analysis?.Grid is not { } grid)
            return null;
        var beat = (long)Math.Round(grid.BeatNumberAt(TimeAt(x)));
        var lineX = MathF.Round(ScreenPosition.X + Size.X / 2) + (float)((grid.TimeOfBeat(beat) - _shown) * SongPixelsPerSecond);
        return MathF.Abs(lineX - x) <= GRAB ? beat : null;
    }

    /// <summary>
    /// The pin within <see cref="GRAB"/> pixels of <paramref name="x"/>, while the grid's being fixed; null if none.
    /// </summary>
    double? PinAt(float x)
    {
        if (Editor is not { Active: true } editor)
            return null;
        var centre = MathF.Round(ScreenPosition.X + Size.X / 2);
        foreach (var pin in editor.Pins)
        {
            if (MathF.Abs(centre + (float)((pin - _shown) * SongPixelsPerSecond) - x) <= GRAB + 1)
                return pin;
        }
        return null;
    }

    public override float2 Measure() => Size = FixedSize;

    /// <summary>
    /// The deck's position, smoothed: SDL_mixer only moves it on a buffer at a time, which would make the waveform
    /// stutter, so while playing it runs on by the clock and eases toward the deck's figure.
    /// </summary>
    double SmoothedPosition()
    {
        var reported = _deck.Position.TotalSeconds;
        var dt = Clock.Delta(ref _lastStep);
        if (!_deck.IsPlaying || _drag is not null)
            return _shown = reported;

        // The song moves on at the deck's speed, not the clock's.
        _shown += dt * _deck.TempoRatio * (1 + _deck.Bend);
        var behind = reported - _shown;
        if (Math.Abs(behind) > 0.15)
            _shown = reported;
        else
            _shown += behind * Math.Min(1, dt * 8);
        return _shown;
    }

    public override void Draw(Batch batch)
    {
        batch.AddRect(ScreenPosition, Size, Background);
        var middle = MathF.Round(ScreenPosition.Y + Size.Y / 2);
        var half = MathF.Floor(Size.Y / 2) - 2 - TIP_LANE;
        var centre = MathF.Round(ScreenPosition.X + Size.X / 2);
        var width = (int)Size.X;

        if (_deck.Detail is { } detail)
        {
            var position = SmoothedPosition();
            var pps = SongPixelsPerSecond;

            // Columns stay on a fixed grid in song time and the whole lot moves by whole pixels, so the waveform
            // scrolls without the shimmer of re-dividing it every frame.
            var origin = Math.Round(position * pps);
            var structure = ShownStructure;
            if (structure is not null)
                DrawSectionAreas(batch, structure, position, centre);
            var section = -1;
            var (shade, sectionEnd) = (Color, double.NegativeInfinity);
            for (var x = 0; x < width; x++)
            {
                var column = origin + x - (centre - ScreenPosition.X);
                var (peak, bass, mids, treble) = detail.Between(column / pps, (column + 1) / pps);
                if (peak <= 0)
                    continue;

                // In song structure, the colour of the section the column's in.
                if (structure is not null && (section < 0 || column / pps >= sectionEnd))
                {
                    section = structure.IndexAt(column / pps);
                    (shade, sectionEnd) = (AppTheme.SectionColor(structure.Sections[section].Kind), structure.EndOf(section));
                }

                // Treble is far quieter than bass in energy, so it's weighted up to count about as much as it sounds.
                var mid = mids * 1.5f;
                var high = treble * 2.5f;
                var outer = Colours == WaveformColours.ThreeBand ? ThreeBand(bass, mid, high) : Shade(shade, bass, mid, high);
                // The average level inside the peaks, lighter; less so in three bands, so as not to wash them out.
                var inner = Theme.Mix(outer, Colors.White, Colours == WaveformColours.ThreeBand ? 0.2f : 0.45f);

                var height = MathF.Max(1, MathF.Round(peak * half));
                batch.AddRect(new float2(ScreenPosition.X + x, middle - height), new float2(1, height * 2), outer);

                var level = MathF.Sqrt(bass * bass + mids * mids + treble * treble) * 1.15f;
                var core = MathF.Min(height, MathF.Round(level * half));
                if (core >= 1)
                    batch.AddRect(new float2(ScreenPosition.X + x, middle - core), new float2(1, core * 2), inner);
            }

            DrawLoop(batch, position, centre);
            if (structure is not null)
                DrawSectionBorders(batch, structure, position, centre);
            DrawBeats(batch, position, centre);
            DrawPins(batch, position, centre);
            DrawHotcues(batch, position, centre);
        }

        // Where the deck is.
        batch.AddRect(new float2(centre - 1, ScreenPosition.Y), new float2(2, Size.Y), Colors.White);
        DrawLabel(batch);
        DrawLock(batch);
    }

    /// <summary>
    /// Each section as a faint area of its colour, behind the waveform.
    /// </summary>
    void DrawSectionAreas(Batch batch, SongStructure structure, double position, float centre)
    {
        var pps = SongPixelsPerSecond;
        var (left, right) = (ScreenPosition.X, ScreenPosition.X + Size.X);
        for (var i = 0; i < structure.Count; i++)
        {
            var start = MathF.Max(left, MathF.Round(centre + (float)((structure.StartOf(i) - position) * pps)));
            var end = MathF.Min(right, MathF.Round(centre + (float)((structure.EndOf(i) - position) * pps)));
            if (end > start)
                batch.AddRect(new float2(start, ScreenPosition.Y), new float2(end - start, Size.Y), Theme.Fade(AppTheme.SectionColor(structure.Sections[i].Kind), SECTION_AREA));
        }
    }

    /// <summary>
    /// How strongly a section's area is tinted with its colour.
    /// </summary>
    internal const float SECTION_AREA = 0.16f;

    /// <summary>
    /// The borders between sections, as lines, stronger while they can be dragged, and each section's name at the
    /// bottom left of what shows of it, if it fits.
    /// </summary>
    void DrawSectionBorders(Batch batch, SongStructure structure, double position, float centre)
    {
        var pps = SongPixelsPerSecond;
        var (left, right) = (ScreenPosition.X, ScreenPosition.X + Size.X);
        var unlocked = Structure is { Unlocked: true };
        for (var i = 0; i < structure.Count; i++)
        {
            var color = AppTheme.SectionColor(structure.Sections[i].Kind);
            var startX = MathF.Round(centre + (float)((structure.StartOf(i) - position) * pps));
            var endX = MathF.Round(centre + (float)((structure.EndOf(i) - position) * pps));
            if (endX <= left || startX >= right)
                continue;
            if (i > 0 && startX >= left)
                batch.AddRect(new float2(startX - (unlocked ? 1 : 0), ScreenPosition.Y), new float2(unlocked ? 3 : 1, Size.Y), Theme.Fade(color, unlocked ? 0.95f : 0.6f));

            // The name stays in sight at the left while the section's start has scrolled past.
            var name = SongStructure.Name(structure.Sections[i].Kind);
            var size = _font.Measure(name);
            var x = MathF.Max(left, startX) + 4;
            if (x + size.X + 6 > MathF.Min(right, endX))
                continue;
            var y = MathF.Round(ScreenPosition.Y + Size.Y - size.Y - 5);
            batch.AddRect(new float2(x - 3, y - 1), new float2(MathF.Ceiling(size.X) + 6, size.Y + 2), Theme.Fade(Background, 0.8f));
            batch.AddText(_font, name, new float2(x, y), color);
        }
    }

    /// <summary>
    /// The padlock, top right, while the sections are shown: shut while they're locked, open while they can be changed.
    /// </summary>
    void DrawLock(Batch batch)
    {
        if (LockBox is not { } box)
            return;
        var (at, size) = box;
        var unlocked = Structure is { Unlocked: true };
        var hovered = _pointer is { } pointer && OnLock(pointer) && IsHovered;
        batch.AddRect(at - new float2(2, 2), size + new float2(4, 4), Theme.Fade(Background, 0.85f));
        if (hovered)
            batch.AddRect(at, size, Theme.ControlHover);
        var color = unlocked ? Theme.Accent : hovered ? Theme.Text : Theme.Muted;

        // A 10 by 7 body, and over it a shackle 6 wide and 5 high, swung up and off its right post when open.
        var body = new float2(MathF.Round(at.X + (size.X - 10) / 2), at.Y + size.Y - 10);
        batch.AddRect(body, new float2(10, 7), color);
        batch.AddRect(body + new float2(4, 2), new float2(2, 3), Theme.Fade(Background, 0.9f));
        var lift = unlocked ? 3 : 0;
        var shackle = body + new float2(2, -5 - lift);
        batch.AddRect(shackle, new float2(6, 2), color);
        batch.AddRect(shackle, new float2(2, 5 + lift), color);
        batch.AddRect(shackle + new float2(4, 0), new float2(2, unlocked ? 2 : 5), color);
    }

    /// <summary>
    /// A column in <paramref name="color"/>, the deck's or its section's: darker where it's all bass, brighter where
    /// it's all treble.
    /// </summary>
    internal static float4 Shade(float4 color, float bass, float mid, float high)
    {
        var brightness = (0.5f * mid + high) / MathF.Max(1e-6f, bass + mid + high);
        return brightness < 0.5f
            ? Theme.Mix(color * new float4(0.35f, 0.35f, 0.35f, 1), color, brightness * 2)
            : Theme.Mix(color, Theme.Mix(color, Colors.White, 0.35f), (brightness - 0.5f) * 2);
    }

    /// <summary>
    /// How sharply the weaker bands fade beside the strongest in <see cref="ThreeBand"/>: at 1, each would show as much
    /// as it is, and music, which nearly always has some of everything, would come out pale.
    /// </summary>
    const float THREE_BAND_CONTRAST = 2.5f;

    /// <summary>
    /// A column mixed from red for bass, green for mids and blue for treble: the strongest at full, the others
    /// falling away sharply as they're weaker, so a kick shows a strong red, a vocal green and hi-hats blue, and only
    /// everything at once, evenly, shows white.
    /// </summary>
    /// <param name="contrast">How sharply the weaker bands fade; more for a long stretch, such as an overview's
    /// column, where the bands even out.</param>
    internal static float4 ThreeBand(float bass, float mid, float high, float contrast = THREE_BAND_CONTRAST)
    {
        var most = MathF.Max(1e-6f, MathF.Max(bass, MathF.Max(mid, high)));
        float Share(float band) => MathF.Pow(band / most, contrast);
        return new float4(Share(bass), Share(mid), Share(high), 1);
    }

    /// <summary>
    /// Which deck's lane this is, as its letter in a badge of its colour at the left, and what's missing when it's
    /// empty.
    /// </summary>
    void DrawLabel(Batch batch)
    {
        // In the top corner, framed in the background's colour so it stands out over the waveform.
        var letter = _letterFont.Measure(_deck.Name);
        var badge = new float2(MathF.Max(letter.X, letter.Y) + 8, letter.Y + 4);
        var at = new float2(ScreenPosition.X + 5, ScreenPosition.Y + 5);
        batch.AddRect(at - new float2(2, 2), badge + new float2(4, 4), Background);
        batch.AddRect(at, badge, _deck.IsLoaded ? Color : Theme.Fade(Color, 0.4f));
        batch.AddText(_letterFont, _deck.Name, new float2(MathF.Round(at.X + (badge.X - letter.X) / 2), at.Y + 2), Theme.TitleBar);
        // A song on its way is said here even over one that's playing, in the deck's colour so it's seen.
        if (_deck.LoadingName is { } loading)
        {
            var text = $"Loading {loading}…";
            var size = _font.Measure(text);
            var textAt = new float2(at.X + badge.X + 8, MathF.Round(at.Y + (badge.Y - size.Y) / 2));
            batch.AddRect(textAt - new float2(4, 1), size + new float2(8, 2), Background);
            batch.AddText(_font, text, textAt, Color);
        }
        else if (!_deck.IsLoaded)
        {
            const string text = "No track loaded";
            batch.AddText(_font, text, new float2(at.X + badge.X + 8, MathF.Round(at.Y + (badge.Y - _font.Measure(text).Y) / 2)), Theme.Faint);
        }
        else if (_deck.Analysis?.Grid is { } grid)
        {
            DrawCounter(batch, grid, new float2(at.X + badge.X + 6, at.Y), badge.Y);
        }
    }

    /// <summary>
    /// How close to the end of a countdown it turns orange, in beats: the last bar.
    /// </summary>
    const int COUNTDOWN_WARNING_BEATS = 4;

    /// <summary>
    /// Where the deck is in bars and beats, as "Bar 12.3", and beside it the bars and beats to the next hotcue or memory
    /// cue ahead, as "Hot cue 3 in 4.2" (or its name, if it has one), orange in the last bar. Each on a strip of the
    /// background, so they read over the waveform.
    /// </summary>
    void DrawCounter(Batch batch, BeatGrid grid, float2 at, float height)
    {
        var (bar, beat) = Quantizing.BarAndBeat(grid, _shown);
        var x = Chip(batch, $"Bar {bar}.{beat}", at, height, Theme.Text);

        if (NextCue(_deck.Hotcues, _deck.MemoryCues, _shown) is not var (cueAt, hotcue))
            return;
        var beats = Quantizing.BeatsUntil(grid, _shown, cueAt);
        var name = hotcue < 0 ? "Memory cue" : _deck.DetailOf(hotcue)?.Name is { Length: > 0 } named ? named : $"Hot cue {hotcue + 1}";
        Chip(batch, $"{name} in {Quantizing.FormatBars(beats)}", new float2(x + 4, at.Y), height, beats <= COUNTDOWN_WARNING_BEATS ? Theme.Accent : Theme.Muted);
    }

    /// <summary>
    /// <paramref name="text"/> on a strip of the background, its text centred down <paramref name="height"/>; returns
    /// where the strip ends.
    /// </summary>
    float Chip(Batch batch, string text, float2 at, float height, float4 color)
    {
        var size = _font.Measure(text);
        var strip = new float2(MathF.Ceiling(size.X) + 8, height);
        batch.AddRect(at, strip, Theme.Fade(Background, 0.85f));
        batch.AddText(_font, text, new float2(at.X + 4, MathF.Round(at.Y + (height - size.Y) / 2)), color);
        return at.X + strip.X;
    }

    /// <summary>
    /// The first hotcue or memory cue after <paramref name="seconds"/>, and which hotcue it is (from 0), or -1 for a
    /// memory cue. A hotcue wins over a memory cue in the same place, having a number (and maybe a name) to show.
    /// </summary>
    internal static (double At, int Hotcue)? NextCue(IReadOnlyList<TimeSpan?> hotcues, IReadOnlyList<TimeSpan> memoryCues, double seconds)
    {
        // Not one the deck's just on, quantised a hair early.
        const double PAST = 0.002;
        (double At, int Hotcue)? next = null;
        for (var i = 0; i < hotcues.Count; i++)
        {
            if (hotcues[i] is { } cue && cue.TotalSeconds > seconds + PAST && (next is null || cue.TotalSeconds < next.Value.At))
                next = (cue.TotalSeconds, i);
        }
        foreach (var cue in memoryCues)
        {
            if (cue.TotalSeconds > seconds + PAST && (next is null || cue.TotalSeconds < next.Value.At - PAST))
                next = (cue.TotalSeconds, -1);
        }
        return next;
    }

    void DrawBeats(Batch batch, double position, float centre)
    {
        if (_deck.Analysis?.Grid is not { } grid || !ShowBeatGrid && Editor is not { Active: true })
            return;

        // Across the whole view, before the song and after it too: the grid carries on at its first tempo and
        // phase before the first beat, and at its last after the end, so the beats can still be lined up there.
        var pps = SongPixelsPerSecond;
        var halfSeconds = Size.X / 2 / pps;
        var first = Math.Ceiling(grid.BeatNumberAt(position - halfSeconds));
        var last = Math.Floor(grid.BeatNumberAt(position + halfSeconds));
        var tick = MathF.Round(Size.Y * 0.12f);
        // Phrases are counted, as the bar counter is, from the bar holding the song's first beat.
        var firstBeat = (long)Math.Floor(grid.BeatNumberAt(grid.FirstBeat) + 1e-6);
        var firstBar = firstBeat - grid.BarPosition(firstBeat);
        const int PHRASE_BEATS = 4 * BeatGrid.BEATS_PER_BAR;
        for (var beat = first; beat <= last; beat++)
        {
            var x = MathF.Round(centre + (float)((grid.TimeOfBeat(beat) - position) * pps));
            if (x < ScreenPosition.X || x >= ScreenPosition.X + Size.X)
                continue;

            var isBar = grid.IsBarStart(beat);
            batch.AddRect(new float2(x, ScreenPosition.Y), new float2(1, Size.Y), Colors.Hex(0xFFFFFF, isBar ? 0.35f : 0.12f));
            if (isBar)
            {
                // A coloured tip in the strip clear of the waveform, and a white tick on into it.
                var tip = ((long)beat - firstBar) % PHRASE_BEATS == 0 ? PhraseTip : BarTip;
                batch.AddRect(new float2(x - 1, ScreenPosition.Y), new float2(3, TIP_LANE), tip);
                batch.AddRect(new float2(x - 1, ScreenPosition.Y + Size.Y - TIP_LANE), new float2(3, TIP_LANE), tip);
                batch.AddRect(new float2(x - 1, ScreenPosition.Y + TIP_LANE), new float2(3, tick), Colors.Hex(0xFFFFFF, 0.8f));
                batch.AddRect(new float2(x - 1, ScreenPosition.Y + Size.Y - TIP_LANE - tick), new float2(3, tick), Colors.Hex(0xFFFFFF, 0.8f));
            }
        }
    }

    /// <summary>
    /// Beats pinned by hand, as lines in the accent colour with a block at each end.
    /// </summary>
    void DrawPins(Batch batch, double position, float centre)
    {
        if (Editor?.Pins is not { Count: > 0 } pins)
            return;
        var pps = SongPixelsPerSecond;
        foreach (var pin in pins)
        {
            var x = MathF.Round(centre + (float)((pin - position) * pps));
            if (x < ScreenPosition.X || x >= ScreenPosition.X + Size.X)
                continue;
            batch.AddRect(new float2(x - 1, ScreenPosition.Y), new float2(2, Size.Y), Theme.Fade(Theme.Accent, 0.8f));
            batch.AddRect(new float2(x - 4, ScreenPosition.Y), new float2(8, 5), Theme.Accent);
            batch.AddRect(new float2(x - 4, ScreenPosition.Y + Size.Y - 5), new float2(8, 5), Theme.Accent);
        }
    }

    /// <summary>
    /// The loop, while there is one, shaded over the waveform with solid edges.
    /// </summary>
    void DrawLoop(Batch batch, double position, float centre)
    {
        if (_deck.Loop is not { } loop)
            return;
        var pps = SongPixelsPerSecond;
        float X(TimeSpan at) => MathF.Round(centre + (float)((at.TotalSeconds - position) * pps));
        var start = MathF.Max(ScreenPosition.X, X(loop.Start));
        var end = MathF.Min(ScreenPosition.X + Size.X, X(loop.End));
        if (end <= start)
            return;
        batch.AddRect(new float2(start, ScreenPosition.Y), new float2(end - start, Size.Y), Theme.Fade(AppTheme.Loop, 0.22f));
        if (X(loop.Start) >= ScreenPosition.X)
            batch.AddRect(new float2(X(loop.Start), ScreenPosition.Y), new float2(2, Size.Y), AppTheme.Loop);
        if (X(loop.End) < ScreenPosition.X + Size.X)
            batch.AddRect(new float2(X(loop.End) - 2, ScreenPosition.Y), new float2(2, Size.Y), AppTheme.Loop);
    }

    void DrawHotcues(Batch batch, double position, float centre)
    {
        for (var i = 0; i < _deck.Hotcues.Count; i++)
        {
            if (_deck.Hotcues[i] is not { } at)
                continue;
            var x = MathF.Round(centre + (float)((at.TotalSeconds - position) * SongPixelsPerSecond));
            if (x < ScreenPosition.X - 20 || x >= ScreenPosition.X + Size.X)
                continue;

            var color = AppTheme.HotcueColor(_deck, i);
            batch.PushClip(ScreenPosition, Size);
            batch.AddRect(new float2(x, ScreenPosition.Y), new float2(2, Size.Y), color);
            WaveformBar.DrawFlag(batch, _font, new float2(x, ScreenPosition.Y), (i + 1).ToString(), color, Theme.TitleBar);
            batch.PopClip();
        }
    }

    public override void PointerMove(float2 point)
    {
        _pointer = point;
        Tooltip = !OnLock(point) ? null
            : Structure is { Unlocked: true } ? "Song sections unlocked: drag the borders between them, or right-click one to change it or split it. Click to lock them"
            : "Song sections locked: click to unlock them for changing";
    }

    public override void PointerDown(float2 point, Modifiers modifiers)
    {
        _drag = null;
        _beatGrabOffset = null;
        _borderGrabOffset = null;
        _bendFrom = null;
        if (OnLock(point) && Structure is { } editor)
        {
            editor.Unlocked = !editor.Unlocked;
            return;
        }
        if (BorderAt(point.X) is { } border && Structure!.BeginDrag(border))
            _borderGrabOffset = ShownStructure!.StartOf(border) - TimeAt(point.X);
        else if (BeatAt(point.X) is { } beat && Editor!.BeginDrag(beat))
            _beatGrabOffset = _deck.Analysis!.Grid.TimeOfBeat(beat) - TimeAt(point.X);
        else if (_deck.IsPlaying)
            _bendFrom = point.X;
        else
            _drag = (point.X, _deck.Position.TotalSeconds);
    }

    /// <summary>
    /// Dragging moves the song with the pointer, as if pushing the waveform along; or while it's playing, bends its
    /// speed for as long as it's held, faster the further left of where it started and slower to the right; or,
    /// holding a beat's line, moves the beat.
    /// </summary>
    public override void PointerDrag(float2 point)
    {
        _pointer = point;
        if (_beatGrabOffset is { } offset)
        {
            Editor?.DragTo(TimeAt(point.X) + offset);
            return;
        }
        if (_borderGrabOffset is { } borderOffset)
        {
            Structure?.DragTo(TimeAt(point.X) + borderOffset);
            return;
        }
        if (_bendFrom is { } from)
        {
            _deck.Bend = Math.Clamp((from - point.X) * BEND_PER_PIXEL, -MAX_DRAG_BEND, MAX_DRAG_BEND);
            return;
        }
        if (_drag is not { } drag)
            return;
        _deck.Seek(TimeSpan.FromSeconds(Math.Max(0, drag.Position - (point.X - drag.X) / SongPixelsPerSecond)));
    }

    /// <summary>
    /// Right-clicking a pin, while the grid's being fixed, takes it out; right-clicking a section, while they're shown
    /// and unlocked, asks for its menu.
    /// </summary>
    public override void SecondaryClick(float2 point)
    {
        if (PinAt(point.X) is { } pin)
            Editor!.RemovePin(pin);
        else if (ShownStructure is not null && Editor is not { Active: true })
            Structure?.RequestMenu(Math.Max(0, TimeAt(point.X)), point);
    }
}
