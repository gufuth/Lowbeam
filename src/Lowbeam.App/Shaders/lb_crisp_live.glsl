// Lowbeam: Crisp Live (SSim-inspired variance-aware detail + edge-safe CAS) for libmpv.
// Runs in a single GPU pass with 0 MB extra VRAM and works on every graphics card (RTX or non-RTX).
//!HOOK MAIN
//!BIND HOOKED
//!DESC Lowbeam Crisp Live (SSim + Edge-Safe CAS)

float luma(vec3 c) {
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

vec4 hook() {
    vec2 px = 1.0 / HOOKED_size;
    vec4 c  = HOOKED_tex(HOOKED_pos);
    vec3 n  = HOOKED_tex(HOOKED_pos + vec2( 0.0, -px.y)).rgb;
    vec3 s  = HOOKED_tex(HOOKED_pos + vec2( 0.0,  px.y)).rgb;
    vec3 e  = HOOKED_tex(HOOKED_pos + vec2( px.x,  0.0)).rgb;
    vec3 w  = HOOKED_tex(HOOKED_pos + vec2(-px.x,  0.0)).rgb;
    vec3 nw = HOOKED_tex(HOOKED_pos + vec2(-px.x, -px.y)).rgb;
    vec3 ne = HOOKED_tex(HOOKED_pos + vec2( px.x, -px.y)).rgb;
    vec3 sw = HOOKED_tex(HOOKED_pos + vec2(-px.x,  px.y)).rgb;
    vec3 se = HOOKED_tex(HOOKED_pos + vec2( px.x,  px.y)).rgb;

    // Soft local mean (3x3 Gaussian-like) and local luma variance to avoid amplifying flat noise.
    vec3 mean = (c.rgb * 4.0 + (n + s + e + w) * 2.0 + (nw + ne + sw + se)) / 16.0;
    float lc = luma(c.rgb);
    float ln = luma(n); float ls = luma(s); float le = luma(e); float lw = luma(w);

    float lmin = min(lc, min(min(ln, ls), min(le, lw)));
    float lmax = max(lc, max(max(ln, ls), max(le, lw)));
    float contrast = lmax - lmin;

    // Suppress boost in near-flat film grain; peak cleanly on soft real edges; taper on harsh clipping edges.
    float noiseGate = smoothstep(0.018, 0.075, contrast);
    float antiRing = 1.0 - smoothstep(0.45, 0.90, contrast);
    float strength = 0.58 * noiseGate * (0.45 + 0.55 * antiRing);

    vec3 mn = min(c.rgb, min(min(n, s), min(e, w)));
    vec3 mx = max(c.rgb, max(max(n, s), max(e, w)));
    vec3 detail = c.rgb - mean;
    vec3 crisp = clamp(c.rgb + detail * strength, mn, mx);
    return vec4(crisp, c.a);
}
