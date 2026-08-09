using System.Collections.Generic;

namespace CUE4Parse_Conversion.Writers.USD;

/// <summary>
/// Assembles a skinned mesh and a set of animations into one stage that Unreal can import.
/// </summary>
/// <remarks>
/// <para>
/// Exporting a mesh to one file and each animation to another is correct UsdSkel and is what
/// Blender expects — import the mesh, then import the clips onto it. Unreal cannot do that.
/// Its USD importer only produces an <c>AnimSequence</c> for a <c>SkelRoot</c> that resolves to
/// a skinned mesh, so an animation-only file imports as an actor in a temporary level and
/// contributes nothing to the content browser, silently and with a success exit code. And
/// because Unreal derives a fresh <c>Skeleton</c> asset per source file, importing the mesh
/// file and the animation file separately yields two unrelated skeletons even when the skeletal
/// data is byte-identical.
/// </para>
/// <para>
/// The shape that works is one stage holding both. Each clip is a typeless prim that pulls in
/// the mesh through an <em>internal</em> reference, so the geometry is stored once no matter how
/// many clips there are, and binds its own <c>SkelAnimation</c> as the animation source:
/// </para>
/// <code>
/// def Xform "Character"
/// {
///     def SkelRoot "Character"       # skeleton + mesh + materials, stored once
///     {
///         ...
///     }
///
///     def "Clip_Idle" (
///         prepend apiSchemas = ["SkelBindingAPI"]
///         prepend references = &lt;/Character/Character&gt;
///     )
///     {
///         def SkelAnimation "Idle" { ... }
///         rel skel:animationSource = &lt;/Character/Clip_Idle/Idle&gt;
///     }
/// }
/// </code>
/// <para>
/// One <c>SkelAnimation</c> per <c>SkelRoot</c> is not a stylistic choice: Unreal binds through
/// <c>skel:animationSource</c>, of which a prim has exactly one, and additional
/// <c>SkelAnimation</c> prims parked under the same root are ignored without a warning
/// (measured: three under one root, one AnimSequence produced).
/// </para>
/// <para>
/// The counterpart for assets that were already exported as separate files is
/// <c>scripts/make-usd-rig.py</c>, which composes the same shape out of external references.
/// </para>
/// </remarks>
public static class UsdSkelRig
{
    /// <summary>
    /// Wraps <paramref name="skelRoot"/> and one clip per entry of <paramref name="animations"/>
    /// into a single root prim.
    /// </summary>
    /// <param name="name">Name of the wrapping prim; becomes the stage's default prim.</param>
    /// <param name="skelRoot">The mesh's <c>SkelRoot</c>, as built for a standalone export.</param>
    /// <param name="animations">
    /// <c>SkelAnimation</c> prims, each already carrying its own joints array and time samples.
    /// </param>
    /// <returns>The wrapping prim, ready to be handed to a <see cref="UsdStage"/>.</returns>
    public static UsdPrim Assemble(string name, UsdPrim skelRoot, IReadOnlyList<UsdPrim> animations)
    {
        var root = UsdPrim.Def("Xform", name);
        root.Add(skelRoot);

        foreach (var animation in animations)
        {
            // Typeless on purpose: the type has to come from the referenced SkelRoot.
            var clip = UsdPrim.Def(string.Empty, $"Clip_{animation.Name}");
            clip.AddMetadata("prepend apiSchemas", UsdValue.Array(UsdValue.Token("SkelBindingAPI")));
            clip.SetReference(new UsdReferenceList([new UsdReference(string.Empty, skelRoot.GetPath())]));

            // Add before wiring the relationship: the prim's path is only well defined once it
            // has a parent, and skel:animationSource is resolved by path.
            root.Add(clip);
            clip.Add(animation);
            clip.Add(new UsdRelationship("skel:animationSource", animation));
        }

        return root;
    }
}
