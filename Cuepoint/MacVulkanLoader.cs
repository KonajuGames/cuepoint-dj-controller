using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Brutal.GlfwApi;

namespace Cuepoint;

/// <summary>
/// The Vulkan loader for Cuepoint run from its build folder on a Mac, as a debug build is, rather than from
/// Cuepoint.app, which carries its own. The build copies Homebrew's loader (brew install vulkan-loader molten-vk),
/// which finds Homebrew's MoltenVK by itself, beside the executable, where BRUTAL's Vulkan finds it first. GLFW
/// looks for one of its own, though, in /usr/local/lib before anywhere else, where an old Vulkan SDK may have left a
/// loader too old to make a window's surface with MoltenVK; so GLFW is handed the same one.
/// </summary>
[SupportedOSPlatform("macos")]
static unsafe class MacVulkanLoader
{
    /// <summary>
    /// Hands GLFW the loader beside the executable, if the build put one there; before GLFW starts. Does nothing
    /// inside Cuepoint.app, where GLFW finds the app's own.
    /// </summary>
    public static void ShareWithGlfwOutsideTheApp()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "..", "Frameworks", "libvulkan.1.dylib")))
            return;
        var path = Path.Combine(AppContext.BaseDirectory, "libvulkan.1.dylib");
        if (File.Exists(path)
            && NativeLibrary.TryLoad(path, out var loader)
            && NativeLibrary.TryGetExport(loader, "vkGetInstanceProcAddr", out var getProcAddress)
            && NativeLibrary.TryLoad("glfw", typeof(Glfw).Assembly, null, out var glfw)
            && NativeLibrary.TryGetExport(glfw, "glfwInitVulkanLoader", out var initVulkanLoader))
            ((delegate* unmanaged<nint, void>)initVulkanLoader)(getProcAddress);
    }
}
