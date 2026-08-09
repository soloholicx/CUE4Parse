using System;
using System.Linq;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Writers.ActorX.Structs.Animations;
using CUE4Parse_Conversion.Writers.USD;
using CUE4Parse.UE4.Objects.Core.Math;

namespace CUE4Parse_Conversion.Formats.Animations;

public class UsdAnimFormat : IAnimExportFormat
{
    public string DisplayName => "USD Animation (.usda)";

    /// <summary>Relative tolerance for treating a computed rate as a whole number of frames
    /// per second. Wide enough to swallow float32 quantisation, far too narrow to touch a rate
    /// that genuinely is not an integer — the games measured here carry rates like 25.0594 and
    /// 265.2632, which are three orders of magnitude away from this.</summary>
    private const float RateEpsilon = 1e-5f;

    /// <summary>
    /// Rounds a frame rate recovered from <c>NumFrames / AnimEndTime</c> back to the whole
    /// number it was authored as, when it is within <see cref="RateEpsilon"/> of one.
    /// </summary>
    /// <remarks>
    /// <c>AnimEndTime</c> is a float32, so a 30 fps animation comes back as 29.999998092651367
    /// and a 60 fps one as 59.999996. That noise is not merely cosmetic: for an animation whose
    /// whole span is a single frame, the resulting duration lands a hair *below* one frame, and
    /// UE 5.7 floors it to zero — then rejects the asset with
    /// <c>Invalid play length value provided: 0 frames</c> and aborts the import of the entire
    /// stage. Measured A/B on ThunderTierOne's <c>Anim_Humvee_Lights_On</c>: identical file,
    /// only <c>timeCodesPerSecond</c> changed from 29.999998092651367 to 30, and the import
    /// goes from failing to producing the AnimSequence.
    /// <para>
    /// 66 animations in Zombie Raid and 248 in Thunder Tier One carry this noise; 64 and 109 of
    /// them respectively span a single frame, which is where it turns fatal.
    /// </para>
    /// </remarks>
    private static float SnapRate(float rate)
    {
        if (!float.IsFinite(rate) || rate <= 0f) return 30f;

        var whole = MathF.Round(rate);
        return whole > 0f && MathF.Abs(rate - whole) <= whole * RateEpsilon ? whole : rate;
    }

    /// <summary>An animation sampled onto a timeline, with the skeleton it was sampled against.</summary>
    /// <param name="SkelRoot">Skeleton-only root, as a standalone animation export needs.</param>
    /// <param name="Animation">The <c>SkelAnimation</c> prim; not yet attached to anything.</param>
    /// <param name="Fps">Rate the samples sit on.</param>
    /// <param name="TotalFrames">Number of samples written.</param>
    internal readonly record struct SampledAnimation(UsdPrim SkelRoot, UsdPrim Animation, float Fps, int TotalFrames);

    public IReadOnlyList<ExportFile> Build(string objectName, ExportOptions options, CAnimSet animSet)
    {
        var sampled = Sample(objectName, animSet);
        var root = sampled.SkelRoot;

        root.Add(sampled.Animation);

        // SkelBindingAPI + skel:animationSource must be on the SkelRoot for Blender to pick it up
        root.AddMetadata("prepend apiSchemas", UsdValue.Array(UsdValue.Token("SkelBindingAPI")));
        root.Add(new UsdRelationship("skel:animationSource", sampled.Animation));

        var stage = new UsdStage(root);
        stage.AddMetadata("timeCodesPerSecond", (double) sampled.Fps);
        stage.AddMetadata("startTimeCode", 0.0);
        stage.AddMetadata("endTimeCode", (double) (sampled.TotalFrames - 1));
        return [new ExportFile("usda", stage.SerializeToBinary())];
    }

    /// <summary>Rate an animation would be sampled at if nothing overrides it.</summary>
    internal static float NativeRate(CAnimSet animSet) => SnapRate(animSet.Sequences.Count > 0
        ? animSet.Sequences[0].NumFrames / animSet.Sequences[0].AnimEndTime
        : 30f);

