using CUE4Parse_Conversion.Textures;
using CUE4Parse_Conversion.Options;
﻿using CUE4Parse_Conversion.Exporters;
using CUE4Parse_Conversion.Writers.USD;
using CUE4Parse.UE4.Assets.Exports.Material;

namespace CUE4Parse_Conversion.Formats.Materials;

/// <summary>
/// TODO: support layers (st, st1, st2, etc)
/// </summary>
public sealed class UsdMaterialFormat : IMaterialExportFormat
{
    public string DisplayName => "USD Material (.usda)";

    public ExportFile Build(string objectName, ExportOptions options, CMaterialParams2 parameters, string packageDirectory = "")
    {
        var matPrim = UsdPrim.Def("Material", objectName);
        var matName = matPrim.Name;

        matPrim.Add(new UsdAttribute("token", "outputs:surface.connect", UsdValue.Path($"/{matName}/PBRShader.outputs:surface")));

        var shader = UsdPrim.Def("Shader", "PBRShader");
        shader.Add(UsdAttribute.Uniform("token", "info:id", UsdValue.Token("UsdPreviewSurface")));
        shader.Add(UsdAttribute.Uniform("int", "inputs:useSpecularWorkflow", UsdValue.Int(0)));

        var hasDiffuseTexture = TryResolveTexture(parameters, options, [..CMaterialParams2.Diffuse[0], CMaterialParams2.FallbackDiffuse], packageDirectory, out var diffusePath);
        var hasDiffuseTint = parameters.TryGetLinearColor(out var diffuseColor, CMaterialParams2.DiffuseColors[0]);
        var wroteOpacity = false;

        if (hasDiffuseTexture)
        {
            var uvTex = MakeUvTexture("Diffuse", diffusePath, matName, "sRGB");
            if (hasDiffuseTint)
            {
                uvTex.Add(new UsdAttribute("float4", "inputs:scale", UsdValue.Tuple(diffuseColor.R, diffuseColor.G, diffuseColor.B, 1f)));
            }

            matPrim.Add(uvTex);
            shader.Add(new UsdAttribute("color3f", "inputs:diffuseColor.connect", UsdValue.Path($"/{matName}/Diffuse.outputs:rgb")));

            if (parameters.BlendMode != EBlendMode.BLEND_Opaque)
            {
                string alphaSource;
                if (hasDiffuseTint)
                {
                    matPrim.Add(MakeUvTexture("DiffuseAlpha", diffusePath, matName, "sRGB"));
                    alphaSource = "DiffuseAlpha";
                }
                else alphaSource = "Diffuse";
                shader.Add(new UsdAttribute("float", "inputs:opacity.connect", UsdValue.Path($"/{matName}/{alphaSource}.outputs:a")));
                wroteOpacity = true;

                if (parameters.BlendMode == EBlendMode.BLEND_Masked)
                {
                    shader.Add(new UsdAttribute("float", "inputs:opacityThreshold", UsdValue.Float(0.333f)));
                }
            }
        }
        else if (hasDiffuseTint)
        {
            shader.Add(new UsdAttribute("color3f", "inputs:diffuseColor", UsdValue.Tuple(diffuseColor.R, diffuseColor.G, diffuseColor.B)));

            // The blend mode was only ever consulted on the textured path above, so a material
            // carrying its colour as a constant came out fully opaque no matter what UE said.
            // The alpha is right there in the LinearColor just read: a panel authored at A=0.25
            // was exported as a solid wall.
            if (parameters.BlendMode != EBlendMode.BLEND_Opaque)
            {
                shader.Add(new UsdAttribute("float", "inputs:opacity", UsdValue.Float(diffuseColor.A)));
                wroteOpacity = true;

                // Masked wants a cutoff rather than a blend. Against a constant opacity this only
                // decides between fully present and fully gone, which is what UE does when the
                // mask itself is constant.
                if (parameters.BlendMode == EBlendMode.BLEND_Masked)
                {
                    shader.Add(new UsdAttribute("float", "inputs:opacityThreshold", UsdValue.Float(0.333f)));
                }
            }
        }

        if (TryResolveTexture(parameters, options, [..CMaterialParams2.Normals[0], CMaterialParams2.FallbackNormals], packageDirectory, out var normalPath))
        {
            var uvTex = MakeUvTexture("Normal", normalPath, matName, "raw");
            uvTex.Add(new UsdAttribute("float4", "inputs:bias", UsdValue.Tuple(-1f, -1f, -1f, -1f)));
            uvTex.Add(new UsdAttribute("float4", "inputs:scale", UsdValue.Tuple(2f, 2f, 2f, 2f)));
            matPrim.Add(uvTex);

            shader.Add(new UsdAttribute("normal3f", "inputs:normal.connect", UsdValue.Path($"/{matName}/Normal.outputs:rgb")));
        }

        if (TryResolveTexture(parameters, options, [..CMaterialParams2.SpecularMasks[0], CMaterialParams2.FallbackSpecularMasks], packageDirectory, out var specPath))
        {
            var uvTex = MakeUvTexture("Specular", specPath, matName, "raw", true);
            matPrim.Add(uvTex);

            shader.Add(new UsdAttribute("float", "inputs:roughness.connect", UsdValue.Path($"/{matName}/Specular.outputs:b")));
            shader.Add(new UsdAttribute("float", "inputs:metallic.connect", UsdValue.Path($"/{matName}/Specular.outputs:g")));
        }
        else
        {
            if (!parameters.TryGetScalar(out var roughness, "RoughnessMax", "SpecRoughnessMax", "Roughness"))
            {
                roughness = 1.0f;
            }
            shader.Add(new UsdAttribute("float", "inputs:roughness", UsdValue.Float(roughness)));

            if (parameters.TryGetScalar(out var metallic, "Metallic", "MetallicScale"))
            {
                shader.Add(new UsdAttribute("float", "inputs:metallic", UsdValue.Float(metallic)));
            }
        }

        if (TryResolveTexture(parameters, options, CMaterialParams2.Emissive[0], packageDirectory, out var emissivePath))
        {
            var uvTex = MakeUvTexture("Emissive", emissivePath, matName, "sRGB");
            if (parameters.TryGetLinearColor(out var emissiveColor, CMaterialParams2.EmissiveColors[0]))
            {
                uvTex.Add(new UsdAttribute("float4", "inputs:scale", UsdValue.Tuple(emissiveColor.R, emissiveColor.G, emissiveColor.B, emissiveColor.A)));
            }

            matPrim.Add(uvTex);
            shader.Add(new UsdAttribute("color3f", "inputs:emissiveColor.connect", UsdValue.Path($"/{matName}/Emissive.outputs:rgb")));
        }

        // Last resort for a translucent material that gave us nothing to derive alpha from.
        // Guarded: without the guard this appends a second inputs:opacity next to the one the
        // blend-mode branches already wrote, and a prim with the same attribute twice is not
        // something a consumer has to make sense of.
        if (!hasDiffuseTexture && !wroteOpacity && parameters.IsTranslucent)
        {
            shader.Add(new UsdAttribute("float", "inputs:opacity", UsdValue.Float(0.5f)));
        }

        shader.Add(new UsdAttribute("token", "outputs:surface", UsdValue.Declared));

        var primvar = UsdPrim.Def("Shader", "Primvar");
        primvar.Add(UsdAttribute.Uniform("token", "info:id", UsdValue.Token("UsdPrimvarReader_float2")));
        // UsdPrimvarReader_*.inputs:varname is declared `string` in the shader definition
        // registry (it was `token` before USD 20.11). Writing the old type makes
        // usdchecker report ShaderSdrCompliance.MismatchedPropertyType, and a consumer
        // that resolves the input through Sdr rather than by name loses the UV binding.
        primvar.Add(new UsdAttribute("string", "inputs:varname", UsdValue.String("st")));
        primvar.Add(new UsdAttribute("float2", "outputs:result", UsdValue.Declared));

        matPrim.Add(shader);
        matPrim.Add(primvar);

        return new ExportFile("usda", new UsdStage(matPrim).SerializeToBinary());
    }

