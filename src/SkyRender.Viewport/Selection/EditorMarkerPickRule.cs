namespace SkyRender.Viewport.Selection;

/// <summary>
/// The pick rule for a model's effect-shader shapes and its editor marker. Creation Kit
/// models that carry an <c>EditorMarker</c> BSTriShape (the editor's pick handle for the
/// reference) also tend to carry BSEffectShaderProperty shapes — mist, fog, glow — that can
/// span very large areas and would otherwise swallow every click and rubber band around
/// them. The rule: effect-shader shapes are never pickable (they keep rendering; the
/// reference is selected through its editor marker, its solid shapes, or — for a reference
/// that draws nothing but effect shaders — the bounds box the installer draws around it).
/// </summary>
public static class EditorMarkerPickRule
{
    /// <summary>The shape-name prefix the Creation Kit uses for its pick-handle shapes.</summary>
    public const string MarkerPrefix = "EditorMarker";

    /// <summary>Whether this shape is an editor marker (the pick handle).</summary>
    public static bool IsEditorMarkerShape(string shapeName) =>
        shapeName.StartsWith(MarkerPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a shape of a model may be picked: anything but an effect-shader
    /// shape (mist, fog, glow — cell-spanning visuals that swallow every click around
    /// them) — unless the model has no editor marker at all (then its effect shapes are
    /// all it draws and they must stay pickable), or the shape is the editor marker
    /// itself (the pick handle, which carries an effect shader of its own).</summary>
    public static bool IsPickable(string shapeName, bool hasEffectShader, bool treeHasEditorMarker) =>
        !hasEffectShader || !treeHasEditorMarker || IsEditorMarkerShape(shapeName);
}
