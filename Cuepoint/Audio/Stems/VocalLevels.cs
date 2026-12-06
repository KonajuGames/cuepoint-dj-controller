namespace Cuepoint.Audio.Stems;

/// <summary>
/// How loud a song's vocals are between any two times, from its separated vocal stem: worked out once, a twentieth of
/// a second at a time, so asking about any stretch costs next to nothing.
/// </summary>
sealed class VocalLevels
{
    /// <summary>
    /// How long each step is, in seconds.
    /// </summary>
    const double STEP = 0.05;

    // The vocals' samples squared, added up from the start to the end of each step: _sums[i] is the first i steps'.
    readonly double[] _sums;
    readonly int _samplesPerStep;

    public VocalLevels(SongStems stems)
    {
        _samplesPerStep = Math.Max(1, (int)(stems.SampleRate * STEP) * stems.Channels);
        var vocals = stems.Vocals;
        var steps = (vocals.Length + _samplesPerStep - 1) / _samplesPerStep;
        _sums = new double[steps + 1];
        for (var step = 0; step < steps; step++)
        {
            double sum = 0;
            var end = Math.Min(vocals.Length, (step + 1) * _samplesPerStep);
            for (var i = step * _samplesPerStep; i < end; i++)
                sum += vocals[i] * vocals[i];
            _sums[step + 1] = _sums[step] + sum;
        }
    }

    /// <summary>
    /// The vocals' level, root mean square, between <paramref name="from"/> and <paramref name="to"/> seconds; 0 for
    /// none, or nothing there.
    /// </summary>
    public float Between(double from, double to)
    {
        var steps = _sums.Length - 1;
        var first = Math.Clamp((int)Math.Floor(from / STEP), 0, steps);
        var last = Math.Clamp((int)Math.Ceiling(to / STEP), 0, steps);
        if (last <= first)
            return 0;
        return (float)Math.Sqrt((_sums[last] - _sums[first]) / ((last - first) * (double)_samplesPerStep));
    }
}
