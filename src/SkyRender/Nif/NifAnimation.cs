using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NiflySharp;
using NiflySharp.Blocks;
using NiflySharp.Enums;
using NiflySharp.Structs;
using OpenTK.Mathematics;
using NVector3 = System.Numerics.Vector3;
using NQuaternion = System.Numerics.Quaternion;

namespace SkyRender;

/// <summary>One node's transform at a point in time: the translation, the rotation and the
/// uniform scale a NIF animation track drives. The same shape the NIF's
/// <c>NiQuatTransform</c> carries.</summary>
public readonly record struct NifNodePose(NVector3 Translation, NQuaternion Rotation, float Scale)
{
    public static NifNodePose Identity => new(NVector3.Zero, NQuaternion.Identity, 1f);
}

/// <summary>One rotation keyframe.</summary>
public sealed record NifQuatKey(float Time, NQuaternion Value);

/// <summary>One translation keyframe.</summary>
public sealed record NifVector3Key(float Time, NVector3 Value);

/// <summary>One scale keyframe.</summary>
public sealed record NifFloatKey(float Time, float Value);

/// <summary>One node's animation tracks: the rotation, translation and scale keyframe lists
/// (any may be empty — the clip drives only what it carries).</summary>
public sealed record NifAnimationTrack(
    string NodeName,
    IReadOnlyList<NifQuatKey> Rotation,
    IReadOnlyList<NifVector3Key> Translation,
    IReadOnlyList<NifFloatKey> Scale);

/// <summary>One NIF animation clip (<c>NiControllerSequence</c>): its name, duration in
/// seconds, and one track per node it animates.</summary>
public sealed record NifAnimationClip(string Name, float Duration, IReadOnlyList<NifAnimationTrack> Tracks);

/// <summary>Reads a NIF's animation clips (<c>NiControllerSequence</c> blocks) and plays them
/// back as per-node transforms.
///
/// <para>What is read: transform tracks only — a controlled block whose property type is set
/// (a float or color controller) is skipped, as are B-spline interpolators (the game's
/// behavior-driven animations use them; prop animations are linear-key transforms). Rotation
/// keys sample as slerp, translation and scale as lerp; quadratic and TBC key types sample
/// linearly (a close approximation for the prop animations this plays). XYZ-euler rotation
/// composes Z·Y·X. A channel a clip does not drive holds the node's static pose (the engine
/// seeds the evaluated transform from the node's current local transform), so a track that
/// animates only rotation carries the node's own translation as a constant key.</para></summary>
public static class NifAnimation
{
    /// <summary>Loads a NIF from disk (or through the game's archives) and extracts its
    /// clips. Null when the file cannot be read.</summary>
    public static List<NifAnimationClip>? ExtractFromFile(string path, GameAssetResolver? resolver) =>
        NifFileLoader.TryLoad(path, resolver) is { } loaded ? Extract(loaded) : null;

    /// <summary>Every clip the NIF carries, in block order. Empty when the file has no
    /// animation.</summary>
    public static List<NifAnimationClip> Extract(LoadedNif loaded)
    {
        var nif = loaded.File;
        var clips = new List<NifAnimationClip>();
        foreach (var block in nif.Blocks)
        {
            if (block is not NiControllerSequence sequence) continue;
            var tracks = new List<NifAnimationTrack>();
            foreach (var controlled in sequence.ControlledBlocks)
            {
                // A property animation (a shader's float or color) is not a node transform.
                if (!string.IsNullOrEmpty(controlled.PropertyType?.String)) continue;
                var nodeName = controlled.NodeName?.String is { Length: > 0 } node ? node
                    : controlled.TargetName?.ToString() is { Length: > 0 } target ? target : null;
                if (nodeName is null) continue;
                if (NifAccess.Block<NiTransformInterpolator>(nif, controlled.Interpolator) is not { } interpolator)
                    continue;   // a B-spline or blend interpolator: not played this phase
                if (Track(nif, interpolator, StaticPose(nif, nodeName)) is { } track)
                    tracks.Add(new NifAnimationTrack(nodeName, track.Rotation, track.Translation, track.Scale));
            }
            if (tracks.Count == 0) continue;
            var duration = MathF.Max(sequence.StopTime - sequence.StartTime, sequence.StopTime);
            clips.Add(new NifAnimationClip(sequence.Name?.String ?? "", duration > 0f ? duration : 1f, tracks));
        }
        return clips;
    }

