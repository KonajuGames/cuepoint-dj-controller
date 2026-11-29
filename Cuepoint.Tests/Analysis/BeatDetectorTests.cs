using Cuepoint.Audio.Analysis;
using static Cuepoint.Audio.Analysis.BeatDetector;

namespace Cuepoint.Tests.Analysis;

public class BeatDetectorTests
{
    static void Add(List<TrackedBeat> beats, double start, double bpm, int count, double strength)
    {
        for (var i = 0; i < count; i++)
            beats.Add(new TrackedBeat(start + i * 60 / bpm, strength));
    }

    static double Nearest(BeatGrid grid, double time) => grid.Beats().Min(beat => Math.Abs(beat - time));

    [Fact]
    public void The_beats_after_a_tempo_change_sit_on_the_grid_rather_than_drifting_onto_it()
    {
        // A short stretch whose beats squeeze closer and closer, so no one tempo fits its end, then the main tempo,
        // as where a tracker squeezes its way out of an intro onto the beat. Wherever the grid changes tempo around
        // there, it must be on the main beats within a bar, not wander back onto them over the next minute.
        const double BPM = 113.26;
        var beats = new List<TrackedBeat>();
        var time = 1.0;
        for (var i = 0; i < 12; i++)
        {
            beats.Add(new TrackedBeat(time, 50));
            time += 0.53 - 0.07 * i / 11;
        }
        var main = time;
        Add(beats, main, BPM, 96, 50);
        Add(beats, beats[^1].Time + 60 / BPM, 116, 48, 50);

        var grid = VariableGrid(beats, BeatGrid.Constant(BPM, main % (60 / BPM), 400));

        Assert.NotNull(grid);
        for (var i = 4; i < 96; i++)
            Assert.True(Nearest(grid, main + i * 60 / BPM) < 0.003, $"Beat {i} of the main stretch is off the grid");
    }

    [Fact]
    public void A_faint_intro_on_the_off_beats_takes_the_grid_of_the_beats_after_it()
    {
        // A quiet riff whose onsets fall halfway between the beats, then the drums come in on them.
        const double BPM = 113.26;
        var beatSeconds = 60 / BPM;
        var beats = new List<TrackedBeat>();
        var main = 10.0;
        Add(beats, main - 16 * beatSeconds + beatSeconds / 2, BPM, 15, 15);
        Add(beats, main, BPM, 96, 50);
        Add(beats, beats[^1].Time + beatSeconds, 116, 48, 50);

        var grid = VariableGrid(beats, BeatGrid.Constant(BPM, main % beatSeconds, 400));

        Assert.NotNull(grid);
        for (var i = 1; i <= 16; i++)
            Assert.True(Nearest(grid, main - i * beatSeconds) < 0.003, $"Beat {i} before the drums is off the grid");
    }
}
