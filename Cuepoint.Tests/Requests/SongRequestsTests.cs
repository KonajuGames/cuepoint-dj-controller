using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Cuepoint.Requests;

namespace Cuepoint.Tests.Requests;

/// <summary>
/// Guests asking for songs: searching, the limits on asking, and requests marked as they're acted on.
/// </summary>
public sealed class SongRequestsTests
{
    static SongRequests Make(int perPhone = 3)
    {
        var requests = new SongRequests { PerPhone = perPhone };
        requests.SetSongs(
        [
            (@"C:\Music\Beyonce - Halo.mp3", "Halo", "Beyoncé", TimeSpan.FromSeconds(261)),
            (@"C:\Music\Daft Punk - One More Time.mp3", "One More Time", "Daft Punk", TimeSpan.FromSeconds(320)),
            (@"C:\Music\Daft Punk - Digital Love.mp3", "Digital Love", "Daft Punk", null),
            (@"C:\Music\Robyn - Dancing On My Own.mp3", "Dancing On My Own", "Robyn", TimeSpan.FromSeconds(287)),
        ]);
        return requests;
    }

    static string Id(string path) => SongRequests.IdOf(path);

    const string HALO = @"C:\Music\Beyonce - Halo.mp3";
    const string ONE_MORE_TIME = @"C:\Music\Daft Punk - One More Time.mp3";
    const string DIGITAL_LOVE = @"C:\Music\Daft Punk - Digital Love.mp3";
    const string ROBYN = @"C:\Music\Robyn - Dancing On My Own.mp3";

    [Fact]
    public void A_search_needs_every_word_in_the_artist_or_title_ignoring_case_and_accents()
    {
        var requests = Make();

        Assert.Equal(["Halo"], requests.Search("beyonce").Select(song => song.Title));
        Assert.Equal(["Digital Love", "One More Time"], requests.Search("DAFT punk").Select(song => song.Title));
        Assert.Equal(["One More Time"], requests.Search("punk time").Select(song => song.Title));
        Assert.Empty(requests.Search("   "));
        Assert.Empty(requests.Search("abba"));
    }

    [Fact]
    public void Ids_don_t_give_the_path_away_and_ignore_its_case()
    {
        Assert.Equal(16, Id(HALO).Length);
        Assert.DoesNotContain("Music", Id(HALO));
        Assert.Equal(Id(HALO), Id(HALO.ToLowerInvariant()));
        Assert.NotEqual(Id(HALO), Id(ROBYN));
    }

    [Fact]
    public void A_request_is_kept_with_the_guest_s_name_and_taken_in_once()
    {
        var requests = Make();

        var (request, _) = requests.Ask("phone1", "  Sam\n ", Id(HALO));

        Assert.NotNull(request);
        Assert.Equal("Sam", request.Name);
        Assert.Equal(HALO, request.Path);
        Assert.Equal("Halo", Assert.Single(requests.TakeNew()).Title);
        Assert.Empty(requests.TakeNew());
        Assert.Single(requests.Open);
    }

    [Fact]
    public void A_long_name_is_cut_short()
    {
        var (request, _) = Make().Ask("phone1", new string('a', 100), Id(HALO));

        Assert.Equal(SongRequests.NAME_LENGTH, request!.Name.Length);
    }

    [Fact]
    public void Each_phone_has_only_so_many_waiting_and_can_t_ask_for_one_twice()
    {
        var requests = Make(perPhone: 2);

        Assert.NotNull(requests.Ask("phone1", "", Id(HALO)).Request);
        var (twice, why) = requests.Ask("phone1", "", Id(HALO));
        Assert.Null(twice);
        Assert.Contains("already", why);
        Assert.NotNull(requests.Ask("phone1", "", Id(ROBYN)).Request);
        var (third, full) = requests.Ask("phone1", "", Id(DIGITAL_LOVE));
        Assert.Null(third);
        Assert.Contains("2 requests waiting", full);

        // Another phone can ask for the same song, and one played makes room.
        Assert.NotNull(requests.Ask("phone2", "", Id(HALO)).Request);
        Assert.Equal(2, requests.Mark(HALO, RequestState.Played));
        Assert.NotNull(requests.Ask("phone1", "", Id(DIGITAL_LOVE)).Request);
    }

