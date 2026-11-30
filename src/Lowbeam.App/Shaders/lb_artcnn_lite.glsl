// Lowbeam: ArtCNN-inspired live-action perceptual detail & edge restoration shader for libmpv.
//!HOOK MAIN
//!BIND HOOKED
//!DESC Lowbeam ArtCNN-Lite Live Detail

vec4 hook() {
    vec2 px = 1.0 / HOOKED_size;
    vec4 c = HOOKED_tex(HOOKED_pos);
    vec4 n = HOOKED_tex(HOOKED_pos + vec2(0.0, -px.y));
    vec4 s = HOOKED_tex(HOOKED_pos + vec2(0.0, px.y));
    vec4 e = HOOKED_tex(HOOKED_pos + vec2(px.x, 0.0));
    vec4 w = HOOKED_tex(HOOKED_pos + vec2(-px.x, 0.0));

    vec3 avg = (n.rgb + s.rgb + e.rgb + w.rgb) * 0.25;
    vec3 hi = c.rgb - avg;
    vec3 mn = min(min(n.rgb, s.rgb), min(e.rgb, w.rgb));
    vec3 mx = max(max(n.rgb, s.rgb), max(e.rgb, w.rgb));
    vec3 sharp = clamp(c.rgb + hi * 0.45, mn, mx);
    return vec4(sharp, c.a);
}
