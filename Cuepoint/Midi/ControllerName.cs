using System.Text.RegularExpressions;

namespace Cuepoint.Midi;

/// <summary>
/// What a controller is, from the name its MIDI port has, the same on Windows and on a Mac, which name one controller
/// differently: Windows numbers a second of the same ("2- DDJ-400") and names a device's further ports after it
/// ("MIDIIN2 (DDJ-400)"), and a Mac may give the maker and say the model twice, for the device and its port
/// ("Pioneer DDJ-400 DDJ-400"), or add the port's own name ("DDJ-400 MIDI 1"). Without these, a mapping learned on one
/// wouldn't be found on the other.
/// </summary>
static partial class ControllerName
{
    // Longest first, so "Pioneer DJ" goes whole rather than leaving "DJ".
    static readonly string[] Makers =
    [
        "NATIVE INSTRUMENTS",
        "AKAI PROFESSIONAL",
        "ALLEN & HEATH",
        "PIONEER DJ",
        "ALPHATHETA",
        "BEHRINGER",
        "HERCULES",
        "DENON DJ",
        "NOVATION",
        "PIONEER",
        "NUMARK",
        "RELOOP",
        "ROLAND",
        "DENON",
        "AKAI",
        "RANE",
    ];

    /// <summary>
    /// The controller's model, in capitals, for telling whether two port names are the same controller: "DDJ-400" for
    /// "2- DDJ-400", "MIDIIN2 (DDJ-400)", "Pioneer DDJ-400 DDJ-400" and "DDJ-400 MIDI 1" alike.
    /// </summary>
    public static string Key(string name)
    {
        var key = name.Trim();
        key = WindowsNumber().Replace(key, "");
        if (WindowsPort().Match(key) is { Success: true } port)
            key = port.Groups[1].Value;
        key = Spaces().Replace(key.ToUpperInvariant(), " ").Trim();
        key = PortWords().Replace(key, "").Trim();
        if (Makers.FirstOrDefault(maker => key.StartsWith(maker + " ", StringComparison.Ordinal)) is { } made)
            key = key[(made.Length + 1)..].Trim();
        // The model said twice, for the device and its port.
        var words = key.Split(' ');
        if (words.Length % 2 == 0 && words[..(words.Length / 2)].SequenceEqual(words[(words.Length / 2)..]))
            key = string.Join(' ', words[..(words.Length / 2)]);
        return key.Length > 0 ? key : name.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Whether <paramref name="first"/> and <paramref name="second"/> name the same controller.
    /// </summary>
    public static bool Same(string first, string second) => Key(first) == Key(second);

    [GeneratedRegex(@"^\d+-\s+")]
    private static partial Regex WindowsNumber();

    [GeneratedRegex(@"^MIDI(?:IN|OUT)\d*\s*\((.+)\)$", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsPort();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?:\s+(?:MIDI|PORT)(?:\s*\d+)?)+$")]
    private static partial Regex PortWords();
}
