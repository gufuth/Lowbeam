//!PARAM WB_TEMP
//!TYPE float
//!MINIMUM -1.0
//!MAXIMUM 1.0
0.0

//!PARAM WB_TINT
//!TYPE float
//!MINIMUM -1.0
//!MAXIMUM 1.0
0.0

//!HOOK MAIN
//!BIND HOOKED
//!DESC [lowbeam] white balance
//!WHEN WB_TEMP WB_TEMP * WB_TINT WB_TINT * + 0.000001 >

vec4 hook() {
    vec4 c = HOOKED_texOff(0.0);
    float luma0 = dot(c.rgb, vec3(0.2126, 0.7152, 0.0722));
    float r = c.r * (1.0 + WB_TEMP * 0.28 + WB_TINT * 0.14);
    float g = c.g * (1.0 - WB_TINT * 0.24);
    float b = c.b * (1.0 - WB_TEMP * 0.28 + WB_TINT * 0.14);
    vec3 balanced = max(vec3(0.0), vec3(r, g, b));
    float luma1 = dot(balanced, vec3(0.2126, 0.7152, 0.0722));
    if (luma1 > 0.0001) {
        balanced *= (luma0 / luma1);
    }
    // Preserve scene-linear HDR speculars > 1.0 (never hard-clamp upper bound to SDR 1.0).
    float maxCap = max(1.0, max(c.r, max(c.g, c.b)) * 1.15);
    return vec4(clamp(balanced, vec3(0.0), vec3(maxCap)), c.a);
}
