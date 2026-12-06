using Cuepoint.Midi;

namespace Cuepoint.Tests.Midi;

public class SequencerPortsTests
{
    const uint BOTH = SequencerPorts.READABLE | SequencerPorts.WRITABLE;

    static List<string> Names(IEnumerable<SequencerPorts.Found> found, uint needed, params int[] own) =>
        SequencerPorts.Choose(found, needed, own).Select(port => port.Name).ToList();

    [Fact]
    public void A_controller_s_port_is_listed_by_its_own_name()
    {
        var found = new[] { new SequencerPorts.Found(24, "DDJ-400", 0, "DDJ-400 MIDI 1", BOTH) };

        Assert.Equal(["DDJ-400 MIDI 1"], Names(found, SequencerPorts.READABLE));
        Assert.Equal(["DDJ-400 MIDI 1"], Names(found, SequencerPorts.WRITABLE));
        Assert.Equal("DDJ-400", ControllerName.Key(Names(found, SequencerPorts.READABLE)[0]));
    }

    [Fact]
    public void The_system_s_ports_Midi_Through_PipeWire_s_and_Cuepoint_s_own_are_left_out()
    {
        var found = new[]
        {
            new SequencerPorts.Found(0, "System", 1, "Announce", SequencerPorts.READABLE),
            new SequencerPorts.Found(14, "Midi Through", 0, "Midi Through Port-0", BOTH),
            new SequencerPorts.Found(128, "PipeWire-System", 0, "input", BOTH),
            new SequencerPorts.Found(130, "Cuepoint", 0, "Cuepoint in", BOTH),
            new SequencerPorts.Found(24, "DDJ-400", 0, "DDJ-400 MIDI 1", BOTH),
        };

        Assert.Equal(["DDJ-400 MIDI 1"], Names(found, SequencerPorts.READABLE, 130));
    }

    [Fact]
    public void Only_ports_that_can_go_the_way_asked_are_listed()
    {
        var found = new[]
        {
            new SequencerPorts.Found(24, "Pads", 0, "Pads In", SequencerPorts.READABLE),
            new SequencerPorts.Found(24, "Pads", 1, "Pads Lights", SequencerPorts.WRITABLE),
            new SequencerPorts.Found(25, "Hidden", 0, "Private", BOTH | (1 << 7)),
        };

        Assert.Equal(["Pads In"], Names(found, SequencerPorts.READABLE));
        Assert.Equal(["Pads Lights"], Names(found, SequencerPorts.WRITABLE));
    }

    [Fact]
    public void A_second_controller_of_the_same_name_is_numbered_as_Windows_numbers_it()
    {
        var found = new[]
        {
            new SequencerPorts.Found(24, "DDJ-400", 0, "DDJ-400 MIDI 1", BOTH),
            new SequencerPorts.Found(28, "DDJ-400", 0, "DDJ-400 MIDI 1", BOTH),
        };

        var names = Names(found, SequencerPorts.READABLE);

        Assert.Equal(["DDJ-400 MIDI 1", "2- DDJ-400 MIDI 1"], names);
        Assert.True(ControllerName.Same(names[0], names[1]));
    }

    [Fact]
    public void A_port_with_no_name_goes_by_its_client_s()
    {
        var found = new[] { new SequencerPorts.Found(24, "Mixtrack", 0, " ", BOTH) };

        Assert.Equal(["Mixtrack"], Names(found, SequencerPorts.READABLE));
    }
}
