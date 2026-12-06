using System.Runtime.InteropServices;
using Brutal.VulkanApi;

namespace Cuepoint;

/// <summary>
/// Whether a debug build may switch on Vulkan's validation layer. A layer written for an older Vulkan than Cuepoint's
/// doesn't know its newer calls, and can crash on them (Khronos's 2021 layer does, in the Mac's /usr/local, on making
/// a pipeline for dynamic rendering), which no exception catches. So the layer must be written for Cuepoint's Vulkan
/// or later, or it isn't used.
/// </summary>
static unsafe class VulkanValidation
{
    const string LAYER = "VK_LAYER_KHRONOS_validation";

    /// <summary>
    /// The Vulkan Cuepoint uses: 1.3, as GpuContext asks for, encoded as Vulkan's versions are.
    /// </summary>
    static readonly uint Needed = MakeVersion(1, 3);

    /// <summary>
    /// Whether validation should be on, given that it's <paramref name="wanted"/>: off, with a word why, when the
    /// layer is too old for Cuepoint's Vulkan.
    /// </summary>
    public static bool Usable(bool wanted)
    {
        if (!wanted)
            return false;
        uint? version;
        try
        {
            version = LayerVersion();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        if (version is not { } found)
            return false;
        if (found < Needed)
        {
            Console.Error.WriteLine($"Vulkan validation off: its layer is for Vulkan {Describe(found)}, older than Cuepoint's {Describe(Needed)}");
            return false;
        }
        return true;
    }

    // The Vulkan the validation layer was written for, or null if there's none.
    static uint? LayerVersion()
    {
        int count = 0;
        if (Vulkan.PInvoke.vkEnumerateInstanceLayerProperties(&count, null) != VkResult.Success || count <= 0)
            return null;
        var layers = new VkLayerProperties[count];
        fixed (VkLayerProperties* first = layers)
        {
            if (Vulkan.PInvoke.vkEnumerateInstanceLayerProperties(&count, first) is not (VkResult.Success or VkResult.Incomplete))
                return null;
        }
        for (var i = 0; i < count; i++)
        {
            var layer = layers[i];
            if (Marshal.PtrToStringUTF8((nint)layer.LayerName) == LAYER)
                return (uint)layer.SpecVersion;
        }
        return null;
    }

    // VK_MAKE_API_VERSION with variant 0, and its patch left out: a version's patch never matters for this.
    internal static uint MakeVersion(uint major, uint minor) => major << 22 | minor << 12;

    static string Describe(uint version) => $"{version >> 22 & 0x7F}.{version >> 12 & 0x3FF}.{version & 0xFFF}";
}