    /// <summary>The node's static local pose — what its channels hold when the clip does
    /// not drive them. The engine seeds the evaluated transform from the node's current
    /// local transform (nifskope's <c>TransformInterpolator::updateTransform</c> interpolates
    /// into <c>target-&gt;local</c>), so a channel without keys keeps the node's own pose;
    /// defaulting it to zero/identity displaces the shape and shifts its pivot. Identity
    /// when the NIF has no node of that name.</summary>
    private static NifNodePose StaticPose(NifFile nif, string nodeName)
    {
        foreach (var block in nif.Blocks)
        {
            if (block is not NiNode node || NifAccess.Name(node) != nodeName) continue;
            return new NifNodePose(
                new System.Numerics.Vector3(node.Translation.X, node.Translation.Y, node.Translation.Z),
                QuaternionOf(node.Rotation),
                node.Scale);
        }
        return NifNodePose.Identity;
    }

    private static (IReadOnlyList<NifQuatKey> Rotation, IReadOnlyList<NifVector3Key> Translation,
        IReadOnlyList<NifFloatKey> Scale) Track(NifFile nif, NiTransformInterpolator interpolator,
        NifNodePose fallback)
    {
        if (NifAccess.Block<NiKeyframeData>(nif, interpolator.Data) is not { } data)
        {
            // No keyframe data: the interpolator's own transform is the whole track (a
            // constant pose the sequence holds the node at); components left at their
            // default hold the node's static pose instead.
            var constant = interpolator.Transform;
            return (
                [new NifQuatKey(0f, constant.Rotation == NQuaternion.Identity ? fallback.Rotation : constant.Rotation)],
                [new NifVector3Key(0f, constant.Translation == NVector3.Zero ? fallback.Translation : constant.Translation)],
                [new NifFloatKey(0f, constant.Scale == 1f ? fallback.Scale : constant.Scale)]);
        }

        var rotation = new List<NifQuatKey>();
        if (data.RotationType == KeyType.XYZ_ROTATION_KEY && data.XYZRotations is { Length: 3 } xyz)
        {
            // Euler X, Y and Z tracks composed Z·Y·X (the NIF's XYZ rotation order).
            var (xs, ys, zs) = (Times(xyz[0]), Times(xyz[1]), Times(xyz[2]));
            foreach (var t in xs.Union(ys).Union(zs).OrderBy(t => t).Distinct())
                rotation.Add(new NifQuatKey(t, Euler(At(xyz[0], t), At(xyz[1], t), At(xyz[2], t))));
        }
        else
        {
            foreach (var key in data.QuaternionKeys)
                rotation.Add(new NifQuatKey(key.Time, key.Value));
        }
        if (rotation.Count == 0) rotation.Add(new NifQuatKey(0f, fallback.Rotation));

        var translation = data.Translations.Keys.Select(k => new NifVector3Key(k.Time, k.Value)).ToList();
        if (translation.Count == 0) translation.Add(new NifVector3Key(0f, fallback.Translation));
        var scale = data.Scales.Keys.Select(k => new NifFloatKey(k.Time, k.Value)).ToList();
        if (scale.Count == 0) scale.Add(new NifFloatKey(0f, fallback.Scale));
        return (rotation, translation, scale);
    }

    private static IEnumerable<float> Times<T>(KeyGroup<T> group) where T : struct =>
        group.Keys.Select(k => k.Time);

    private static float At(KeyGroup<float> group, float time)
    {
        var keys = group.Keys;
        if (keys.Count == 0) return 0f;
        if (time <= keys[0].Time) return keys[0].Value;
        for (int i = 1; i < keys.Count; i++)
        {
            if (time > keys[i].Time) continue;
            var a = keys[i - 1];
            var b = keys[i];
            var span = b.Time - a.Time;
            var t = span > 1e-6f ? (time - a.Time) / span : 0f;
            return a.Value + (b.Value - a.Value) * t;
        }
        return keys[^1].Value;
    }

    private static NQuaternion Euler(float x, float y, float z) =>
        NQuaternion.CreateFromAxisAngle(NVector3.UnitZ, z)
        * NQuaternion.CreateFromAxisAngle(NVector3.UnitY, y)
        * NQuaternion.CreateFromAxisAngle(NVector3.UnitX, x);