    [Fact]
    public void A_song_that_isn_t_there_can_t_be_asked_for()
    {
        var (request, why) = Make().Ask("phone1", "", "0123456789abcdef");

        Assert.Null(request);
        Assert.Contains("isn't here", why);
    }

    [Fact]
    public void Requests_move_on_as_they_re_acted_on_and_each_guest_sees_their_own()
    {
        var requests = Make();
        requests.Ask("phone1", "Sam", Id(HALO));
        requests.Ask("phone1", "Sam", Id(ROBYN));
        requests.Ask("phone2", "Jo", Id(ONE_MORE_TIME));
        var version = requests.Version;

        Assert.Equal(1, requests.Mark(ROBYN.ToUpperInvariant(), RequestState.UpNext));
        Assert.Equal(1, requests.Mark(HALO, RequestState.TurnedDown));
        Assert.Equal(0, requests.Mark(HALO, RequestState.Played));

        Assert.True(requests.Version > version);
        Assert.Equal([ROBYN, ONE_MORE_TIME], requests.Open.Select(request => request.Path));
        Assert.Equal([(ROBYN, RequestState.UpNext), (HALO, RequestState.TurnedDown)], requests.Of("phone1").Select(request => (request.Path, request.State)));
    }
}

/// <summary>
/// The page guests ask on, served over this computer's own network connection.
/// </summary>
public sealed class RequestServerTests : IDisposable
{
    readonly SongRequests _requests = new();
    readonly RequestServer _server;
    readonly HttpClient _client;
    readonly CookieContainer _cookies = new();

    public RequestServerTests()
    {
        _requests.SetSongs([(@"C:\Music\Halo.mp3", "Halo", "Beyoncé", TimeSpan.FromSeconds(261)), (@"C:\Music\<b>.mp3", "<script>", "Tag", null)]);
        _server = new RequestServer(_requests, port: 0, title: "Ask <DJ>", bindTo: IPAddress.Loopback);
        _client = new HttpClient(new HttpClientHandler { CookieContainer = _cookies }) { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }

    sealed record Found(string Id, string Title, string Artist, string Length);

    sealed record Asked(bool Ok, string Message);

    sealed record Theirs(string Title, string Artist, string State);

    [Fact]
    public async Task The_page_comes_with_a_cookie_and_its_title_escaped()
    {
        var response = await _client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("<title>Ask &lt;DJ&gt;</title>", page);
        Assert.Single(_cookies.GetCookies(_client.BaseAddress!));
    }

    [Fact]
    public async Task A_search_finds_songs_without_their_paths()
    {
        var text = await _client.GetStringAsync("/search?q=" + Uri.EscapeDataString("beyonce"));
        var found = await _client.GetFromJsonAsync<Found[]>("/search?q=halo");

        Assert.DoesNotContain("Music", text);
        var halo = Assert.Single(found!);
        Assert.Equal(("Halo", "Beyoncé", "4:21"), (halo.Title, halo.Artist, halo.Length));
        Assert.Equal(SongRequests.IdOf(@"C:\Music\Halo.mp3"), halo.Id);
    }

    [Fact]
    public async Task Asking_comes_in_as_a_request_and_shows_in_the_guest_s_own()
    {
        await _client.GetAsync("/");
        var id = SongRequests.IdOf(@"C:\Music\Halo.mp3");

        var response = await _client.PostAsync("/ask", new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = id, ["name"] = "Sam & Jo" }));
        var asked = await response.Content.ReadFromJsonAsync<Asked>();
        var again = await (await _client.PostAsync("/ask", new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = id }))).Content.ReadFromJsonAsync<Asked>();

        Assert.True(asked!.Ok);
        Assert.False(again!.Ok);
        var request = Assert.Single(_requests.Open);
        Assert.Equal("Sam & Jo", request.Name);
        _requests.Mark(request.Path, RequestState.UpNext);
        var mine = await _client.GetFromJsonAsync<Theirs[]>("/mine");
        Assert.Equal([new Theirs("Halo", "Beyoncé", "coming up")], mine!);

        // Another phone sees none of them.
        using var other = new HttpClient { BaseAddress = _client.BaseAddress };
        Assert.Empty((await other.GetFromJsonAsync<Theirs[]>("/mine"))!);
    }

    [Fact]
    public async Task Anything_else_isn_t_there()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/secret")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.DeleteAsync("/ask")).StatusCode);
    }

    [Fact]
    public async Task A_request_too_big_is_turned_away()
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /ask HTTP/1.1\r\nHost: x\r\nContent-Length: 999999\r\n\r\n"));
        var reply = new byte[64];
        var read = await stream.ReadAsync(reply);

        Assert.StartsWith("HTTP/1.1 400", Encoding.ASCII.GetString(reply, 0, read));
        Assert.Empty(_requests.Open);
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.4.0.1", true)]
    [InlineData("172.20.1.1", true)]
    [InlineData("172.32.1.1", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("2001:4860::8888", false)]
    [InlineData("::ffff:192.168.0.2", true)]
    public void Only_the_local_network_is_let_in(string address, bool local) =>
        Assert.Equal(local, RequestServer.IsLocal(IPAddress.Parse(address)));

    [Fact]
    public void A_form_s_values_are_unescaped_and_a_bad_escape_left_as_it_is()
    {
        var form = RequestServer.Form("id=abc&name=Sam+%26+Jo&empty=&bad=%zz");

        Assert.Equal("abc", form["id"]);
        Assert.Equal("Sam & Jo", form["name"]);
        Assert.Equal("", form["empty"]);
        Assert.Equal("%zz", form["bad"]);
    }
}