    private bool TryResolveTexture(CMaterialParams2 parameters, ExportOptions options, string[] names, string packageDirectory, out string path)
    {
        // A texture with no pixels in the package must not be referenced: that PNG is never
        // written (TextureExporter throws NotSupportedException and the asset falls back to a
        // property dump), so pointing at it leaves a dangling path no consumer can resolve.
        // Render targets and media textures are the ones that land here.
        if (parameters.TryGetTexture2d(out var texture, names) && TextureExporter.HasPixelData(texture))
        {
            var ext = TextureEncoder.ExtensionFor(texture.Format, options.TextureFormat, options.ExportHdrTexturesAsHdr);
            path = ExporterBase.Resolve(texture, packageDirectory, ext);
            return true;
        }
        path = string.Empty;
        return false;
    }

    private UsdPrim MakeUvTexture(string name, string filePath, string matName, string colorSpace, bool ormOutputs = false)
    {
        var prim = UsdPrim.Def("Shader", name);
        prim.Add(UsdAttribute.Uniform("token", "info:id", UsdValue.Token("UsdUVTexture")));
        prim.Add(new UsdAttribute("asset", "inputs:file", UsdValue.AssetPath(filePath)));
        prim.Add(new UsdAttribute("float2", "inputs:st.connect", UsdValue.Path($"/{matName}/Primvar.outputs:result")));
        prim.Add(UsdAttribute.Uniform("token", "inputs:sourceColorSpace", UsdValue.Token(colorSpace)));

        if (ormOutputs)
        {
            prim.Add(new UsdAttribute("float", "outputs:r", UsdValue.Declared));
            prim.Add(new UsdAttribute("float", "outputs:g", UsdValue.Declared));
            prim.Add(new UsdAttribute("float", "outputs:b", UsdValue.Declared));
        }
        else
        {
            prim.Add(new UsdAttribute("float3", "outputs:rgb", UsdValue.Declared));
            prim.Add(new UsdAttribute("float", "outputs:a", UsdValue.Declared));
        }

        return prim;
    }
}
