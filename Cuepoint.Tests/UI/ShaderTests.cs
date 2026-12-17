using System.Runtime.CompilerServices;
using Cue.Framework.Rendering;

namespace Cuepoint.Tests.UI;

/// <summary>
/// The UI's shaders, from cue-framework, are loaded as SPIR-V compiled ahead of time, so starting up needn't compile
/// them; each must be what its GLSL compiles to, or an edit to the GLSL wouldn't show. Run the tests with
/// CUE_UPDATE_SHADERS=1 to compile them afresh into cue-framework's Shaders folder after changing one.
/// </summary>
public class ShaderTests
{
    static string Shipped => Path.Combine(AppContext.BaseDirectory, "Shaders");

    /// <summary>
    /// Where cue-framework's shaders are kept, beside this repository.
    /// </summary>
    static string Source([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "cue-framework", "Cue.Framework", "Shaders"));

    public static IEnumerable<object[]> Glsl =>
        Directory.EnumerateFiles(Shipped).Where(path => Path.GetExtension(path) != ".spv").Select(path => new object[] { Path.GetFileName(path) });

    [Theory]
    [MemberData(nameof(Glsl))]
    public void Each_shader_is_loaded_as_what_its_GLSL_compiles_to(string name)
    {
        var compiled = ShaderLoader.Compile(Path.Combine(Shipped, name));
        if (Environment.GetEnvironmentVariable("CUE_UPDATE_SHADERS") == "1")
        {
            File.WriteAllBytes(Path.Combine(Source(), name + ".spv"), compiled);
            return;
        }

        var spv = Path.Combine(Shipped, name + ".spv");
        Assert.True(File.Exists(spv), $"{name} has no {name}.spv beside it; run the tests with CUE_UPDATE_SHADERS=1");
        Assert.True(
            File.ReadAllBytes(spv).AsSpan().SequenceEqual(compiled),
            $"{name}.spv isn't what {name} compiles to; run the tests with CUE_UPDATE_SHADERS=1"
        );
    }

    [Fact]
    public void There_are_shaders_to_check() => Assert.NotEmpty(Glsl);
}
