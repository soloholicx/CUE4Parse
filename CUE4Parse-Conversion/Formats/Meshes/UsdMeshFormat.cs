using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Formats.Animations;
using CUE4Parse_Conversion.Writers.ActorX.Structs.Animations;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Writers.USD;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;

namespace CUE4Parse_Conversion.Formats.Meshes;

public class UsdMeshFormat : IMeshExportFormat
{
    public string DisplayName => "USD Mesh (.usda)";

    public IReadOnlyList<ExportFile> BuildSkeletalMesh(string objectName, ExportOptions options, SkeletalMeshDto dto, IReadOnlyDictionary<string, string>? materialPaths = null)
        => BuildSkeletalMesh(objectName, options, dto, materialPaths, null);

    /// <param name="wrapMainLod">
    /// Given the finished <c>SkelRoot</c> of the first LOD, returns the stage to write for it.
    /// Lets <see cref="BuildSkeletalMeshWithAnimations"/> reuse this method's LOD, socket,
    /// material and blend-shape handling instead of restating it.
    /// </param>
    private IReadOnlyList<ExportFile> BuildSkeletalMesh(string objectName, ExportOptions options, SkeletalMeshDto dto, IReadOnlyDictionary<string, string>? materialPaths, Func<UsdPrim, UsdStage>? wrapMainLod)
    {
        var results = new List<ExportFile>();
        var root = dto.ToSkelRoot();

        var sockets = CreateSockets(dto.Sockets, options.SocketFormat);
        if (sockets is not null) root.Add(sockets);

        var materials = CreateMaterials(dto.Materials, materialPaths, out var materialsBySlot);
        if (materials is not null) root.Add(materials);

        // With a wrapper, the main LOD goes last. Wrapping re-parents the SkelRoot, and prim
        // paths are resolved by walking up to the root — a later LOD would then emit
        // `skel:skeleton = </Rig/Mesh/Skeleton>` while its own stage root is the SkelRoot,
        // i.e. a relationship pointing outside the stage. Ordering sidesteps that entirely.
        var order = wrapMainLod is null || dto.LODs.Count <= 1
            ? dto.LODs
            : [.. dto.LODs.Skip(1), dto.LODs[0]];

        foreach (var lod in order)
        {
            var lodPrim = CreateLod(lod, lod._suffix, materialsBySlot);
            lodPrim.Add(new UsdRelationship("skel:skeleton", root.Children[0]));
            if (options.ExportMorphTargets && dto.MorphTargets is { Length: > 0 } morphTargets)
            {
                AddBlendShapes(lodPrim, morphTargets, lod.SourceLodIndex);
            }
            root.Add(lodPrim);

            var stage = wrapMainLod is not null && ReferenceEquals(lod, dto.LODs[0])
                ? wrapMainLod(root)
                : new UsdStage(root);
            results.Add(new ExportFile("usda", stage.SerializeToBinary(), lod._suffix));

            root.Children.RemoveAt(root.Children.Count - 1);
        }

        return results;
    }

