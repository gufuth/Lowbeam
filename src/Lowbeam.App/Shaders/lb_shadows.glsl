// Lowbeam: shadow lift. Lifts dark areas only (per-pixel gamma weighted by darkness), keeps the black point and highlights.
//!PARAM LB_LIFT
//!TYPE float
//!MINIMUM 0.0
//!MAXIMUM 1.0
0.0

//!HOOK MAIN
//!BIND HOOKED
//!DESC [lowbeam] shadow lift
//!WHEN LB_LIFT

vec4 hook()
{
    vec4 c = HOOKED_texOff(0);
    float l = clamp(dot(c.rgb, vec3(0.2126, 0.7152, 0.0722)), 0.0, 1.0);
    float w = pow(1.0 - l, 2.0);
    float e = 1.0 / (1.0 + LB_LIFT * 2.2 * w);
    c.rgb = pow(max(c.rgb, vec3(0.0)), vec3(e));
    return c;
}
