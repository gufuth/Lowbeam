// Lowbeam: Anime4K-inspired line-art thinning and crispness restoration shader for libmpv.
//!HOOK MAIN
//!BIND HOOKED
//!DESC Lowbeam Anime4K-Lite Line Restore

float luma(vec3 rgb) {
    return dot(rgb, vec3(0.2126, 0.7152, 0.0722));
}

vec4 hook() {
    vec2 px = 1.0 / HOOKED_size;
    vec4 c = HOOKED_tex(HOOKED_pos);
    float lc = luma(c.rgb);
    float ln = luma(HOOKED_tex(HOOKED_pos + vec2(0.0, -px.y)).rgb);
    float ls = luma(HOOKED_tex(HOOKED_pos + vec2(0.0, px.y)).rgb);
    float le = luma(HOOKED_tex(HOOKED_pos + vec2(px.x, 0.0)).rgb);
    float lw = luma(HOOKED_tex(HOOKED_pos + vec2(-px.x, 0.0)).rgb);

    float grad = abs(ln - ls) + abs(le - lw);
    float darkLine = clamp((min(min(ln, ls), min(le, lw)) - lc) * 2.5, -0.15, 0.15);
    vec3 outRgb = clamp(c.rgb - darkLine * smoothstep(0.04, 0.25, grad), 0.0, 1.0);
    return vec4(outRgb, c.a);
}