    /// <summary>
    /// Exports a skeletal mesh together with animations, as one stage per LOD, with the clips
    /// on the main LOD.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the shape Unreal needs; <see cref="UsdSkelRig"/> documents why a mesh file plus
    /// separate animation files cannot work there. Blender is happy either way, so the
    /// per-asset exports remain the default and this is an explicit opt-in.
    /// </para>
    /// <para>
    /// The caller supplies the pairing. Nothing in cooked data points from a skeleton back to
    /// the meshes that use it, and the relationship is one-to-many in practice — one shared
    /// skeleton in Thunder Tier One carries 1,142 animations across 100 meshes — so the exporter
    /// has no way to infer it.
    /// </para>
    /// <para>
    /// Every clip is sampled at the same rate, the fastest among them. One layer carries a
    /// single <c>timeCodesPerSecond</c>, so the alternative is retiming already-sampled data,
    /// which quantises each clip twice. Sampling straight onto the shared rate never
    /// undersamples: the fastest clip keeps its own rate and the rest gain interpolated frames.
    /// </para>
    /// </remarks>
    public IReadOnlyList<ExportFile> BuildSkeletalMeshWithAnimations(
        string objectName, ExportOptions options, SkeletalMeshDto dto,
        IReadOnlyList<(string Name, CAnimSet AnimSet)> animations,
        IReadOnlyDictionary<string, string>? materialPaths = null)
    {
        if (animations.Count == 0)
            return BuildSkeletalMesh(objectName, options, dto, materialPaths);

        var rate = animations.Max(a => UsdAnimFormat.NativeRate(a.AnimSet));
        var sampled = animations
            .Select(a => UsdAnimFormat.Sample(a.Name, a.AnimSet, rate))
            .ToArray();

        var results = new List<ExportFile>();
        foreach (var file in BuildSkeletalMesh(objectName, options, dto, materialPaths, skelRoot =>
        {
            // Only the main LOD gets the clips. Repeating them per LOD would multiply the
            // keyframe data by the LOD count for no gain — the animation is identical.
            var rig = UsdSkelRig.Assemble(objectName, skelRoot, [.. sampled.Select(s => s.Animation)]);
            var stage = new UsdStage(rig);
            stage.AddMetadata("timeCodesPerSecond", (double) rate);
            stage.AddMetadata("startTimeCode", 0.0);
            stage.AddMetadata("endTimeCode", (double) (sampled.Max(s => s.TotalFrames) - 1));
            return stage;
        }))
        {
            results.Add(file);
        }
        return results;
    }

    public IReadOnlyList<ExportFile> BuildStaticMesh(string objectName, ExportOptions options, StaticMeshDto dto, IReadOnlyDictionary<string, string>? materialPaths = null)
    {
        var results = new List<ExportFile>();

        var sockets = CreateSockets(dto.Sockets, options.SocketFormat);
        var materials = CreateMaterials(dto.Materials, materialPaths, out var materialsBySlot);

        foreach (var lod in dto.LODs)
        {
            var root = CreateLod(lod, lod._suffix, materialsBySlot);
            if (sockets is not null) root.Add(sockets);
            if (materials is not null) root.Add(materials);

            var stage = new UsdStage(root);
            results.Add(new ExportFile("usda", stage.SerializeToBinary(), lod._suffix));

            root.Children.RemoveAt(root.Children.Count - 1);
        }

        return results;
    }

    public IReadOnlyList<ExportFile> BuildSkeleton(string objectName, ExportOptions options, SkeletonDto dto)
    {
        var root = dto.ToSkelRoot();

        var sockets = options.SocketFormat != ESocketFormat.None ? CreateSockets(dto.Sockets) : null;
        if (sockets is not null) root.Add(sockets);

        var stage = new UsdStage(root);
        return [new ExportFile("usda", stage.SerializeToBinary())];
    }

