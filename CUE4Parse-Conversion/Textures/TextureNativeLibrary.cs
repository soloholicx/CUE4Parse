using System.Reflection;
using System.Resources;
using System.Security.Cryptography;

namespace CUE4Parse_Conversion.Textures;

internal static class TextureNativeLibrary
{
    /// <summary>
    /// Extracts an embedded native helper into the working directory so <c>DllImport</c> can load it.
    /// </summary>
    /// <remarks>
    /// The embedded payloads (<c>tegra_swizzle_x64.dll</c>, <c>crunch.dll</c>) are Windows PE images,
    /// so this can only ever succeed on Windows. Off Windows it used to write a foreign binary into
    /// the process working directory and then fail at the P/Invoke.
    /// <para>
    /// Callers must invoke this <b>lazily, from the specific code path that needs the library</b>.
    /// Calling it from a static constructor turns any failure into an opaque
    /// <see cref="TypeInitializationException"/> and takes the type's managed-only members down with it.
    /// </para>
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException">The current platform cannot load the payload.</exception>
    public static void Prepare(string dllName)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                $"'{dllName}' is an embedded Windows library, so it cannot be loaded on this platform. " +
                "The texture paths that depend on it are Windows-only.");

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"CUE4Parse_Conversion.Resources.{dllName}");
        if (stream == null)
            throw new MissingManifestResourceException($"Couldn't find {dllName} in Embedded Resources");

        var embeddedData = new byte[(int) stream.Length];
        stream.ReadExactly(embeddedData);

        var fileOk = false;
        var embeddedHash = SHA1.HashData(embeddedData);
        if (File.Exists(dllName))
            fileOk = embeddedHash.AsSpan().SequenceEqual(SHA1.HashData(File.ReadAllBytes(dllName)));

        if (!fileOk)
            File.WriteAllBytes(dllName, embeddedData);
    }
}
