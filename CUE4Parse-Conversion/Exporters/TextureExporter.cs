using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Textures;

namespace CUE4Parse_Conversion.Exporters;

public sealed class TextureExporter(UTexture texture) : ExporterBase(texture)
{
    /// <summary>Whether the package actually holds pixels for this texture.</summary>
    /// <remarks>
    /// Render targets and media textures are filled in at run time: the package carries a
    /// PlatformData with zero mips and no virtual texture. Anything that wants to *refer* to a
    /// texture file has to ask this first — the file will not exist, because exporting it throws
    /// rather than writing an empty image, and a material pointing at a missing file is a
    /// dangling reference no consumer can resolve.
    /// </remarks>
    public static bool HasPixelData(UTexture texture)
    {
        var platformData = texture.PlatformData;
        if (platformData is null) return false;
        if (platformData is { VTData: { } vt } && vt.IsInitialized()) return true;
        return platformData.Mips is { Length: > 0 };
    }

    protected override IReadOnlyList<ExportFile> BuildExportFiles(CancellationToken ct = default)
    {
        Log.Debug("Decoding texture for platform {Platform} as {Format}", Session.Options.TexturePlatform, Session.Options.TextureFormat);

        var files = new List<ExportFile>();
        var all = Session.Options.ExportAllTextureMips;

        // Render targets and media textures carry no baked pixels — the engine fills them at
        // run time, so the package holds a PlatformData with zero mips and no virtual texture.
        // Falling through would decode mip -1 and report "Failed to decode texture mip -1",
        // which reads like a corrupt asset. Say what is actually true instead, and use
        // NotSupportedException so callers can tell "nothing to export here" apart from
        // "export went wrong".
        if (!HasPixelData(texture))
        {
            throw new NotSupportedException(
                $"'{texture.ExportType}' has no pixel data in the package (0 mips, no virtual texture); " +
                "render targets and media textures are filled at run time and cannot be exported");
        }
        if (all)
        {
            if (texture.PlatformData is { FirstMipToSerialize: >= 0, VTData: { } vt } && vt.IsInitialized())
            {
                for (var i = TextureDecoder.GetMinLevel(vt); i < vt.NumMips; i++)
                {
                    AddMip(i);
                }
            }
            else for (var i = 0; i < texture.PlatformData.Mips.Length; i++)
            {
                if (texture.PlatformData.Mips[i].EnsureValidBulkData(texture.MipDataProvider, i))
                {
                    AddMip(i);
                }
                else
                {
                    Log.Warning("Texture mip {Index} has no valid bulk data, skipping", i);
                }
            }
        }
        else
        {
            AddMip(texture.GetFirstMipIndex());
        }

        return files;

        void AddMip(int index)
        {
            ct.ThrowIfCancellationRequested();

            // A multi-layer virtual texture is several independent images (a lightmap is three
            // directional-coefficient layers plus sky occlusion), so write one file per layer.
            // Decoding it down to a single image would silently drop everything but layer 0.
            if (texture.PlatformData is { VTData: { NumLayers: > 1 } vtData } && vtData.IsInitialized())
            {
                var layers = TextureDecoder.DecodeVirtualTextureLayers(texture, vtData, index);
                for (var layer = 0; layer < layers.Length; layer++)
                {
                    var layerData = layers[layer].Encode(Session.Options, out var layerExt);
                    files.Add(new ExportFile(layerExt, layerData,
                        (all ? $"_MIP{index}" : "") + $"_LAYER{layer}"));
                }
                return;
            }

            var decoded = texture.DecodeMip(index, Session.Options.TexturePlatform);
            if (decoded == null)
            {
                if (all)
                {
                    Log.Warning("Failed to decode texture mip {Index}, skipping", index);
                }
                else
                {
                    throw new Exception($"Failed to decode texture mip {index}");
                }
                return;
            }

            if (texture is UTextureCube)
            {
                decoded = decoded.ToPanorama();
            }

            var data = decoded.Encode(Session.Options, out var ext);
            files.Add(new ExportFile(ext, data, all ? $"_MIP{index}" : null));
        }
    }
}
