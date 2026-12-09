using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cuepoint.Requests;

/// <summary>
/// The web page guests ask for songs on, served on the local network only: phones on the same Wi-Fi open it from
/// the QR code Cuepoint shows. A small HTTP server of its own, so nothing needs installing or allowing as an
/// administrator: the page at /, a search at /search?q=, a request posted to /ask (the song's id and the guest's
/// name), and the guest's requests at /mine. Each phone is told apart by a cookie it's given. Connections from
/// outside the local network are turned away.
/// </summary>
sealed class RequestServer : IDisposable
{
    /// <summary>
    /// The port it listens on unless another's chosen.
    /// </summary>
    public const int DEFAULT_PORT = 8380;

    const int MAX_HEADERS = 8 * 1024;
    const int MAX_BODY = 2 * 1024;
    const int MAX_CONNECTIONS = 32;
    const string COOKIE = "cuepoint-guest";
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    readonly SongRequests _requests;
    readonly TcpListener _listener;
    readonly SemaphoreSlim _connections = new(MAX_CONNECTIONS);
    readonly CancellationTokenSource _stop = new();
    readonly string _title;

    /// <summary>
    /// The port it's listening on.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Starts listening on <paramref name="port"/> (0 for any free one). Throws <see cref="SocketException"/> if it
    /// can't, as when another app has the port.
    /// </summary>
    /// <param name="title">What the page is headed.</param>
    /// <param name="bindTo">The address it listens on: every network's, unless it's given (as the tests give this
    /// computer's own).</param>
    public RequestServer(SongRequests requests, int port = DEFAULT_PORT, string title = "Ask for a song", IPAddress? bindTo = null)
    {
        _requests = requests;
        _title = title;
        _listener = new TcpListener(bindTo ?? IPAddress.Any, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>
    /// The addresses phones on the network can open it at, the network with a way out to the internet (the Wi-Fi's,
    /// most likely) first; none if the computer isn't on a network.
    /// </summary>
    public IReadOnlyList<string> Addresses => LocalAddresses().Select(address => $"http://{address}:{Port}/").ToList();

    static IEnumerable<IPAddress> LocalAddresses()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
        return interfaces
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Select(nic =>
            {
                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(gateway => !gateway.Address.Equals(IPAddress.Any) && !gateway.Address.Equals(IPAddress.IPv6Any));
                return (Addresses: properties.UnicastAddresses.Select(unicast => unicast.Address).Where(address => address.AddressFamily == AddressFamily.InterNetwork && IsLocal(address) && !IPAddress.IsLoopback(address) && !IsLinkLocal(address)), hasGateway);
            })
            .OrderByDescending(nic => nic.hasGateway)
            .SelectMany(nic => nic.Addresses)
            .Distinct();
    }

    static bool IsLinkLocal(IPAddress address) => address.GetAddressBytes() is [169, 254, ..];

    /// <summary>
    /// Whether <paramref name="address"/> is on a local network: a private range, link-local, or this computer.
    /// </summary>
    internal static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        return address.GetAddressBytes() switch
        {
            [10, ..] => true,
            [172, var b, ..] => b is >= 16 and <= 31,
            [192, 168, ..] => true,
            [169, 254, ..] => true,
            _ => false,
        };
    }

