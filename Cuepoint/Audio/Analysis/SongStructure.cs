using System.Text.Json.Serialization;

namespace Cuepoint.Audio.Analysis;

/// <summary>
/// What part of a song a section is: the song's own parts, then dance music's, then a stretch to cut. Saved by name, so
/// the order is free to change, but a name isn't: <see cref="Build"/> is shown as Buildup.
/// </summary>
enum SectionKind
{
    Intro,
    Outro,
    Verse,
    PreChorus,
    Chorus,
    PostChorus,
    Bridge,
    Instrumental,
    Break,
    Groove,
    Breakdown,
    Build,
    Drop,
    Trim,
}

/// <summary>
/// Where a section of a song starts, in seconds, and what it is. It runs to where the next one starts, or the end.
/// </summary>
readonly record struct SongSection(double Start, [property: JsonConverter(typeof(JsonStringEnumConverter<SectionKind>))] SectionKind Kind);

/// <summary>
/// A song cut into its sections, intro to outro, end to end: the first starts at 0 and each runs to the next, the last
/// to <see cref="Duration"/>. Changes make a new one. The editing keeps that true: a section dragged to nothing goes.
/// </summary>
sealed class SongStructure
{
    /// <summary>
    /// Shorter than this, in seconds, a section's taken as dragged to nothing, and goes.
    /// </summary>
    public const double MIN_LENGTH = 0.05;

    public SongStructure(IReadOnlyList<SongSection> sections, double duration)
    {
        Duration = duration;
        // In order, the first at the start, none at or past the end and none of no length.
        var kept = new List<SongSection>();
        foreach (var section in sections.OrderBy(section => section.Start))
        {
            var start = Math.Max(0, section.Start);
            if (start >= duration - MIN_LENGTH && kept.Count > 0)
                break;
            if (kept.Count > 0 && start - kept[^1].Start < MIN_LENGTH)
            {
                kept[^1] = kept[^1] with { Kind = section.Kind };
                continue;
            }
            kept.Add(section with { Start = kept.Count == 0 ? 0 : start });
        }
        Sections = kept;
    }

    public IReadOnlyList<SongSection> Sections { get; }

    public double Duration { get; }

    public int Count => Sections.Count;

    public double StartOf(int index) => Sections[index].Start;

    public double EndOf(int index) => index + 1 < Sections.Count ? Sections[index + 1].Start : Duration;

    /// <summary>
    /// Which section <paramref name="seconds"/> is in; -1 if there are none.
    /// </summary>
    public int IndexAt(double seconds)
    {
        for (var i = Sections.Count - 1; i >= 0; i--)
        {
            if (seconds >= Sections[i].Start)
                return i;
        }
        return Sections.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// The section <paramref name="index"/> as another kind.
    /// </summary>
    public SongStructure WithKind(int index, SectionKind kind)
    {
        if (index < 0 || index >= Sections.Count)
            return this;
        var sections = Sections.ToArray();
        sections[index] = sections[index] with { Kind = kind };
        return new SongStructure(sections, Duration);
    }

    /// <summary>
    /// The section at <paramref name="seconds"/> cut in two there, both halves its kind. Unchanged if that would leave
    /// either half of no length.
    /// </summary>
    public SongStructure SplitAt(double seconds)
    {
        var index = IndexAt(seconds);
        if (index < 0 || seconds - StartOf(index) < MIN_LENGTH || EndOf(index) - seconds < MIN_LENGTH)
            return this;
        var sections = Sections.ToList();
        sections.Insert(index + 1, new SongSection(seconds, Sections[index].Kind));
        return new SongStructure(sections, Duration);
    }

    /// <summary>
    /// The border at the start of section <paramref name="index"/> (from 1: the song's start isn't one) moved to
    /// <paramref name="seconds"/>, kept between the borders either side. A section either side that's left with no
    /// length goes, the section that lost it taking its place.
    /// </summary>
    public SongStructure MoveBorder(int index, double seconds)
    {
        if (index < 1 || index >= Sections.Count)
            return this;
        var (low, high) = (StartOf(index - 1), EndOf(index));
        var at = Math.Clamp(seconds, low, high);
        var sections = Sections.ToList();
        if (at - low < MIN_LENGTH)
        {
            // The section before is gone: this one starts where it did.
            sections.RemoveAt(index - 1);
            sections[index - 1] = sections[index - 1] with { Start = low };
        }
        else if (high - at < MIN_LENGTH)
        {
            // This one is gone: the one before runs on to the next.
            sections.RemoveAt(index);
        }
        else
        {
            sections[index] = sections[index] with { Start = at };
        }
        return new SongStructure(sections, Duration);
    }

    /// <summary>
    /// Whether two are the same sections, in the same places to the millisecond.
    /// </summary>
    public bool SameAs(SongStructure? other) =>
        other is not null
        && other.Sections.Count == Sections.Count
        && Sections.Zip(other.Sections).All(pair => pair.First.Kind == pair.Second.Kind && Math.Abs(pair.First.Start - pair.Second.Start) < 0.001);

    /// <summary>
    /// A section kind's name, as it's shown.
    /// </summary>
    public static string Name(SectionKind kind) =>
        kind switch
        {
            SectionKind.PreChorus => "Pre-Chorus",
            SectionKind.PostChorus => "Post-Chorus",
            SectionKind.Build => "Buildup",
            _ => kind.ToString(),
        };
}