    /// <summary>
    /// Samples <paramref name="animSet"/> onto a timeline.
    /// </summary>
    /// <param name="rateOverride">
    /// Sample at this rate instead of the animation's own. A stage carries a single
    /// <c>timeCodesPerSecond</c>, so several animations sharing one layer have to sit on one
    /// rate; sampling them there directly is exact, whereas rewriting already-sampled time codes
    /// afterwards quantises every clip a second time.
    /// </param>
    internal static SampledAnimation Sample(string objectName, CAnimSet animSet, float? rateOverride = null)
    {
        var dto = new SkeletonDto(animSet.Skeleton);
        var root = dto.ToSkelRoot();

        foreach (var sequence in animSet.Sequences)
            sequence.RetargetTracks(animSet.Skeleton);

        var numBones = dto.Bones.Length;

        var fps = rateOverride ?? NativeRate(animSet);

        // Never fewer than one sampled frame: TotalAnimTime can round down to zero, and an
        // animation with no samples at all serialises as endTimeCode = -1.
        var sampledFrames = Math.Max((int) MathF.Ceiling(animSet.TotalAnimTime * fps), 1);

        // A single-key animation — a pose asset, a light-switch state — yields
        // startTimeCode == endTimeCode == 0, i.e. a stage whose timeline has zero length.
        // UE 5.7 refuses those outright with "Invalid play length value provided: 0 frames",
        // and the failure is not confined to that one animation: it aborts the import of the
        // **whole stage**, so a single pose asset takes 1,111 unrelated animations down with it
        // when they are assembled into one file (measured on ThunderTierOne's SK_Basic rig).
        // Holding the pose for one more frame says exactly what a pose asset means and leaves
        // the timeline non-degenerate.
        var totalFrames = Math.Max(sampledFrames, 2);

        var tSamples = new UsdValue[totalFrames][];
        var rSamples = new UsdValue[totalFrames][];
        var sSamples = new UsdValue[totalFrames][];

        for (var globalFrame = 0; globalFrame < sampledFrames; globalFrame++)
        {
            var time = globalFrame / fps; // global time in seconds

            tSamples[globalFrame] = new UsdValue[numBones];
            rSamples[globalFrame] = new UsdValue[numBones];
            sSamples[globalFrame] = new UsdValue[numBones];

            for (var b = 0; b < numBones; b++)
            {
                // default to rest pose
                var bone = dto.Bones[b];
                var quat = bone.Transform.Rotation;
                var pos  = bone.Transform.Translation;
                var scale = bone.Transform.Scale3D;

                foreach (var sequence in animSet.Sequences)
                {
                    if (time < sequence.StartPos ||
                        time >= sequence.StartPos + sequence.AnimEndTime ||
                        sequence.OriginalSequence.FindTrackForBoneIndex(b) < 0) continue;

                    // fps is derived from NumFrames / AnimEndTime and totalFrames multiplies it
                    // back out, so the round trip through float can yield one frame more than
                    // the sequence actually has keys for. Sampling that phantom frame reads past
                    // the end of the key arrays; clamp to the last real frame instead.
                    var localFrame = MathF.Min((time - sequence.StartPos) * (sequence.NumFrames / sequence.AnimEndTime),
                                               sequence.NumFrames - 1);
                    sequence.Tracks[b].GetBoneTransform(localFrame, sequence.NumFrames, ref quat, ref pos, ref scale);
                    break;
                }

                if (bone.ParentIndex < 0)
                {
                    scale = FVector.OneVector; // root bone should not be scaled
                }

                // MIRROR_MESH
                tSamples[globalFrame][b] = UsdValue.Tuple(pos.X, -pos.Y, pos.Z);
                rSamples[globalFrame][b] = UsdValue.Tuple(quat.W, -quat.X, quat.Y, -quat.Z);
                sSamples[globalFrame][b] = UsdValue.Tuple(scale.X, scale.Y, scale.Z);
            }
        }

        // Hold the last sampled pose across the padding frames. Re-running the sampling loop
        // past AnimEndTime would not do this: the loop falls through to the *rest* pose once
        // the time is outside every sequence, so the padded frame would snap the skeleton back
        // to bind pose and turn a one-pose asset into a one-frame twitch.
        for (var padded = sampledFrames; padded < totalFrames; padded++)
        {
            tSamples[padded] = tSamples[sampledFrames - 1];
            rSamples[padded] = rSamples[sampledFrames - 1];
            sSamples[padded] = sSamples[sampledFrames - 1];
        }

        // Grab joints array from the Skeleton prim so SkelAnimation can reference them
        var joints = root.Children[0].Properties
            .OfType<UsdAttribute>()
            .First(a => a.Name == "joints").Value;

        var animPrim = UsdPrim.Def("SkelAnimation", objectName);
        animPrim.Add(UsdAttribute.Uniform("token[]", "joints", joints));
        animPrim.Add(UsdAttribute.TimeSampled("float3[]", "translations", tSamples));
        animPrim.Add(UsdAttribute.TimeSampled("quatf[]",  "rotations",    rSamples));
        animPrim.Add(UsdAttribute.TimeSampled("half3[]",  "scales",       sSamples));

        return new SampledAnimation(root, animPrim, fps, totalFrames);
    }
}
