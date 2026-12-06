using Cuepoint.Midi;

namespace Cuepoint.Tests.Midi;

public class ControllerNameTests
{
    [Theory]
    [InlineData("DDJ-400")]
    [InlineData("2- DDJ-400")]
    [InlineData("MIDIIN2 (DDJ-400)")]
    [InlineData("MIDIOUT2 (DDJ-400)")]
    [InlineData("Pioneer DDJ-400")]
    [InlineData("PIONEER DJ DDJ-400")]
    [InlineData("Pioneer DDJ-400 DDJ-400")]
    [InlineData("DDJ-400 MIDI 1")]
    [InlineData("ddj-400  Port 1")]
    public void One_controller_is_known_however_Windows_or_a_Mac_names_its_port(string name) =>
        Assert.Equal("DDJ-400", ControllerName.Key(name));

    [Fact]
    public void Different_controllers_stay_different()
    {
        Assert.False(ControllerName.Same("DDJ-SB", "DDJ-SB3"));
        Assert.False(ControllerName.Same("Traktor Kontrol S2 MK3", "Traktor Kontrol S4 MK3"));
        Assert.True(ControllerName.Same("Native Instruments Traktor Kontrol S2 MK3", "Traktor Kontrol S2 MK3 MIDI"));
    }

    [Fact]
    public void A_name_that_is_all_maker_or_port_words_is_kept()
    {
        Assert.Equal("MIDI", ControllerName.Key("MIDI"));
        Assert.Equal("PIONEER", ControllerName.Key("Pioneer"));
    }

    [Fact]
    public void Built_in_mappings_are_found_by_the_Mac_s_names_too()
    {
        Assert.NotNull(ControllerPresets.For("Pioneer DDJ-FLX4 DDJ-FLX4"));
        Assert.NotNull(ControllerPresets.For("MIDIIN2 (DDJ-SB3)"));
        Assert.Equal("DDJ-400 MIDI 1", ControllerPresets.For("DDJ-400 MIDI 1")!.Device);
        Assert.Null(ControllerPresets.For("Some Other Controller"));
    }

    [Fact]
    public void A_mapping_learned_on_the_other_system_is_found_under_its_name_there()
    {
        using var folder = new TempFolder();
        var controllers = folder["controllers"];
        var learned = new ControllerMapping { Device = "DDJ-400" };
        learned.Bindings.Add(new MidiBinding { Control = "A.play", Kind = MidiKind.Note, Channel = 0, Number = 11 });
        Assert.Null(learned.Save(ControllerMapping.PathFor(controllers, "DDJ-400")));

        var found = ControllerMapping.Find(controllers, "Pioneer DDJ-400 DDJ-400");

        Assert.Equal(ControllerMapping.PathFor(controllers, "DDJ-400"), found);
        Assert.Single(ControllerMapping.Load(found)!.Bindings);
    }

    [Fact]
    public void A_controller_s_own_mapping_comes_before_another_of_the_same_model()
    {
        using var folder = new TempFolder();
        var controllers = folder["controllers"];
        Assert.Null(new ControllerMapping { Device = "DDJ-400" }.Save(ControllerMapping.PathFor(controllers, "DDJ-400")));
        Assert.Null(new ControllerMapping { Device = "DDJ-400 MIDI 1" }.Save(ControllerMapping.PathFor(controllers, "DDJ-400 MIDI 1")));

        Assert.Equal(ControllerMapping.PathFor(controllers, "DDJ-400 MIDI 1"), ControllerMapping.Find(controllers, "DDJ-400 MIDI 1"));
        Assert.Equal(ControllerMapping.PathFor(controllers, "DDJ-SB3"), ControllerMapping.Find(controllers, "DDJ-SB3"));
        Assert.Equal(ControllerMapping.PathFor(folder["none"], "DDJ-400"), ControllerMapping.Find(folder["none"], "DDJ-400"));
    }
}
