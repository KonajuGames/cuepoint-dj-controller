using Brutal.GlfwApi;
using Brutal.Numerics;
using Cue.Framework.UI;
using Cuepoint.Audio;
using Cuepoint.UI;

namespace Cuepoint;

/// <summary>
/// The user guide's pictures: <c>Cuepoint --guide [folder]</c>. On the tour's scratch folder and made-up songs, it
/// opens the menus, panels and dialogs the guide talks about, one after another, with the tour's pretend mouse and
/// keyboard, and saves each as a PNG cropped to what it shows, for <c>docs/user-guide</c>. Nothing's heard, and the
/// window lets the real mouse through, as on the tour.
/// </summary>
sealed partial class ScreenshotTool
{
    /// <summary>
    /// What a dialog shows: its box, not the dimmed screen it covers, if it covers the screen; else itself.
    /// </summary>
    (float2 At, float2 Size)? Boxed(Element? element, float pad = 6)
    {
        if (element is null)
            return null;
        var screen = _app.Screen.ScreenSize;
        // A drop-down panel's or dialog's own box is all that's wanted of one that's laid over much of the screen.
        if (element.Size.X < screen.X / 3 || element.Size.Y < screen.Y / 3)
            return Box(element, pad);
        // Its box is the biggest thing in it.
        var box = element.VisibleChildren.MaxBy(child => child.Size.X * child.Size.Y);
        return Box(box, pad);
    }

    /// <summary>
    /// The smallest box round all of <paramref name="boxes"/> found, grown by <paramref name="pad"/>.
    /// </summary>
    static (float2 At, float2 Size)? Union(float pad, params (float2 At, float2 Size)?[] boxes)
    {
        var found = boxes.OfType<(float2 At, float2 Size)>().ToList();
        if (found.Count == 0)
            return null;
        var min = found.Select(b => b.At).Aggregate(float2.Min) - new float2(pad, pad);
        var max = found.Select(b => b.At + b.Size).Aggregate(float2.Max) + new float2(pad, pad);
        return (min, max - min);
    }

    Element? Menu() => Find(e => e is ContextMenu);

    /// <summary>
    /// Deck A's list of pad modes, whose type is the deck panel's own.
    /// </summary>
    Element? PadModes() =>
        Find(e => e.GetType() is { IsGenericType: true } type && type.GetGenericArguments()[0].Name == "PadMode", DeckOf(0));

    Element? TitleBarOf() => _app.Screen.TitleBar;

    IEnumerable<Step> Close()
    {
        // Twice: the first may only take a text box's focus away.
        foreach (var step in Press(GlfwKey.Escape, show: false))
            yield return step;
        foreach (var step in Press(GlfwKey.Escape, show: false))
            yield return step;
        yield return HideMouse();
        yield return new Hold(0.4);
    }

