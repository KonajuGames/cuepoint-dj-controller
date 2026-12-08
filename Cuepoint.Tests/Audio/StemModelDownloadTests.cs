using System.Net;
using System.Security.Cryptography;
using Cuepoint.Audio.Stems;

namespace Cuepoint.Tests.Audio;

public class StemModelDownloadTests
{
    static readonly Uri Url = new("https://example.test/htdemucs.onnx");

    // Answers every request with the same status and bytes, counting them.
    sealed class Server(HttpStatusCode status, byte[] body) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
        }
    }

    static byte[] Model() => Enumerable.Range(0, 3_000_000).Select(i => (byte)(i * 31)).ToArray();

    static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static async Task Finish(StemModelDownload download)
    {
        try
        {
            await download.Task!;
        }
        catch (Exception) { }
    }

    [Fact]
    public async Task The_model_is_downloaded_into_place_once_its_hash_is_right()
    {
        using var folder = new TempFolder();
        var path = folder["models", "htdemucs.onnx"];
        var model = Model();
        var server = new Server(HttpStatusCode.OK, model);
        using var download = new StemModelDownload(path, Url, Sha256(model), model.Length, server);

        download.Start();
        Assert.True(download.Downloading || File.Exists(path));
        await Finish(download);

        Assert.Null(download.Failed);
        Assert.Equal(model, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".part"));
        Assert.Equal(1, download.Progress);

        // There now, so not downloaded again.
        download.Start();
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task A_download_with_the_wrong_hash_is_thrown_away_and_not_tried_again_until_asked()
    {
        using var folder = new TempFolder();
        var path = folder["models", "htdemucs.onnx"];
        var model = Model();
        var server = new Server(HttpStatusCode.OK, model);
        using var download = new StemModelDownload(path, Url, new string('0', 64), model.Length, server);

        download.Start();
        await Finish(download);

        Assert.IsType<InvalidDataException>(download.Failed);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".part"));

        download.Start();
        Assert.Equal(1, server.Requests);

        download.ForgetFailure();
        download.Start();
        await Finish(download);
        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task A_download_of_the_wrong_size_fails()
    {
        using var folder = new TempFolder();
        var path = folder["htdemucs.onnx"];
        var model = Model();
        using var download = new StemModelDownload(path, Url, Sha256(model), model.Length + 1, new Server(HttpStatusCode.OK, model));

        download.Start();
        await Finish(download);

        Assert.IsType<InvalidDataException>(download.Failed);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_missing_download_fails()
    {
        using var folder = new TempFolder();
        var path = folder["htdemucs.onnx"];
        using var download = new StemModelDownload(path, Url, Sha256([]), 10, new Server(HttpStatusCode.NotFound, []));

        download.Start();
        await Finish(download);

        Assert.IsType<HttpRequestException>(download.Failed);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_new_install_gets_the_current_model()
    {
        using var folder = new TempFolder();
        var path = StemModelDownload.ModelPathIn(folder["models"]);

        Assert.Equal(folder["models", StemModelDownload.MODEL_FILE], path);
        Assert.False(StemModelDownload.ReplacesOlder(path));
    }

    [Fact]
    public void The_first_model_is_kept_except_on_a_mac()
    {
        using var folder = new TempFolder();
        var first = folder.File("models", StemModelDownload.FIRST_MODEL_FILE);
        var path = StemModelDownload.ModelPathIn(folder["models"]);

        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(folder["models", StemModelDownload.MODEL_FILE], path);
            Assert.True(StemModelDownload.ReplacesOlder(path));
        }
        else
        {
            Assert.Equal(first, path);
            Assert.False(StemModelDownload.ReplacesOlder(path));
        }

        // Once the current one's there, it's used everywhere.
        folder.File("models", StemModelDownload.MODEL_FILE);
        Assert.Equal(folder["models", StemModelDownload.MODEL_FILE], StemModelDownload.ModelPathIn(folder["models"]));
    }

    [Fact]
    public async Task Downloading_the_new_model_removes_the_old_one_and_what_core_ml_compiled_from_it()
    {
        using var folder = new TempFolder();
        var first = folder.File("models", StemModelDownload.FIRST_MODEL_FILE);
        folder.File("models", Path.GetFileName(Demucs.CoreMlCache(first)), "model.mlpackage");
        var other = folder.File("models", "notes.txt");
        var runtimeCache = Path.GetDirectoryName(folder.File("caches", "com.apple.e5rt.e5bundlecache", "25E253", "entry"))!;
        runtimeCache = Path.GetDirectoryName(runtimeCache)!;
        var path = folder["models", StemModelDownload.MODEL_FILE];
        var model = Model();
        using var download = new StemModelDownload(path, Url, Sha256(model), model.Length, new Server(HttpStatusCode.OK, model)) { CoreMlRuntimeCache = runtimeCache };

        download.Start();
        await Finish(download);

        Assert.Null(download.Failed);
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(first));
        Assert.Empty(Directory.EnumerateDirectories(folder["models"], "coreml-*"));
        Assert.True(File.Exists(other));
        // What Core ML made of the old model for the graphics card, too.
        Assert.False(Directory.Exists(runtimeCache));
    }

    [Fact]
    public async Task A_first_download_leaves_core_mls_cache_alone()
    {
        using var folder = new TempFolder();
        var entry = folder.File("caches", "com.apple.e5rt.e5bundlecache", "25E253", "entry");
        var path = folder["models", StemModelDownload.MODEL_FILE];
        var model = Model();
        using var download = new StemModelDownload(path, Url, Sha256(model), model.Length, new Server(HttpStatusCode.OK, model))
        {
            CoreMlRuntimeCache = folder["caches", "com.apple.e5rt.e5bundlecache"],
        };

        download.Start();
        await Finish(download);

        Assert.Null(download.Failed);
        Assert.True(File.Exists(entry));
    }

    [Fact]
    public void The_bundle_id_is_read_from_the_apps_info_plist()
    {
        using var folder = new TempFolder();
        var plist = folder["Info.plist"];
        File.WriteAllText(plist, """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>CFBundleName</key>
                <string>Cuepoint</string>
                <key>CFBundleIdentifier</key>
                <string>com.konajugames.cuepoint</string>
            </dict>
            </plist>
            """);

        Assert.Equal("com.konajugames.cuepoint", Demucs.BundleId(plist));
        Assert.Null(Demucs.BundleId(folder["missing.plist"]));
    }

    [Fact]
    public void Removing_older_models_keeps_the_one_in_use_and_its_compiled_model()
    {
        using var folder = new TempFolder();
        var first = folder.File("models", StemModelDownload.FIRST_MODEL_FILE);
        var compiled = Path.GetDirectoryName(folder.File("models", Path.GetFileName(Demucs.CoreMlCache(first)), "model.mlpackage"))!;

        StemModelDownload.RemoveOlder(first);

        Assert.True(File.Exists(first));
        Assert.True(Directory.Exists(compiled));
    }
}
