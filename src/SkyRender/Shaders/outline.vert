#version 330 core

// Outline pass: the mesh enlarged around its center (uniform scale), drawn with
// the default back-face culling (only the hull's camera-facing triangles). The
// renderer runs this shader twice into a private depth+stencil framebuffer: first
// on the mesh's own (unscaled) geometry, writing stencil = 1 wherever the mesh's
// surface is visible; then on the enlarged hull with the stencil test set to
// "stencil == 0", so only the rim where the enlarged silhouette extends past the
// real one paints. The hull's interior is rejected by the stencil test, which
// works for every mesh, including alpha-blended ones (roads) that never write
// depth in the main pass and single-sided ones whose only surfaces face the
// camera. Scaling around the center (rather than extruding along normals) keeps
// the rim on broad, flat meshes too, whose normals all point one way and would
// push the hull the wrong way.
//
// Uses only the position attribute (location 0) from the standard 18-float
// interleaved vertex layout.
//
// ASCII-only (see GlShaderProgram class remarks for why).

layout (location = 0) in vec3 aPos;

uniform mat4 u_model;
uniform mat4 u_view;
uniform mat4 u_projection;
// Model-local center to scale around (the mesh's bounding-sphere center) and the
// scale factor (1 + rim width / bounding radius), computed per mesh on the C#
// side so the rim keeps a constant screen width as the camera moves.
uniform vec3 u_center;
uniform float u_scale;

// Section-clip plane, world space, (normal.xyz, -distance). Must be written here
// as well as in basic.vert: while GL_CLIP_DISTANCE0 is enabled, a vertex shader
// that leaves gl_ClipDistance[0] unwritten produces an undefined clip result, so
// the outline would tear against the surface it surrounds.
uniform vec4 u_clipPlane;

void main()
{
    vec3 pos_modelSpace = u_center + (aPos - u_center) * u_scale;
    vec4 pos_worldSpace = u_model * vec4(pos_modelSpace, 1.0);
    gl_Position = u_projection * u_view * pos_worldSpace;
    gl_ClipDistance[0] = dot(pos_worldSpace, u_clipPlane);
}
