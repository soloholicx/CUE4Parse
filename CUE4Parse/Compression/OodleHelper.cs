using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.InteropServices;

using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Readers;
using CUE4Parse.Utils;

using OodleDotNet;


namespace CUE4Parse.Compression;

public class OodleException : ParserException
{
    public OodleException(string? message = null, Exception? innerException = null) : base(message, innerException) { }
    public OodleException(FArchive reader, string? message = null, Exception? innerException = null) : base(reader, message, innerException) { }
}

public static class OodleHelper
{
    
    public const string OODLE_NAME_OLD = "oo2core_9_win64.dll";
    public const string OODLE_NAME_CURRENT = "oodle-data-shared.dll";
    public const string OODLE_NAME_LINUX = "liboodle-data-shared.so";

    private const string RELEASE_URL = "https://github.com/WorkingRobot/OodleUE/releases/download/2026-06-04-1357"; // 2.9.16
    private const string WINDOWS_ZIP = "clang-cl-x64-release.zip";
    private const string LINUX_ZIP = "gcc-x64-release.zip";

    /// <summary>
    /// Whether OodleUE publishes a native binary usable on the current platform.
    /// <para>
    /// The release carries Windows (<c>clang-cl-*</c>, <c>msvc-*</c>) and Linux (<c>gcc-*</c>) builds.
    /// Its <c>clang-arm64</c> asset is Linux aarch64 ELF, not macOS — there is no macOS build at all.
    /// Without this gate the <see langword="else"/> branch below hands macOS the Windows zip, so the
    /// process downloads a PE it can never <c>dlopen</c>.
    /// </para>
    /// <para>
    /// This is not a loss of capability: <see cref="Compression"/> registers the managed
    /// <c>OodleDecompressor</c> by default, and native Oodle only ever <em>replaces</em> it.
    /// </para>
    /// </summary>
    public static bool IsNativeDownloadSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    public static string OodleFileName => OperatingSystem.IsLinux() ? OODLE_NAME_LINUX : OODLE_NAME_CURRENT;
    public static Oodle? Instance { get; private set; }

    public static void Initialize(string? path = null) =>
        InitializeAsync(path).GetAwaiter().GetResult();

    public static async Task InitializeAsync(string? path = null, CancellationToken cancellationToken = default)
    {
        if (Instance is not null) return;

        if (path is null && CUE4ParseNatives.IsFeatureAvailable("Oodle\0"u8))
        {
            Initialize(new Oodle(NativeLibrary.Load(CUE4ParseNatives.LibraryName)));
            return;
        }

        var oodlePath = path;
        if (await DownloadOodleDllAsync(ref oodlePath, cancellationToken).ConfigureAwait(false) &&
            !string.IsNullOrWhiteSpace(oodlePath))
        {
            Initialize(new Oodle(oodlePath));
            return;
        }

        if (IsNativeDownloadSupported)
            Log.Warning("Oodle decompression failed: unable to download oodle dll");
        else
            Log.Information("No native Oodle build exists for this platform; falling back to the managed Oodle decompressor");
    }

    public static void Initialize(Oodle instance)
    {
        Instance?.Dispose();
        Instance = instance;
        Compression.UseNativeOodle(instance);
    }

    public static bool DownloadOodleDll() =>
        DownloadOodleDllAsync().GetAwaiter().GetResult();

    public static bool DownloadOodleDll(ref string? path) =>
        DownloadOodleDllAsync(ref path).GetAwaiter().GetResult();

    public static void Decompress(
        byte[] compressed,   int compressedOffset,   int compressedSize,
        byte[] uncompressed, int uncompressedOffset, int uncompressedSize,
        FArchive? reader = null)
    {
        var instance = Instance;
        if (instance is null)
        {
            ThrowDecompressionException(reader, "Oodle decompression failed: not initialized");
        }

        var decodedSize = instance.Decompress(compressed.AsSpan(compressedOffset, compressedSize),
            uncompressed.AsSpan(uncompressedOffset, uncompressedSize));

        if (decodedSize <= 0)
        {
            ThrowDecompressionException(reader, $"Oodle decompression failed with result {decodedSize}");
        }

        if (decodedSize < uncompressedSize)
        {
            // Not sure whether this should be an exception or not
            Log.Warning("Oodle decompression just decompressed {0} bytes of the expected {1} bytes", decodedSize, uncompressedSize);
        }
    }

    public static Task<bool> DownloadOodleDllAsync(CancellationToken cancellationToken = default)
    {
        string? path = null;
        return DownloadOodleDllAsync(ref path, cancellationToken);
    }

    public static Task<bool> DownloadOodleDllAsync(ref string? path, CancellationToken cancellationToken = default)
    {
        path = ResolvePath(path);
        return File.Exists(path)
            ? Task.FromResult(true)
            : DownloadOodleDllFromOodleUEAsync(HttpUtils.DownloadClient, path, cancellationToken);
    }

    public static async Task<bool> DownloadOodleDllFromOodleUEAsync(HttpClient client, string path, CancellationToken cancellationToken = default)
    {
        if (!IsNativeDownloadSupported)
        {
            // Never fetch a binary built for another OS: the else branch below is Windows-only,
            // so on macOS this used to download a PE that can never be loaded.
            Log.Information("Skipping native Oodle download: OodleUE publishes no build for this platform");
            return false;
        }

        (string? url, string? entryName) = OperatingSystem.IsLinux()
            ? ($"{RELEASE_URL}/{LINUX_ZIP}", $"lib/{OODLE_NAME_LINUX}")
            : ($"{RELEASE_URL}/{WINDOWS_ZIP}", $"bin/{OODLE_NAME_CURRENT}");

        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var zip = await ZipArchive.CreateAsync(responseStream, ZipArchiveMode.Read, true, null, cancellationToken).ConfigureAwait(false);
            var entry = zip.GetEntry(entryName);
            ArgumentNullException.ThrowIfNull(entry, "oodle entry in zip not found");
            await using var entryStream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var fs = File.Create(path);
            await entryStream.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);

            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                           UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                           UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            return true;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Uncaught exception while downloading oodle dll from OodleUE");
        }

        return false;
    }

    private static string ResolvePath(string? path)
    {
        return Path.GetFullPath(!string.IsNullOrWhiteSpace(path)
            ? path
            : !OperatingSystem.IsLinux() && File.Exists(OODLE_NAME_OLD) ? OODLE_NAME_OLD : OodleFileName);
    }

    [DoesNotReturn]
    private static void ThrowDecompressionException(FArchive? reader, string message)
    {
        if (reader is not null) throw new OodleException(reader, message);
        throw new OodleException(message);
    }
}
