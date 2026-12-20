namespace SkyRender.Viewport.Selection;

/// <summary>
/// The pick rule for a model's effect-shader shapes and its editor marker. Creation Kit
/// models carry BSEffectShaderProperty shapes — mist, fog, clouds, glow — that can span
/// very large areas and would otherwise swallow every click and rubber band around them.
/// The rule: effect-shader shapes are never pickable (they keep rendering; the reference is
/// selected through its lighting-shader shapes, its EditorMarker pick handle, or — for a
/// reference that draws nothing but effect shaders — the bounds box the installer draws
/// around it).
/// </summary>
public static class EditorMarkerPickRule
{
    /// <summary>The shape-name prefix the Creation Kit uses for its pick-handle shapes.</summary>
    public const string MarkerPrefix = "EditorMarker";

    /// <summary>Whether this shape is an editor marker (the pick handle).</summary>
    public static bool IsEditorMarkerShape(string shapeName) =>
        shapeName.StartsWith(MarkerPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a shape of a model may be picked: never an effect-shader shape
    /// (<c>BSEffectShaderProperty</c>: mist, fog, glow — cell-spanning visuals that would
    /// swallow every click around them) — unless it is the Creation Kit's editor marker
    /// itself (the pick handle, which carries an effect shader of its own and is picked
    /// only while the editor-markers toggle is on) or a marker-flagged reference
    /// (<paramref name="markerReference"/>: XMarker, XMarkerHeading, flow markers — the
    /// whole model is the marker gizmo, its effect-shader visuals included, and it is
    /// picked when the editor-markers toggle is on). Everything else — the model's
    /// lighting-shader shapes and shapes without a shader property — stays pickable. A
    /// regular model that draws only effect shapes has no pickable shape at all and is
    /// selected through the bounds box the installer draws around it instead.</summary>
    public static bool IsPickable(string shapeName, bool hasEffectShader, bool markerReference = false) =>
        markerReference || !hasEffectShader || IsEditorMarkerShape(shapeName);
}