    async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (_stop.IsCancellationRequested)
                    return;
                continue;
            }
            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IsLocal(remote.Address) || !_connections.Wait(0))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                        await ServeAsync(client);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    // A phone gone, or too slow: nothing to do.
                }
                finally
                {
                    _connections.Release();
                }
            });
        }
    }

    sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers, string Body);

    async Task ServeAsync(TcpClient client)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(Timeout);
        var stream = client.GetStream();
        if (await ReadAsync(stream, timeout.Token) is not { } request)
        {
            await WriteAsync(stream, 400, "text/plain", "Bad request"u8.ToArray(), null, timeout.Token);
            return;
        }

        // A phone without a cookie is given one, so its requests are told from others'.
        var guest = Cookie(request.Headers.GetValueOrDefault("cookie")) is { } known && known.Length == 32 && known.All(char.IsAsciiHexDigitLower) ? known : null;
        var newGuest = guest is null ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : null;
        guest ??= newGuest!;
        var setCookie = newGuest is null ? null : $"{COOKIE}={newGuest}; Path=/; Max-Age=86400; SameSite=Strict; HttpOnly";

        var (status, type, body) = (request.Method, request.Path) switch
        {
            ("GET", "/") => (200, "text/html", Encoding.UTF8.GetBytes(RequestPage.Html(_title))),
            ("GET", "/search") => (200, "application/json", JsonSerializer.SerializeToUtf8Bytes(Search(request.Query.GetValueOrDefault("q") ?? ""), Json)),
            ("POST", "/ask") => Ask(guest, request.Body),
            ("GET", "/mine") => (200, "application/json", JsonSerializer.SerializeToUtf8Bytes(Mine(guest), Json)),
            ("GET", "/favicon.ico") => (404, "text/plain", "Not here"u8.ToArray()),
            (not ("GET" or "POST"), _) => (405, "text/plain", "Not allowed"u8.ToArray()),
            _ => (404, "text/plain", "Not here"u8.ToArray()),
        };
        await WriteAsync(stream, status, type, body, setCookie, timeout.Token);
    }

    sealed record Found(string Id, string Title, string Artist, string Length);

    IEnumerable<Found> Search(string query) =>
        _requests.Search(query).Select(song => new Found(song.Id, song.Title, song.Artist, song.Duration is { } length ? $"{(int)length.TotalMinutes}:{length.Seconds:00}" : ""));

    sealed record Asked(bool Ok, string Message);

    (int, string, byte[]) Ask(string guest, string body)
    {
        var form = Form(body);
        var (request, message) = _requests.Ask(guest, form.GetValueOrDefault("name") ?? "", form.GetValueOrDefault("id") ?? "");
        return (200, "application/json", JsonSerializer.SerializeToUtf8Bytes(new Asked(request is not null, message), Json));
    }

    sealed record Theirs(string Title, string Artist, string State);

    IEnumerable<Theirs> Mine(string guest) =>
        _requests.Of(guest).Select(request => new Theirs(
            request.Title,
            request.Artist,
            request.State switch
            {
                RequestState.Waiting => "waiting",
                RequestState.UpNext => "coming up",
                RequestState.Played => "played",
                _ => "not this time",
            }
        ));

    static string? Cookie(string? header) =>
        header?.Split(';').Select(part => part.Trim().Split('=', 2)).FirstOrDefault(pair => pair is [COOKIE, _])?[1];

    /// <summary>
    /// A URL's query or a posted form, as names and values.
    /// </summary>
    internal static Dictionary<string, string> Form(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            values.TryAdd(Unescape(parts[0]), parts.Length > 1 ? Unescape(parts[1]) : "");
        }
        return values;
    }

    static string Unescape(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return "";
        }
    }

    /// <summary>
    /// Reads a request: its line, its headers, and its body if it has one; null if it isn't one, or is too big.
    /// </summary>
    static async Task<Request?> ReadAsync(NetworkStream stream, CancellationToken cancel)
    {
        var buffer = new byte[MAX_HEADERS + MAX_BODY];
        var count = 0;
        var end = -1;
        while (end < 0)
        {
            if (count >= MAX_HEADERS)
                return null;
            var read = await stream.ReadAsync(buffer.AsMemory(count, MAX_HEADERS - count), cancel);
            if (read == 0)
                return null;
            count += read;
            end = buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8);
        }

        var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var length = 0;
        if (headers.TryGetValue("content-length", out var lengthText) && (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length > MAX_BODY))
            return null;
        var bodyStart = end + 4;
        while (count < bodyStart + length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count, bodyStart + length - count), cancel);
            if (read == 0)
                return null;
            count += read;
        }
        var body = Encoding.UTF8.GetString(buffer, bodyStart, length);

        var target = first[1];
        var question = target.IndexOf('?');
        var path = question < 0 ? target : target[..question];
        var query = question < 0 ? [] : Form(target[(question + 1)..]);
        return new Request(first[0], path, query, headers, body);
    }

    static async Task WriteAsync(NetworkStream stream, int status, string type, byte[] body, string? setCookie, CancellationToken cancel)
    {
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            _ => "Method Not Allowed",
        };
        var head = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} {reason}\r\n")
            .Append(CultureInfo.InvariantCulture, $"Content-Type: {type}; charset=utf-8\r\n")
            .Append(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n")
            .Append("Referrer-Policy: no-referrer\r\n")
            .Append("Content-Security-Policy: default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'\r\n")
            .Append("Connection: close\r\n");
        if (setCookie is not null)
            head.Append(CultureInfo.InvariantCulture, $"Set-Cookie: {setCookie}\r\n");
        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancel);
        await stream.WriteAsync(body, cancel);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