    private UsdPrim? CreateSockets(FPackageIndex[]? sockets, ESocketFormat format = ESocketFormat.None)
    {
        if (sockets is not { Length: > 0 } || format == ESocketFormat.None) return null;

        var scope = UsdPrim.Def("Scope", "Sockets");
        foreach (var ptr in sockets)
        {
            switch (ptr.Load())
            {
                case USkeletalMeshSocket sk:
                {
                    var socketPrim = UsdPrim.Def("Xform", sk.SocketName.Text);
                    // TODO: compute matrix relative to bone
                    socketPrim.Add(new FTransform(sk.RelativeRotation, sk.RelativeLocation, sk.RelativeScale).ToMatrixAttributes());
                    socketPrim.Add(UsdAttribute.CustomUniform("string", "unrealBoneName", sk.BoneName.Text));
                    scope.Add(socketPrim);
                    break;
                }
                case UStaticMeshSocket st:
                {
                    var socketPrim = UsdPrim.Def("Xform", st.SocketName.Text);
                    socketPrim.Add(new FTransform(st.RelativeRotation, st.RelativeLocation, st.RelativeScale).ToMatrixAttributes());
                    scope.Add(socketPrim);
                    break;
                }
            }
        }
        return scope;
    }
    /// <summary>
    /// Builds the <c>Materials</c> scope and, alongside it, a lookup from UE material slot index
    /// to the prim that slot resolves to.
    /// </summary>
    /// <remarks>
    /// The lookup is the point of this. Slots that share a name collapse onto one prim, so the
    /// scope's child list is shorter than the slot list and its positions no longer correspond to
    /// slot indices. Binding a section by indexing the children with <c>section.MaterialIndex</c>
    /// therefore either reaches past the end — the section gets no binding at all and its faces
    /// render untextured — or lands on whichever material happens to sit at that position, which
    /// is a different material than the one UE assigned. Both are silent.
    /// </remarks>
    private UsdPrim? CreateMaterials(MeshMaterialDto[] materials, IReadOnlyDictionary<string, string>? materialPaths, out UsdPrim?[] bySlot)
    {
        bySlot = [];
        if (materials is not { Length: > 0 }) return null;

        bySlot = new UsdPrim?[materials.Length];
        var byName = new Dictionary<string, UsdPrim>();
        var scope = UsdPrim.Def("Scope", "Materials");
        for (var slot = 0; slot < materials.Length; slot++)
        {
            var name = materials[slot].SlotName;
            if (byName.TryGetValue(name, out var existing))
            {
                bySlot[slot] = existing;
                continue;
            }

            var materialPrim = UsdPrim.Def("Material", name);
            if (materialPaths?.TryGetValue(name, out var path) == true)
            {
                materialPrim.SetReference(new UsdReferenceList([new UsdReference(path)]));
            }
            scope.Add(materialPrim);
            byName[name] = materialPrim;
            bySlot[slot] = materialPrim;
        }
        return scope;
    }

    private void AddBlendShapes(UsdPrim meshPrim, FPackageIndex[] morphTargets, uint sourceLodIndex)
    {
        var blendShapeNames = new List<UsdValue>();
        var blendShapeTargetPrims = new List<UsdPrim>();
        var blendShapesScope = UsdPrim.Def("Scope", "BlendShapes");

        foreach (var ptr in morphTargets)
        {
            var morph = ptr.Load<UMorphTarget>();
            if (morph?.MorphLODModels is null || sourceLodIndex >= morph.MorphLODModels.Length) continue;

            var morphLod = morph.MorphLODModels[sourceLodIndex];
            if (morphLod.Vertices is not { Length: > 0 } vertices) continue;

            var blendShape = UsdPrim.Def("BlendShape", morph.Name);

            var offsets = new UsdValue[vertices.Length];
            var normalOffsets = new UsdValue[vertices.Length];
            var pointIndices = new UsdValue[vertices.Length];

            for (var j = 0; j < vertices.Length; j++)
            {
                var pos = vertices[j].PositionDelta;
                offsets[j] = UsdValue.Tuple(pos.X, -pos.Y, pos.Z); // MIRROR_MESH

                var tan = vertices[j].TangentZDelta;
                normalOffsets[j] = UsdValue.Tuple(tan.X, -tan.Y, tan.Z); // MIRROR_MESH

                pointIndices[j] = UsdValue.Int((int) vertices[j].SourceIdx);
            }

            blendShape.Add(new UsdAttribute("point3f[]", "offsets", UsdValue.Array(offsets)));
            blendShape.Add(new UsdAttribute("int[]", "pointIndices", UsdValue.Array(pointIndices)));
            blendShape.Add(new UsdAttribute("vector3f[]", "normalOffsets", UsdValue.Array(normalOffsets)));

            blendShapesScope.Add(blendShape);
            blendShapeNames.Add(UsdValue.Token(morph.Name));
            blendShapeTargetPrims.Add(blendShape);
        }

        if (blendShapeNames.Count == 0) return;

        meshPrim.Add(blendShapesScope);
        meshPrim.Add(new UsdAttribute("token[]", "skel:blendShapes", UsdValue.Array(blendShapeNames)));
        meshPrim.Add(new UsdRelationship("skel:blendShapeTargets", blendShapeTargetPrims.ToArray()));
    }