    /// <summary>A node pose as a row-vector matrix (the convention every OpenTK matrix in
    /// SkyRender composes in): scale, then rotation, then translation applied to the point.</summary>
    public static Matrix4 PoseMatrix(NifNodePose pose)
    {
        var q = pose.Rotation;
        var rotation = Matrix4.CreateFromQuaternion(new OpenTK.Mathematics.Quaternion(q.X, q.Y, q.Z, q.W));
        var t = pose.Translation;
        return Matrix4.CreateScale(pose.Scale) * rotation * Matrix4.CreateTranslation(t.X, t.Y, t.Z);
    }

    /// <summary>The rotation quaternion of a NIF node's rotation matrix (nifly stores the
    /// matrix column-major; the quaternion is the standard conversion of the column-vector
    /// matrix it reads back as).</summary>
    public static NQuaternion QuaternionOf(Matrix33 m)
    {
        // Column-vector matrix rows, per NifAccess.Xform.From's reading of nifly's storage.
        float r00 = m.M11, r01 = m.M21, r02 = m.M31;
        float r10 = m.M12, r11 = m.M22, r12 = m.M32;
        float r20 = m.M13, r21 = m.M23, r22 = m.M33;
        var trace = r00 + r11 + r22;
        if (trace > 0f)
        {
            var s = MathF.Sqrt(trace + 1f) * 2f;
            return new NQuaternion((r21 - r12) / s, (r02 - r20) / s, (r10 - r01) / s, 0.25f * s);
        }
        if (r00 > r11 && r00 > r22)
        {
            var s = MathF.Sqrt(1f + r00 - r11 - r22) * 2f;
            return new NQuaternion(0.25f * s, (r01 + r10) / s, (r02 + r20) / s, (r21 - r12) / s);
        }
        if (r11 > r22)
        {
            var s = MathF.Sqrt(1f + r11 - r00 - r22) * 2f;
            return new NQuaternion((r01 + r10) / s, 0.25f * s, (r12 + r21) / s, (r02 - r20) / s);
        }
        var s2 = MathF.Sqrt(1f + r22 - r00 - r11) * 2f;
        return new NQuaternion((r02 + r20) / s2, (r12 + r21) / s2, 0.25f * s2, (r10 - r01) / s2);
    }

    /// <summary>The animation delta for one shape's node chain: the matrix that moves the
    /// shape's vertices from their static position to the animated one, in the NIF's Z-up
    /// root space (the chain poses are raw NIF transforms; the mesh's vertices bake through
    /// this space and then into the renderer's Y-up mesh space — re-express the delta with
    /// <see cref="NodeAnimation.ToMeshSpaceDelta"/> before composing it onto the mesh
    /// transform).
    ///
    /// <para><paramref name="chain"/> is the shape's ancestor chain, root first, each node's
    /// static pose from the file. <paramref name="animated"/> carries the clip's evaluated
    /// poses. The walk collects the contiguous animated run (static nodes below it are
    /// skipped — they ride along; a static node above it ends the run), composes the run's
    /// relative deltas and conjugates by the static ancestors above it. The result composes
    /// in front of the mesh's model transform:
    /// <c>mesh.ModelTransform = delta * base</c>.</para></summary>
    public static Matrix4 ChainDelta(IReadOnlyList<(string Name, NifNodePose Pose)> chain,
        IReadOnlyDictionary<string, NifNodePose> animated)
    {
        // The relative delta of the animated run, nested from the deepest node up: each
        // animated node conjugates the delta of everything below it (its own frame in, its
        // animated frame out).
        Matrix4 relative = Matrix4.Identity;
        var shallowest = -1;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var (name, pose) = chain[i];
            if (!animated.TryGetValue(name, out var animatedPose))
            {
                if (shallowest >= 0) break;   // a static node above the animated run ends it
                continue;                     // a static node below it just rides along
            }
            var from = PoseMatrix(pose);
            var to = PoseMatrix(animatedPose);
            if (MathF.Abs(from.Determinant) < 1e-9f) return Matrix4.Identity;
            relative = Matrix4.Invert(from) * relative * to;
            shallowest = i;
        }
        if (shallowest < 0) return Matrix4.Identity;

