using Brutal.Numerics;
using Cuepoint.Requests;

namespace Cuepoint.UI;

/// <summary>
/// A QR code, dark on white with its quiet border round it, as a phone's camera reads it best.
/// </summary>
sealed class QrView : Element
{
    const int QUIET = 4;

    /// <summary>
    /// The code shown, or null for none.
    /// </summary>
    public QrCode? Code { get; set; }

    /// <summary>
    /// How wide it's drawn, border and all.
    /// </summary>
    public float Width { get; set; } = 200;

    public override float2 Measure() => Size = Code is null ? float2.Zero : new float2(Width, Width);

    public override void Draw(Batch batch)
    {
        if (Code is not { } code)
            return;
        // Whole pixels to a module, so they're crisp, centred in the space.
        var modules = code.Size + 2 * QUIET;
        var module = MathF.Max(1, MathF.Floor(Width / modules));
        var at = new float2(MathF.Round(ScreenPosition.X + (Width - module * modules) / 2), MathF.Round(ScreenPosition.Y + (Width - module * modules) / 2));
        batch.AddRect(at, new float2(module * modules), Colors.White);
        var dark = Colors.Hex(0x000000);
        for (var y = 0; y < code.Size; y++)
        {
            for (var x = 0; x < code.Size; x++)
            {
                if (code[x, y])
                    batch.AddRect(at + new float2((x + QUIET) * module, (y + QUIET) * module), new float2(module), dark);
            }
        }
    }
}

/// <summary>
/// Song requests, dropped down from the title bar's REQ button: turning them on and off, the QR code and address
/// guests open on their phones, how many requests each phone can have waiting, and how many are waiting, with a way
/// to them. Clicking anywhere else, the button again, or <see cref="Close"/> (for Escape) puts it away. Call
/// <see cref="Refresh"/> once a frame.
/// </summary>
sealed class SongRequestsPanel : Panel
{
    const float WIDTH = 320;

    readonly Root _root;
    readonly Panel _box;
    readonly Label _heading;
    readonly Label _status;
    readonly QrView _qr;
    readonly Label _address;
    readonly Label _perPhoneName;
    readonly Dropdown<int> _perPhone;
    readonly Button _onOff;
    readonly Button _show;

    float2 _anchor;
    bool _pressedInBox;
    string? _shownAddress;

    public float2 ScreenSize { get; set; }

    /// <summary>
    /// The address guests open, while requests are on; null while they're off.
    /// </summary>
    public Func<string?> Address { get; set; } = () => null;

    /// <summary>
    /// How many requests are waiting.
    /// </summary>
    public Func<int> Waiting { get; set; } = () => 0;

    /// <summary>
    /// Why requests couldn't be turned on, until they're tried again.
    /// </summary>
    public string? Problem { get; set; }

    /// <summary>
    /// The on/off button was pressed.
    /// </summary>
    public event Action? OnOffPressed;

    /// <summary>
    /// SHOW REQUESTS was pressed.
    /// </summary>
    public event Action? ShowPressed;

    /// <summary>
    /// How many requests each phone can have waiting was changed.
    /// </summary>
    public event Action<int>? PerPhoneChosen;

    /// <summary>
    /// Where the list of how many per phone opens.
    /// </summary>
    public ContextMenu? Menu
    {
        set => _perPhone.Menu = value;
    }

    /// <summary>
    /// The choices of how many requests each phone can have waiting at once.
    /// </summary>
    public static readonly int[] PerPhoneChoices = [1, 2, 3, 5, 10];

    public SongRequestsPanel(Root root, int perPhone, Font small, Font body, Font bold)
    {
        _root = root;
        Visible = false;
        _box = Add(
            new Panel
            {
                Padding = 12,
                Background = Theme.PanelRaised,
                BorderColor = Theme.PanelBorder,
                BorderWidth = 1,
            }
        );
        _heading = Add(new Label(bold, "SONG REQUESTS") { Color = Theme.Text });
        _status = Add(new Label(body) { Color = Theme.Muted, MaxWidth = WIDTH, Wrap = true });
        _qr = Add(new QrView { Width = 220 });
        _address = Add(new Label(bold) { Color = Theme.Text, MaxWidth = WIDTH });
        _perPhoneName = Add(new Label(small, "PER PHONE") { Color = Theme.Muted });
        _perPhone = Add(
            new Dropdown<int>(body)
            {
                Width = 150,
                Items = () => PerPhoneChoices,
                Text = count => count == 1 ? "1 at a time" : $"{count} at a time",
                Selected = PerPhoneChoices.Contains(perPhone) ? perPhone : 3,
                Tooltip = "How many requests each phone can have waiting at once",
            }
        );
        _perPhone.Chosen += count => PerPhoneChosen?.Invoke(count);
        _onOff = Add(new Button(bold, "TURN ON") { MinSize = new float2(100, 28), FocusColor = Theme.Focus });
        _onOff.Clicked += _ => OnOffPressed?.Invoke();
        _show = Add(new Button(bold, "SHOW REQUESTS") { MinSize = new float2(100, 28), FocusColor = Theme.Focus });
        _show.Clicked += _ =>
        {
            Close();
            ShowPressed?.Invoke();
        };

        Clicked += _ =>
        {
            if (!_pressedInBox)
                Close();
        };
    }