    private UsdPrim CreateLod(MeshLodDto<MeshVertex> meshLod, string? suffix = null, UsdPrim?[]? materialsBySlot = null) => CreateLod<MeshVertex>(meshLod, suffix, materialsBySlot);
    private UsdPrim CreateLod(MeshLodDto<SkinnedMeshVertex> meshLod, string? suffix = null, UsdPrim?[]? materialsBySlot = null)
    {
        var lodPrim = CreateLod<SkinnedMeshVertex>(meshLod, suffix, materialsBySlot);
        lodPrim.AddMetadata("prepend apiSchemas", UsdValue.Array(UsdValue.Token("SkelBindingAPI")));

        var elementSize = meshLod.Vertices.Max(v => v.Influences.Length);
        var indices = new UsdValue[meshLod.Vertices.Length * elementSize];
        var weights = new UsdValue[indices.Length];
        for (var i = 0; i < meshLod.Vertices.Length; i++)
        {
            var influence = meshLod.Vertices[i].Influences;
            for (var j = 0; j < elementSize; j++)
            {
                var bone = 0;
                var weight = 0f;
                if (j < influence.Length)
                {
                    bone = influence[j].Bone;
                    weight = influence[j].Weight;
                }

                indices[i * elementSize + j] = UsdValue.Int(bone);
                weights[i * elementSize + j] = UsdValue.Float(weight);
            }
        }

        var metadata = new UsdMetadata("elementSize", elementSize);
        lodPrim.AddPrimvar("int[]", "primvars:skel:jointIndices", UsdValue.Array(indices), "vertex", metadata);
        lodPrim.AddPrimvar("float[]", "primvars:skel:jointWeights", UsdValue.Array(weights), "vertex", metadata);

        return lodPrim;
    }
    private UsdPrim CreateLod<TVertex>(MeshLodDto<TVertex> meshLod, string? suffix = null, UsdPrim?[]? materialsBySlot = null) where TVertex : struct, IMeshVertex
    {
        var lodPrim = UsdPrim.Def("Mesh", $"{meshLod.Owner.Name}{suffix}");
        lodPrim.Add(UsdAttribute.Uniform("token", "subdivisionScheme", "none"));
        lodPrim.Add(UsdAttribute.Uniform("bool", "doubleSided", meshLod.IsTwoSided));

        var bounds = meshLod.Owner.Bounds;
        lodPrim.Add(new UsdAttribute("float3[]", "extent", UsdValue.Array(
            UsdValue.Tuple(bounds.Min.X, bounds.Min.Y, bounds.Min.Z),
            UsdValue.Tuple(bounds.Max.X, bounds.Max.Y, bounds.Max.Z))));

        var points = new UsdValue[meshLod.Vertices.Length];
        var normals = new UsdValue[points.Length];
        var tangents = new UsdValue[points.Length];
        var uv = new UsdValue[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var position = meshLod.Vertices[i].Position;
            points[i] = UsdValue.Tuple(position.X, -position.Y, position.Z); // MIRROR_MESH

            var normal = (FVector) meshLod.Vertices[i].Normal;
            normal /= MathF.Sqrt(normal | normal);
            normals[i] = UsdValue.Tuple(normal.X, -normal.Y, normal.Z); // MIRROR_MESH

            var tangent = (FVector) meshLod.Vertices[i].Tangent;
            tangents[i] = UsdValue.Tuple(tangent.X, -tangent.Y, tangent.Z); // MIRROR_MESH

            uv[i] = UsdValue.Tuple(meshLod.Vertices[i].Uv.U, -meshLod.Vertices[i].Uv.V); // MIRROR_MESH
        }

        var indices = new UsdValue[meshLod.Indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] = UsdValue.Int((int) meshLod.Indices[i]);
        }

