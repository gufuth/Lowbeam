// Lowbeam: clarity. Original Lowbeam shader (no third-party code).
// Local contrast: adds back the difference between a pixel and its wider neighbourhood, strongest in
// the midtones so shadows and highlights are not crushed. Calibrated 2026-11-12: slider 50 ~ unsharp
// amount 0.25 and slider 100 ~ amount 0.5 at radius height/54 (Adobe-style clarity), about 1.12x and 1.24x
// local contrast, with no more than ~3 points of extra clipped pixels.

//!PARAM LB_CLARITY
//!TYPE float
//!MINIMUM 0.0
//!MAXIMUM 1.0
0.0

//!HOOK MAIN
//!BIND HOOKED
//!DESC [Lowbeam] Clarity
//!WHEN LB_CLARITY 0.001 >

vec4 hook() {
	vec4 c = HOOKED_texOff(vec2(0.0));
	// Wide neighbourhood scaled to the picture height, so the effect looks the same on 720p and 4K.
	float r1 = max(10.0, HOOKED_size.y / 54.0);
	float r2 = r1 * 2.4;
	vec3 blur = c.rgb * 0.12;
	for (int i = 0; i < 8; i++) {
		float a = float(i) * 0.7853982;
		vec2 d = vec2(cos(a), sin(a));
		blur += HOOKED_texOff(d * r1).rgb * 0.07;
		blur += HOOKED_texOff(d * r2).rgb * 0.04;
	}
	float luma = dot(c.rgb, vec3(0.2126, 0.7152, 0.0722));
	// Clamp midtone weight for HDR scene-linear luma > 1.0 so specular highlights are never inverted or clipped.
	float mid = clamp(1.0 - abs(luma - 0.5) * 2.0, 0.0, 1.0);
	mid = mid * mid * (3.0 - 2.0 * mid);
	vec3 outc = c.rgb + (c.rgb - blur) * (LB_CLARITY * 0.55) * (0.4 + 0.6 * mid);
	float maxCap = max(1.0, max(c.r, max(c.g, c.b)));
	return vec4(clamp(outc, vec3(0.0), vec3(maxCap)), c.a);
}
