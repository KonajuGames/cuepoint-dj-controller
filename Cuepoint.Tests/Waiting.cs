namespace Cuepoint.Tests;

/// <summary>
/// How long a test waits for work on another thread before saying it never came. It's long because the tests run in
/// parallel, and on a busy machine (just after a build, say) the thread pool can take seconds to get to work that
/// takes milliseconds; a test waiting for something that does come stops waiting as soon as it does, so it costs
/// nothing, and one that never comes still fails.
/// </summary>
static class Waiting
{
    public const double Limit = 30;
}