        // The static ancestors above the run (root down to just above it), which the
        // relative delta is expressed against: the conjugation that turns it into a
        // root-space delta.
        Matrix4 outer = Matrix4.Identity;
        for (int i = 0; i < shallowest; i++)
            outer = PoseMatrix(chain[i].Pose) * outer;
        if (MathF.Abs(outer.Determinant) < 1e-9f) return Matrix4.Identity;
        return Matrix4.Invert(outer) * relative * outer;
    }
}

/// <summary>Plays one <see cref="NifAnimationClip"/>: advances a clock, samples every track
/// at the current time. Pure evaluation — applying the poses to a scene is the caller's
/// (the viewport's node animation, the character tier's bone player).</summary>
public sealed class NifAnimationPlayer
{
    private readonly NifAnimationClip _clip;
    private readonly bool _loop;
    private float _time;
    private bool _finished;

    public NifAnimationPlayer(NifAnimationClip clip, bool loop = true)
    {
        _clip = clip ?? throw new ArgumentNullException(nameof(clip));
        _loop = loop;
    }

    public NifAnimationClip Clip => _clip;
    public bool Loop => _loop;
    public float Time => _time;
    public bool Finished => _finished;
    public float Duration => _clip.Duration;

    /// <summary>Advances the clock. A looping clip wraps; a clamped one stops at the end
    /// (<see cref="Finished"/>) and keeps sampling its last frame.</summary>
    public void Advance(float dt)
    {
        if (_finished) return;
        _time += dt;
        if (_time < _clip.Duration) return;
        if (_loop) { _time %= _clip.Duration; return; }
        _time = _clip.Duration;
        _finished = true;
    }

    public void Restart()
    {
        _time = 0f;
        _finished = false;
    }

    /// <summary>Every track's pose at the current time, keyed by node name.</summary>
    public Dictionary<string, NifNodePose> Evaluate()
    {
        var poses = new Dictionary<string, NifNodePose>(_clip.Tracks.Count);
        foreach (var track in _clip.Tracks)
            poses[track.NodeName] = Sample(track, _time);
        return poses;
    }

    /// <summary>One track's pose at <paramref name="time"/>: slerp between the surrounding
    /// rotation keys, lerp between the surrounding translation and scale keys; before the
    /// first or after the last key the end value holds.</summary>
    public static NifNodePose Sample(NifAnimationTrack track, float time)
    {
        var rotation = track.Rotation.Count == 0 ? NQuaternion.Identity : SampleRotation(track.Rotation, time);
        var translation = track.Translation.Count == 0 ? NVector3.Zero : SampleTranslation(track.Translation, time);
        var scale = track.Scale.Count == 0 ? 1f : SampleScale(track.Scale, time);
        return new NifNodePose(translation, rotation, scale);
    }

    private static NQuaternion SampleRotation(IReadOnlyList<NifQuatKey> keys, float time)
    {
        if (time <= keys[0].Time || keys.Count == 1) return keys[0].Value;
        for (int i = 1; i < keys.Count; i++)
        {
            if (time > keys[i].Time) continue;
            var a = keys[i - 1];
            var b = keys[i];
            var span = b.Time - a.Time;
            var t = span > 1e-6f ? (time - a.Time) / span : 0f;
            return NQuaternion.Slerp(a.Value, b.Value, t);
        }
        return keys[^1].Value;
    }

    private static NVector3 SampleTranslation(IReadOnlyList<NifVector3Key> keys, float time)
    {
        if (time <= keys[0].Time || keys.Count == 1) return keys[0].Value;
        for (int i = 1; i < keys.Count; i++)
        {
            if (time > keys[i].Time) continue;
            var a = keys[i - 1];
            var b = keys[i];
            var span = b.Time - a.Time;
            var t = span > 1e-6f ? (time - a.Time) / span : 0f;
            return a.Value + (b.Value - a.Value) * t;
        }
        return keys[^1].Value;
    }

    private static float SampleScale(IReadOnlyList<NifFloatKey> keys, float time)
    {
        if (time <= keys[0].Time || keys.Count == 1) return keys[0].Value;
        for (int i = 1; i < keys.Count; i++)
        {
            if (time > keys[i].Time) continue;
            var a = keys[i - 1];
            var b = keys[i];
            var span = b.Time - a.Time;
            var t = span > 1e-6f ? (time - a.Time) / span : 0f;
            return a.Value + (b.Value - a.Value) * t;
        }
        return keys[^1].Value;
    }
}