    IEnumerable<Step> Guide()
    {
        for (var i = 0; i < 5 && _app.Window.FramebufferSize != Size; i++)
        {
            _app.Window.Size = Size - (_app.Window.FramebufferSize - _app.Window.Size) - (_app.Window.Size - Size);
            yield return new Wait(10);
        }
        _app.Audio.MasterVolume = 0.8f;
        _app.Audio.Crossfader = 0.5f;
        var listed = _app.Listed;
        _app.ListEverySong();
        yield return new Until(() => listed().Count == Songs.Length, 30 * 60, "the songs to be found");
        yield return new Until(() => listed().All(_app.IsAnalysed), 180 * 60, "the songs to be analysed");
        yield return new Wait(30);

        var (a, b) = (_app.Decks[0], _app.Decks[1]);
        var screen = _app.Screen;
        var browser = screen.Browser;
        const double QUICK = 0.05;
        Step Rest(double seconds = 0.6) => new Hold(seconds);
        float2? SongRow(int row) =>
            browser.List.ScreenPosition + new float2(260, browser.List.RowHeight * (row + 0.5f));
        float2? FolderRow(string name) => Row(name) is var (at, size) ? at + new float2(70, size.Y / 2) : null;

        // ---- Two songs loaded and playing in step, as in the middle of a mix.
        yield return new Do(() => browser.List.KeyDown(Key.Home, Modifiers.None));
        foreach (var step in BrowseTo(Songs[0].Title))
            yield return step;
        foreach (var step in Press(GlfwKey.Number1))
            yield return step;
        foreach (var step in BrowseTo(Songs[1].Title))
            yield return step;
        foreach (var step in Press(GlfwKey.Number2))
            yield return step;
        yield return new Until(() => a.IsLoaded && b.IsLoaded && a.Analysis is not null && b.Analysis is not null, 30 * 60, "the decks to load");
        yield return new Do(() =>
        {
            a.Seek(TimeSpan.FromSeconds(40));
            b.Seek(TimeSpan.FromSeconds(24));
            b.SyncLocked = true;
            a.Play();
            b.Play();
        });
        yield return Rest(4);

        // ---- The screen's parts.
        yield return new Shot("main");
        yield return new Shot("title-bar", () => Box(TitleBarOf(), 0));
        yield return new Shot("waveforms", () => Around(_app.Ui.Elements.SelectMany(Tree).Where(e => e is ScrollingWaveform || e is PhaseMeter), 0));
        yield return new Shot("deck-a", () => Box(DeckOf(0), 2));
        yield return new Shot("mixer", () => Box(Find(e => e is MixerPanel), 2));
        yield return new Shot("library", () => Union(2, Box(screen.FolderTree, 0), Box(browser, 0)));

        // ---- Hotcues: one set, its menu, then the suggestions from an empty pad's.
        foreach (var step in Press(GlfwKey.Q))
            yield return step;
        yield return Rest();
        foreach (var step in ClickOn(() => Pads(0).ElementAtOrDefault(0), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("hotcue-menu", () => Union(4, Box(DeckOf(0), 0), Boxed(Menu(), 0)));
        foreach (var step in Close())
            yield return step;
        foreach (var step in ClickOn(() => Pads(0).ElementAtOrDefault(2), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("empty-pad-menu", () => Union(4, Box(DeckOf(0), 0), Boxed(Menu(), 0)));
        foreach (var step in ClickOn(() => ButtonCalled("Suggest hot cues for this song"), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("suggested-hotcues", () => Box(DeckOf(0), 2));

        // ---- A loop playing.
        foreach (var step in Press(GlfwKey.V))
            yield return step;
        yield return Rest(1);
        yield return new Shot("loop", () => Box(DeckOf(0), 2));
        foreach (var step in Press(GlfwKey.V))
            yield return step;

        // ---- Pad modes: the list, then GRID's tools and the sampler.
        foreach (var step in ClickOn(() => PadModes(), seconds: QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("pad-modes", () => Union(4, Box(DeckOf(0), 0), Boxed(Menu(), 0)));
        foreach (var step in ClickOn(() => ButtonCalled("GRID", Menu()), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("grid-mode", () => Box(DeckOf(0), 2));
        foreach (var step in ClickOn(() => PadModes(), seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("SAMPLER", Menu()), seconds: QUICK))
            yield return step;
        yield return Rest();
        foreach (var step in ClickOn(() => Pads(0).ElementAtOrDefault(0), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("sampler-menu", () => Union(4, Box(DeckOf(0), 0), Boxed(Menu(), 0)));
        foreach (var step in Close())
            yield return step;
        foreach (var step in ClickOn(() => PadModes(), seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("HOT CUE", Menu()), seconds: QUICK))
            yield return step;
        yield return HideMouse();

        // ---- Effects: the list, and the phrase effects on FX's right-click.
        foreach (var step in ClickOn(() => Find(e => e is Dropdown<DeckEffect>, DeckOf(0)), seconds: QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("effect-list", () => Union(4, Box(DeckOf(0), 0), Boxed(Menu(), 0)));
        foreach (var step in Close())
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("FX", DeckOf(1)), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("fx-menu", () => Union(4, Box(DeckOf(1), 0), Boxed(Menu(), 0)));
        foreach (var step in Close())
            yield return step;

        // ---- Key shift on deck B, shown with key lock.
        foreach (var step in Press(GlfwKey.Number8, GlfwModifier.Alt))
            yield return step;
        yield return Rest();
        yield return new Shot("key-shift", () => Around([ButtonCalled("-", DeckOf(1)), ButtonCalled("=", DeckOf(1)), ButtonCalled("+", DeckOf(1)), ButtonCalled("KEY", DeckOf(1)), ButtonCalled("SYNC", DeckOf(1))], 40));
        foreach (var step in Press(GlfwKey.H, GlfwModifier.Alt))
            yield return step;

        // ---- The title bar's drop-downs.
        foreach (var (tooltip, name) in new[]
        {
            ("Headphones: what they hear, and how loud", "headphones-panel"),
            ("Master FX: an effect on the whole mix, timed by the deck leading it", "master-fx-panel"),
            ("Microphone: put it in the mix, its level, and talkover", "microphone-panel"),
            ("Stream the mix live to an Icecast server", "live-panel"),
        })
        {
            foreach (var step in ClickOn(() => WithTooltip(tooltip), seconds: QUICK))
                yield return step;
            yield return HideMouse();
            yield return Rest();
            var panel = name switch
            {
                "headphones-panel" => (Func<Element?>)(() => Find(e => e is HeadphonesPanel)),
                "master-fx-panel" => () => Find(e => e is MasterEffectsPanel),
                "microphone-panel" => () => Find(e => e is MicrophonePanel),
                _ => () => Find(e => e is LiveStreamPanel),
            };
            yield return new Shot(name, () => Union(4, Boxed(panel(), 0), Box(WithTooltip(tooltip), 0)));
            foreach (var step in Close())
                yield return step;
        }

        // Song requests, turned on to show their QR code.
        foreach (var step in ClickOn(() => WithTooltip("Song requests: guests ask for songs from their phones"), seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("TURN ON", Find(e => e is SongRequestsPanel)), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("requests-panel", () => Union(4, Boxed(Find(e => e is SongRequestsPanel), 0), Box(WithTooltip("Song requests: guests ask for songs from their phones"), 0)));
        foreach (var step in ClickOn(() => ButtonCalled("TURN OFF", Find(e => e is SongRequestsPanel)), seconds: QUICK))
            yield return step;
        foreach (var step in Close())
            yield return step;

        // ---- The library: a song's menu, the Music library's, a search, and Suggested next.
        foreach (var step in ClickOn(() => SongRow(2), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        // The menu and the rows beside it, not the whole width of the list.
        yield return new Shot("song-menu", () => Boxed(Menu(), 0) is var (at, size)
            ? Union(4, (new float2(browser.ScreenPosition.X, at.Y - 60), new float2(at.X + size.X - browser.ScreenPosition.X, size.Y + 60)))
            : null);
        foreach (var step in Close())
            yield return step;
        foreach (var step in ClickOn(() => FolderRow("Music library"), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("library-menu", () => Union(4, Box(screen.FolderTree, 0), Boxed(Menu(), 0)));
        foreach (var step in Close())
            yield return step;
        foreach (var step in Press(GlfwKey.F, GlfwModifier.Control))
            yield return step;
        foreach (var step in Type("~8A 120-126"))
            yield return step;
        yield return Rest();
        yield return new Shot("search", () => Box(browser, 2));
        foreach (var step in Press(GlfwKey.Escape, show: false))
            yield return step;
        foreach (var step in Press(GlfwKey.Escape, show: false))
            yield return step;
        foreach (var step in ClickOn(() => FolderRow("Suggested next"), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest(1);
        yield return new Shot("suggested-next", () => Box(browser, 2));
        foreach (var step in ClickOn(() => FolderRow("Music library"), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();

        // ---- Editing a song's details.
        foreach (var step in ClickOn(() => SongRow(2), MouseButton.Right, QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("Edit details..."), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("edit-details", () => Boxed(Find(e => e is DetailsDialog)));
        foreach (var step in Close())
            yield return step;

        // ---- The DJ edit dialog (closed again before anything's made).
        foreach (var step in ClickOn(() => SongRow(3), MouseButton.Right, QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("Make a DJ edit..."), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("dj-edit", () => Boxed(Find(e => e is DjEditDialog)));
        foreach (var step in Close())
            yield return step;

        // ---- The options, each tab, and the waveforms coloured by song structure.
        foreach (var step in ClickOn(() => WithTooltip("Options"), seconds: QUICK))
            yield return step;
        foreach (var tab in new[] { "Mixing", "Sound", "Screen", "Controls", "Library" })
        {
            foreach (var step in ClickOn(() => ButtonCalled(tab, screen.Options), seconds: QUICK))
                yield return step;
            yield return HideMouse();
            yield return Rest();
            yield return new Shot($"options-{tab.ToLowerInvariant()}", () => Boxed(screen.Options));
        }
        foreach (var step in ClickOn(() => ButtonCalled("Screen", screen.Options), seconds: QUICK))
            yield return step;
        // The bar markers' colour, picked.
        Element? BarsColour() => Find(e => e.GetType().Name == "ColourButton", screen.Options);
        foreach (var step in ClickOn(BarsColour, seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("bar-tip-colour", () => Union(4, Box(BarsColour(), 0), Boxed(Find(e => e is ColourPicker), 0)));
        // Once, which closes the picker and leaves the options open.
        foreach (var step in Press(GlfwKey.Escape, show: false))
            yield return step;
        foreach (var step in ClickOn(() => screen.Options.WaveformColours, seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("Song structure: each section in its colour", Menu()), seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("Controls", screen.Options), seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => ButtonCalled("Change keys...", screen.Options), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest();
        yield return new Shot("change-keys", () => Boxed(screen.Keys));
        // Its Close button can be below the bottom of the window, so it's closed as the button would.
        yield return new Do(screen.Keys.Close);
        foreach (var step in Close())
            yield return step;
        yield return Rest(1);

        ScrollingWaveform? WaveformA() => _app.Ui.Elements.SelectMany(Tree).OfType<ScrollingWaveform>().FirstOrDefault();
        yield return new Shot("structure", () => Box(WaveformA(), 0));
        foreach (var step in ClickOn(() => WaveformA() is { } w ? w.ScreenPosition + new float2(w.Size.X - 6 - 9, 5 + 9) : null, seconds: QUICK))
            yield return step;
        foreach (var step in ClickOn(() => WaveformA() is { } w ? w.ScreenPosition + new float2(w.Size.X * 0.3f, w.Size.Y / 2) : null, MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("structure-menu", () => Union(4, Box(WaveformA(), 0), Boxed(Menu(), 0)));
        foreach (var step in Close())
            yield return step;
        foreach (var step in ClickOn(() => WaveformA() is { } w ? w.ScreenPosition + new float2(w.Size.X - 6 - 9, 5 + 9) : null, seconds: QUICK))
            yield return step;
        yield return HideMouse();

        // ---- Every shortcut.
        foreach (var step in Press(KeyboardShortcuts.SHOW, GlfwModifier.Shift, label: "?"))
            yield return step;
        yield return Rest();
        yield return new Shot("shortcuts", () => Boxed(screen.Shortcuts, 0));
        foreach (var step in Close())
            yield return step;

        // ---- Recording.
        foreach (var step in ClickOn(() => Find(e => e is RecordButton), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest(2);
        yield return new Shot("recording", () => Union(6, Box(Find(e => e is RecordButton), 0), Box(ButtonCalled("LIVE"), 0)));
        foreach (var step in ClickOn(() => Find(e => e is RecordButton), seconds: QUICK))
            yield return step;
        yield return HideMouse();

        // ---- Auto-Mix: the warm-up set's menu and the panel.
        yield return new Do(() =>
        {
            a.Pause();
            b.Pause();
            a.SyncLocked = b.SyncLocked = false;
        });
        foreach (var step in ClickOn(() => FolderRow("Warm-up set"), MouseButton.Right, QUICK))
            yield return step;
        yield return Rest();
        yield return new Shot("playlist-menu", () => Union(4, Box(screen.FolderTree, 0), Boxed(Menu(), 0)));
        foreach (var step in ClickOn(() => ButtonCalled("Open in Auto-Mix"), seconds: QUICK))
            yield return step;
        yield return HideMouse();
        yield return Rest(1.5);
        yield return new Shot("automix", () => Box(screen.AutoMix, 2));
        foreach (var step in Close())
            yield return step;
    }
}
