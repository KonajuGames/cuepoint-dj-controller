using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Cuepoint.Midi;

/// <summary>
/// MIDI through ALSA's sequencer (libasound, which every desktop Linux has), so a controller can be shared with other
/// software, as it is on Windows and a Mac, and its connections show in <c>aconnect -l</c>. Its inputs and outputs are
/// the sequencer's ports, by their own names ("DDJ-400 MIDI 1"), a second of the same name numbered as Windows numbers
/// them ("2- DDJ-400 MIDI 1"), which <see cref="ControllerName"/> knows either way.
/// </summary>
/// <remarks>
/// Two sequencer clients: one that only reads, on a thread of its own, and one for everything else (listing the ports,
/// and sending), shared by the window's thread and the MIDI clock's under a lock. Each input opened is a port of the
/// reading client's own, subscribed to the controller's, so what comes in says by the port it came to which input it's
/// for. ALSA's events are made back into MIDI's bytes, for <see cref="MidiBytes"/> to read as on a Mac.
/// </remarks>
[SupportedOSPlatform("linux")]
sealed unsafe partial class LinuxMidi : IMidiPorts, IDisposable
{
    const string ASOUND = "libasound.so.2";

    const int SND_SEQ_OPEN_OUTPUT = 1;
    const int SND_SEQ_OPEN_INPUT = 2;
    const int SND_SEQ_NONBLOCK = 1;

    const uint CAP_READ = 1 << 0;
    const uint CAP_WRITE = 1 << 1;
    const uint CAP_SUBS_READ = 1 << 5;
    const uint CAP_SUBS_WRITE = 1 << 6;
    const uint TYPE_MIDI_GENERIC = 1 << 1;
    const uint TYPE_APPLICATION = 1 << 20;

    const byte SND_SEQ_EVENT_NONE = 0;
    const byte SND_SEQ_EVENT_SYSEX = 130;
    const byte SND_SEQ_QUEUE_DIRECT = 253;
    const byte SND_SEQ_ADDRESS_SUBSCRIBERS = 254;
    const byte SND_SEQ_ADDRESS_UNKNOWN = 253;

    const int EAGAIN = 11;
    const short POLLIN = 1;

    // snd_seq_event_t, which has kept this layout since ALSA 0.9: type, flags, tag, queue, a time stamp, the source and
    // destination addresses (client, port), and twelve bytes of data.
    const int EVENT_SIZE = 28;
    const int EVENT_TYPE = 0;
    const int EVENT_QUEUE = 3;
    const int EVENT_SOURCE_PORT = 13;
    const int EVENT_DEST_CLIENT = 14;
    const int EVENT_DEST_PORT = 15;

    readonly nint _reader;
    readonly nint _other;
    readonly int _readerId = -1;
    readonly int _otherId = -1;
    readonly Lock _lock = new();
    readonly ConcurrentDictionary<int, Input> _inputs = new();
    readonly Thread? _thread;
    volatile bool _stopping;

    // The ports there were when last listed, so an index is the one the names were given for.
    List<SequencerPorts.Port> _sources = [];
    List<SequencerPorts.Port> _destinations = [];