/// <summary>
/// The QR code for the page's address, against the standard's own worked values.
/// </summary>
public sealed class QrCodeTests
{
    [Fact]
    public void Error_correction_matches_the_standard_s_example()
    {
        // "HELLO WORLD" at 1-M, as worked through in the standard's annex.
        byte[] data = [32, 91, 11, 120, 209, 114, 220, 77, 67, 64, 236, 17, 236, 17, 236, 17];

        Assert.Equal([196, 35, 39, 119, 235, 215, 231, 226, 93, 23], QrCode.Remainder(data, QrCode.Divisor(10)));
    }

    [Theory]
    [InlineData(1, 0, 0b111011111000100)]
    [InlineData(0, 0, 0b101010000010010)]
    [InlineData(0, 5, 0b100000011001110)]
    [InlineData(0, 7, 0b100101010100000)]
    [InlineData(3, 2, 0b011111100110001)]
    public void Format_bits_match_the_standard_s_table(int level, int mask, int bits) =>
        Assert.Equal(bits, QrCode.FormatBits(level, mask));

    [Fact]
    public void An_address_fits_a_small_code_with_its_finders_in_three_corners()
    {
        var code = QrCode.For("http://192.168.1.23:8380/");

        Assert.Equal(2, code.Version);
        Assert.Equal(25, code.Size);
        foreach (var (x, y) in new[] { (0, 0), (code.Size - 7, 0), (0, code.Size - 7) })
        {
            // Dark round the edge, light inside it, dark in the middle.
            Assert.True(code[x, y] && code[x + 6, y + 6]);
            Assert.False(code[x + 1, y + 1]);
            Assert.True(code[x + 3, y + 3]);
        }
    }

    [Fact]
    public void Longer_text_takes_a_bigger_version_and_too_long_is_refused()
    {
        Assert.Equal(10, QrCode.For(new string('a', 213)).Version);
        Assert.Throws<ArgumentException>(() => QrCode.For(new string('a', 214)));
    }
}