    public override bool IsInteractive => true;
    public override Cursor Cursor => Cursor.Arrow;

    public override void PointerDown(float2 point, Modifiers modifiers) => _pressedInBox = _box.Contains(point);

    public override void SecondaryClick(float2 point)
    {
        if (!_box.Contains(point))
            Close();
    }

    public override bool KeyDown(Key key, Modifiers modifiers)
    {
        if (key != Key.Escape)
            return false;
        Close();
        return true;
    }

    /// <summary>
    /// Shows it with its top right corner at <paramref name="anchor"/>, or puts it away if it's showing.
    /// </summary>
    public void Toggle(float2 anchor)
    {
        if (Visible)
        {
            Close();
            return;
        }
        _anchor = anchor;
        Refresh();
        Visible = true;
    }

    public void Close()
    {
        if (!Visible)
            return;
        Visible = false;
        _root.Focus(null);
    }

    internal Button OnOffButton => _onOff;

    internal QrCode? Code => _qr.Code;

    public void Refresh()
    {
        var address = Address();
        if (address != _shownAddress)
        {
            _shownAddress = address;
            _qr.Code = address is null ? null : QrCode.For(address);
        }
        _qr.Visible = address is not null;
        _address.Text = address ?? "";
        _address.Visible = address is not null;
        _onOff.Text = address is null ? "TURN ON" : "TURN OFF";
        _onOff.Background = address is not null ? Theme.Mix(Theme.PanelRaised, Theme.Accent, 0.6f) : Theme.Control;
        var waiting = Waiting();
        (_status.Text, _status.Color) = (address, Problem) switch
        {
            (null, { } problem) => (problem, Theme.Warning),
            (null, _) => ("Guests on the same Wi-Fi as this computer search the library on their phones and ask for songs. Off until it's turned on.", Theme.Muted),
            _ => (
                $"Guests scan this, or open the address, on the same Wi-Fi. {(waiting == 0 ? "Nothing's waiting." : waiting == 1 ? "1 request is waiting." : $"{waiting} requests are waiting.")}",
                Theme.Text
            ),
        };
    }

    public override float2 Measure()
    {
        foreach (var child in Children)
            child.Measure();
        var height = _heading.Size.Y + 10 + _status.Size.Y + 10
            + (_qr.Visible ? _qr.Size.Y + 8 + _address.Size.Y + 10 : 0)
            + MathF.Max(_perPhone.Size.Y, _perPhoneName.Size.Y) + 12 + _onOff.Size.Y;
        _box.MinSize = new float2(WIDTH, height) + new float2(2 * _box.Padding, 2 * _box.Padding);
        _box.Measure();
        return Size = ScreenSize;
    }

    public override void Arrange(float2 position)
    {
        ArrangeSelf(position);
        void Place(Element child, float x, float y) => child.Arrange(new float2(MathF.Round(x), MathF.Round(y)));

        var boxAt = new float2(Math.Clamp(_anchor.X - _box.Size.X, 4, MathF.Max(4, ScreenSize.X - _box.Size.X - 4)), _anchor.Y);
        _box.Arrange(boxAt);
        var left = boxAt.X + _box.Padding;
        var y = boxAt.Y + _box.Padding;
        Place(_heading, left, y);
        y += _heading.Size.Y + 10;
        Place(_status, left, y);
        y += _status.Size.Y + 10;
        if (_qr.Visible)
        {
            Place(_qr, left + (WIDTH - _qr.Size.X) / 2, y);
            y += _qr.Size.Y + 8;
            Place(_address, left + (WIDTH - _address.Size.X) / 2, y);
            y += _address.Size.Y + 10;
        }
        var row = MathF.Max(_perPhone.Size.Y, _perPhoneName.Size.Y);
        Place(_perPhoneName, left, y + (row - _perPhoneName.Size.Y) / 2);
        Place(_perPhone, left + _perPhoneName.Size.X + 10, y + (row - _perPhone.Size.Y) / 2);
        y += row + 12;
        Place(_onOff, left, y);
        Place(_show, left + _onOff.Size.X + 8, y);
    }
}