        lodPrim.Add(new UsdAttribute("point3f[]", "points", UsdValue.Array(points)));
        lodPrim.Add(new UsdAttribute("int[]", "faceVertexCounts", UsdValue.Array(Enumerable.Repeat(3, indices.Length / 3))));
        lodPrim.Add(new UsdAttribute("int[]", "faceVertexIndices", UsdValue.Array(indices)));

        lodPrim.AddPrimvar("normal3f[]", "normals", UsdValue.Array(normals), "vertex");
        lodPrim.AddPrimvar("float3[]", "primvars:tangents", UsdValue.Array(tangents), "vertex");
        lodPrim.AddPrimvar("texCoord2f[]", "primvars:st", UsdValue.Array(uv), "vertex");

        for (var i = 0; i < meshLod.ExtraUvs.Length; i++)
        {
            var extraUv = new UsdValue[meshLod.ExtraUvs[i].Length];
            for (var j = 0; j < extraUv.Length; j++)
            {
                extraUv[j] = UsdValue.Tuple(meshLod.ExtraUvs[i][j].U, meshLod.ExtraUvs[i][j].V);
            }
            lodPrim.AddPrimvar("texCoord2f[]", $"primvars:st{i + 1}", UsdValue.Array(extraUv), "vertex");
        }

        if (meshLod.VertexColors is { Length: > 0 } && meshLod.VertexColors[0].Colors is { Length: > 0 } vertexColors)
        {
            var colors = new UsdValue[vertexColors.Length];
            var opacities = new UsdValue[colors.Length];
            for (var i = 0; i < colors.Length; i++)
            {
                var color = vertexColors[i];
                colors[i] = UsdValue.Tuple(color.R / 255f, color.G / 255f, color.B / 255f);
                opacities[i] = UsdValue.Float(color.A / 255f);
            }

            lodPrim.AddPrimvar("color3f[]", "primvars:displayColor", UsdValue.Array(colors), "vertex");
            lodPrim.AddPrimvar("float[]", "primvars:displayOpacity", UsdValue.Array(opacities), "vertex");
        }

        if (meshLod.Sections.Length > 0)
        {
            // The family type lives on the *parent* imageable prim as
            // `subsetFamily:<familyName>:familyType`, not on the subsets — putting it on the
            // GeomSubset looks right in the text but leaves the family `unrestricted`, which
            // usdchecker rejects for materialBind. Mesh sections are disjoint face ranges, so
            // `nonOverlapping` is the strongest claim true by construction; `partition` would
            // also assert every face is covered, which sections do not guarantee.
            lodPrim.Add(UsdAttribute.Uniform("token", "subsetFamily:materialBind:familyType", "nonOverlapping"));
        }

        for (var i = 0; i < meshLod.Sections.Length; i++)
        {
            var subset = UsdPrim.Def("GeomSubset", $"Section_{i}");
            subset.Add(UsdAttribute.Uniform("token", "elementType", "face"));
            subset.Add(UsdAttribute.Uniform("token", "familyName", "materialBind"));

            var section = meshLod.Sections[i];
            subset.Add(new UsdAttribute("int[]", "indices", UsdValue.Array(Enumerable.Range(section.FirstIndex / 3, section.NumFaces))));
            subset.Add(UsdAttribute.CustomUniform("int", "unrealMaterialIndex", section.MaterialIndex));
            subset.Add(UsdAttribute.CustomUniform("bool", "unrealCastShadow", section.CastShadow));

            // 按槽位查，不是按去重后的位置查——见 CreateMaterials 的注释。
            if (materialsBySlot is not null && section.MaterialIndex >= 0 && section.MaterialIndex < materialsBySlot.Length
                && materialsBySlot[section.MaterialIndex] is { } boundMaterial)
            {
                subset.AddMetadata("prepend apiSchemas", UsdValue.Array(UsdValue.Token("MaterialBindingAPI")));
                subset.Add(new UsdRelationship("material:binding", boundMaterial));
            }
            lodPrim.Add(subset);
        }

        return lodPrim;
    }
}