    public LinuxMidi()
    {
        try
        {
            nint reader, other;
            if (snd_seq_open(&other, "default", SND_SEQ_OPEN_OUTPUT, 0) < 0)
                return;
            _other = other;
            snd_seq_set_client_name(_other, "Cuepoint");
            _otherId = snd_seq_client_id(_other);
            if (snd_seq_open(&reader, "default", SND_SEQ_OPEN_INPUT, SND_SEQ_NONBLOCK) < 0)
                return;
            _reader = reader;
            snd_seq_set_client_name(_reader, "Cuepoint");
            _readerId = snd_seq_client_id(_reader);
        }
        catch (DllNotFoundException e)
        {
            // No libasound (a container, say): no MIDI, as on a system with none.
            ErrorLog.Write("opening ALSA's MIDI, so there's none", e);
            return;
        }
        _thread = new Thread(Read) { IsBackground = true, Name = "MIDI in", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public IReadOnlyList<string> InputNames()
    {
        lock (_lock)
        {
            _sources = Listed(SequencerPorts.READABLE);
            return _sources.Select(port => port.Name).ToList();
        }
    }

    public IReadOnlyList<string> OutputNames()
    {
        lock (_lock)
        {
            _destinations = Listed(SequencerPorts.WRITABLE);
            return _destinations.Select(port => port.Name).ToList();
        }
    }

    public IDisposable? OpenInput(int index, Action<MidiMessage> received)
    {
        SequencerPorts.Port source;
        lock (_lock)
        {
            if (_reader == 0 || index < 0 || index >= _sources.Count)
                return null;
            source = _sources[index];
        }
        var port = snd_seq_create_simple_port(_reader, "Cuepoint in", CAP_WRITE | CAP_SUBS_WRITE, TYPE_MIDI_GENERIC | TYPE_APPLICATION);
        if (port < 0)
            return null;
        var input = new Input(this, port, source, received);
        _inputs[port] = input;
        if (snd_seq_connect_from(_reader, port, source.Client, source.Number) < 0)
        {
            input.Dispose();
            return null;
        }
        return input;
    }

    public IMidiOutput? OpenOutput(int index)
    {
        lock (_lock)
        {
            if (_other == 0 || index < 0 || index >= _destinations.Count)
                return null;
            var destination = _destinations[index];
            var port = snd_seq_create_simple_port(_other, "Cuepoint out", CAP_READ | CAP_SUBS_READ, TYPE_MIDI_GENERIC | TYPE_APPLICATION);
            if (port < 0)
                return null;
            nint encoder;
            if (snd_midi_event_new(16, &encoder) < 0)
            {
                snd_seq_delete_simple_port(_other, port);
                return null;
            }
            if (snd_seq_connect_to(_other, port, destination.Client, destination.Number) < 0)
            {
                snd_midi_event_free(encoder);
                snd_seq_delete_simple_port(_other, port);
                return null;
            }
            return new Output(this, port, destination, encoder);
        }
    }

    // Every port of every client but the system's, as the sequencer has them now. Called under the lock.
    List<SequencerPorts.Port> Listed(uint needed)
    {
        if (_other == 0)
            return [];
        var found = new List<SequencerPorts.Found>();
        nint client = 0, port = 0;
        try
        {
            if (snd_seq_client_info_malloc(&client) < 0 || snd_seq_port_info_malloc(&port) < 0)
                return [];
            snd_seq_client_info_set_client(client, -1);
            while (snd_seq_query_next_client(_other, client) >= 0)
            {
                var id = snd_seq_client_info_get_client(client);
                var clientName = Marshal.PtrToStringUTF8(snd_seq_client_info_get_name(client)) ?? "";
                snd_seq_port_info_set_client(port, id);
                snd_seq_port_info_set_port(port, -1);
                while (snd_seq_query_next_port(_other, port) >= 0)
                    found.Add(
                        new SequencerPorts.Found(
                            id,
                            clientName,
                            snd_seq_port_info_get_port(port),
                            Marshal.PtrToStringUTF8(snd_seq_port_info_get_name(port)) ?? "",
                            snd_seq_port_info_get_capability(port)
                        )
                    );
            }
        }
        finally
        {
            if (port != 0)
                snd_seq_port_info_free(port);
            if (client != 0)
                snd_seq_client_info_free(client);
        }
        return SequencerPorts.Choose(found, needed, [_readerId, _otherId]);
    }

    // The reading client's thread: waits for events, and hands each one's bytes to the input it came to.
    void Read()
    {
        nint decoder;
        if (snd_midi_event_new(256, &decoder) < 0)
            return;
        // Every message with its status byte, so one input's running status can't carry into another's.
        snd_midi_event_no_status(decoder, 1);
        var count = snd_seq_poll_descriptors_count(_reader, POLLIN);
        var fds = stackalloc PollFd[Math.Max(count, 1)];
        count = count > 0 ? snd_seq_poll_descriptors(_reader, fds, (uint)count, POLLIN) : 0;
        var bytes = stackalloc byte[256];
        try
        {
            if (count <= 0)
                return;
            while (!_stopping)
            {
                // Woken now and then without anything, to see whether it's time to stop.
                if (poll(fds, (nuint)count, 200) <= 0)
                    continue;
                while (!_stopping)
                {
                    byte* ev;
                    var got = snd_seq_event_input(_reader, &ev);
                    if (got == -EAGAIN)
                        break;
                    if (got < 0 || ev == null)
                        continue; // -ENOSPC: some were lost as the app fell behind; go on with what's next.
                    if (ev[EVENT_TYPE] == SND_SEQ_EVENT_SYSEX || !_inputs.TryGetValue(ev[EVENT_DEST_PORT], out var input))
                        continue;
                    var length = snd_midi_event_decode(decoder, bytes, 256, ev);
                    if (length > 0)
                        input.Read(new ReadOnlySpan<byte>(bytes, (int)length));
                }
            }
        }
        catch (Exception e)
        {
            ErrorLog.Write("reading MIDI", e);
        }
        finally
        {
            snd_midi_event_free(decoder);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _thread?.Join(500);
        foreach (var input in _inputs.Values)
            input.Dispose();
        lock (_lock)
        {
            if (_reader != 0)
                snd_seq_close(_reader);
            if (_other != 0)
                snd_seq_close(_other);
        }
    }

    sealed class Input(LinuxMidi midi, int port, SequencerPorts.Port source, Action<MidiMessage> received) : IDisposable
    {
        readonly MidiBytes _bytes = new();
        bool _closed;

        // Only ever on the reading thread.
        public void Read(ReadOnlySpan<byte> bytes) => _bytes.Read(bytes, received);

        public void Dispose()
        {
            if (_closed)
                return;
            _closed = true;
            midi._inputs.TryRemove(port, out _);
            snd_seq_disconnect_from(midi._reader, port, source.Client, source.Number);
            snd_seq_delete_simple_port(midi._reader, port);
        }
    }

    sealed class Output(LinuxMidi midi, int port, SequencerPorts.Port destination, nint encoder) : IMidiOutput
    {
        bool _closed;

        // From the window's thread and the MIDI clock's alike, so under the lock.
        public void Send(MidiMessage message)
        {
            var bytes = stackalloc byte[3];
            var length = MidiBytes.Write(message, new Span<byte>(bytes, 3));
            var ev = stackalloc byte[EVENT_SIZE];
            lock (midi._lock)
            {
                if (_closed)
                    return;
                new Span<byte>(ev, EVENT_SIZE).Clear();
                snd_midi_event_reset_encode(encoder);
                if (snd_midi_event_encode(encoder, bytes, length, ev) <= 0 || ev[EVENT_TYPE] == SND_SEQ_EVENT_NONE)
                    return;
                // To whatever's subscribed (the controller), now rather than through a queue.
                ev[EVENT_QUEUE] = SND_SEQ_QUEUE_DIRECT;
                ev[EVENT_SOURCE_PORT] = (byte)port;
                ev[EVENT_DEST_CLIENT] = SND_SEQ_ADDRESS_SUBSCRIBERS;
                ev[EVENT_DEST_PORT] = SND_SEQ_ADDRESS_UNKNOWN;
                snd_seq_event_output_direct(midi._other, ev);
            }
        }

        public void Dispose()
        {
            lock (midi._lock)
            {
                if (_closed)
                    return;
                _closed = true;
                snd_seq_disconnect_to(midi._other, port, destination.Client, destination.Number);
                snd_seq_delete_simple_port(midi._other, port);
                snd_midi_event_free(encoder);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(PollFd* fds, nuint count, int timeout);

    [LibraryImport(ASOUND, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int snd_seq_open(nint* handle, string name, int streams, int mode);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_close(nint handle);

    [LibraryImport(ASOUND, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int snd_seq_set_client_name(nint handle, string name);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_client_id(nint handle);

    [LibraryImport(ASOUND, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int snd_seq_create_simple_port(nint handle, string name, uint caps, uint type);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_delete_simple_port(nint handle, int port);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_connect_from(nint handle, int port, int sourceClient, int sourcePort);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_connect_to(nint handle, int port, int destinationClient, int destinationPort);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_disconnect_from(nint handle, int port, int sourceClient, int sourcePort);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_disconnect_to(nint handle, int port, int destinationClient, int destinationPort);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_client_info_malloc(nint* info);

    [LibraryImport(ASOUND)]
    private static partial void snd_seq_client_info_free(nint info);

    [LibraryImport(ASOUND)]
    private static partial void snd_seq_client_info_set_client(nint info, int client);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_client_info_get_client(nint info);

    [LibraryImport(ASOUND)]
    private static partial nint snd_seq_client_info_get_name(nint info);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_query_next_client(nint handle, nint info);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_port_info_malloc(nint* info);

    [LibraryImport(ASOUND)]
    private static partial void snd_seq_port_info_free(nint info);

    [LibraryImport(ASOUND)]
    private static partial void snd_seq_port_info_set_client(nint info, int client);

    [LibraryImport(ASOUND)]
    private static partial void snd_seq_port_info_set_port(nint info, int port);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_port_info_get_port(nint info);

    [LibraryImport(ASOUND)]
    private static partial nint snd_seq_port_info_get_name(nint info);

    [LibraryImport(ASOUND)]
    private static partial uint snd_seq_port_info_get_capability(nint info);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_query_next_port(nint handle, nint info);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_poll_descriptors_count(nint handle, short events);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_poll_descriptors(nint handle, PollFd* fds, uint space, short events);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_event_input(nint handle, byte** ev);

    [LibraryImport(ASOUND)]
    private static partial int snd_seq_event_output_direct(nint handle, byte* ev);

    [LibraryImport(ASOUND)]
    private static partial int snd_midi_event_new(nuint bufferSize, nint* parser);

    [LibraryImport(ASOUND)]
    private static partial void snd_midi_event_free(nint parser);

    [LibraryImport(ASOUND)]
    private static partial void snd_midi_event_no_status(nint parser, int on);

    [LibraryImport(ASOUND)]
    private static partial void snd_midi_event_reset_encode(nint parser);

    [LibraryImport(ASOUND)]
    private static partial nint snd_midi_event_encode(nint parser, byte* bytes, nint count, byte* ev);

    [LibraryImport(ASOUND)]
    private static partial nint snd_midi_event_decode(nint parser, byte* bytes, nint count, byte* ev);
}

/// <summary>
/// Which of ALSA's sequencer ports <see cref="LinuxMidi"/> lists, and by what names: apart, so it's tested anywhere.
/// </summary>
static class SequencerPorts
{
    const uint NO_EXPORT = 1 << 7;

    /// <summary>
    /// What a port that can be read from, by subscribing, can do: an input, as Cuepoint sees it.
    /// </summary>
    public const uint READABLE = (1 << 0) | (1 << 5);

    /// <summary>
    /// What a port that can be written to, by subscribing, can do: an output.
    /// </summary>
    public const uint WRITABLE = (1 << 1) | (1 << 6);

    /// <summary>
    /// A sequencer port, as listed.
    /// </summary>
    internal readonly record struct Port(int Client, int Number, string Name);

    /// <summary>
    /// A port as the sequencer describes it, before it's chosen to be listed or not.
    /// </summary>
    internal readonly record struct Found(int Client, string ClientName, int Number, string Name, uint Capabilities);

    /// <summary>
    /// The ports with <paramref name="needed"/>, in the sequencer's order, named for people. Left out: the system's
    /// own (the timer and the announcements), the kernel's Midi Through, PipeWire's bridges, Cuepoint's own, and any
    /// port that asks not to be connected to from outside. A port whose name is taken already is numbered, "2- name".
    /// </summary>
    internal static List<Port> Choose(IEnumerable<Found> found, uint needed, ICollection<int> own)
    {
        var ports = new List<Port>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var port in found)
        {
            if (port.Client == 0 || own.Contains(port.Client) || (port.Capabilities & needed) != needed || (port.Capabilities & NO_EXPORT) != 0)
                continue;
            if (port.ClientName == "Midi Through" || port.ClientName.StartsWith("PipeWire-", StringComparison.Ordinal))
                continue;
            var name = port.Name.Trim().Length > 0 ? port.Name.Trim() : port.ClientName.Trim();
            var count = seen.TryGetValue(name, out var before) ? before + 1 : 1;
            seen[name] = count;
            ports.Add(new Port(port.Client, port.Number, count == 1 ? name : $"{count}- {name}"));
        }
        return ports;
    }
}
