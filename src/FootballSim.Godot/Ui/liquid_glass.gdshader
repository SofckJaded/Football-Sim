shader_type canvas_item;

// Lightweight single-pass "Liquid Glass Broadcast" material for sharp architectural UI panels.
// Uses hardware mipmap blur (textureLod on hint_screen_texture) with delicate edge refraction,
// obsidian glass tinting, top/left specular bevel highlights, and optional dual-tone club washes.

uniform sampler2D screen_texture : hint_screen_texture, repeat_disable, filter_linear_mipmap;

uniform float blur_lod : hint_range(0.0, 5.0) = 2.6;
uniform vec4 tint_color : source_color = vec4(0.055, 0.082, 0.132, 0.68);
uniform float saturation_boost : hint_range(0.8, 1.5) = 1.18;
uniform float refract_strength : hint_range(0.0, 0.015) = 0.0032;

uniform vec4 left_accent : source_color = vec4(0.18, 0.90, 0.55, 1.0);
uniform vec4 right_accent : source_color = vec4(0.18, 0.90, 0.55, 1.0);
uniform float accent_wash_strength : hint_range(0.0, 0.45) = 0.18;
uniform float top_stripe_px : hint_range(0.0, 6.0) = 2.0;

uniform vec2 panel_size = vec2(640.0, 520.0);
uniform float border_alpha_top : hint_range(0.0, 0.6) = 0.24;
uniform float border_alpha_side : hint_range(0.0, 0.4) = 0.10;
uniform float sheen_strength : hint_range(0.0, 0.15) = 0.045;

vec3 adjust_saturation(vec3 c, float sat) {
	float luma = dot(c, vec3(0.2126, 0.7152, 0.0722));
	return mix(vec3(luma), c, sat);
}

void fragment() {
	vec2 px = UV * panel_size;
	vec2 dist_edge = min(px, panel_size - px);
	float min_edge = min(dist_edge.x, dist_edge.y);

	// Subtle liquid lens refraction near the outer 18px glass rim.
	float rim_factor = 1.0 - smoothstep(0.0, 18.0, min_edge);
	vec2 center_dir = normalize(UV - vec2(0.5) + vec2(0.0001));
	vec2 refracted_uv = clamp(SCREEN_UV - center_dir * rim_factor * refract_strength, vec2(0.001), vec2(0.999));

	// Soft 5-tap mipmap frosted blur (cheap single-pass hardware mip filtering).
	vec2 texel = SCREEN_PIXEL_SIZE * (1.8 + blur_lod * 1.4);
	vec3 bg = textureLod(screen_texture, refracted_uv, blur_lod).rgb * 0.44;
	bg += textureLod(screen_texture, clamp(refracted_uv + vec2(texel.x, texel.y), vec2(0.001), vec2(0.999)), blur_lod).rgb * 0.14;
	bg += textureLod(screen_texture, clamp(refracted_uv + vec2(-texel.x, texel.y), vec2(0.001), vec2(0.999)), blur_lod).rgb * 0.14;
	bg += textureLod(screen_texture, clamp(refracted_uv + vec2(texel.x, -texel.y), vec2(0.001), vec2(0.999)), blur_lod).rgb * 0.14;
	bg += textureLod(screen_texture, clamp(refracted_uv + vec2(-texel.x, -texel.y), vec2(0.001), vec2(0.999)), blur_lod).rgb * 0.14;

	bg = adjust_saturation(bg, saturation_boost);

	// Dark obsidian glass tint keeps all typography high-contrast while letting light breathe through.
	vec3 col = mix(bg, tint_color.rgb, tint_color.a);

	// Dual-tone ambient club glow concentrated smoothly across the upper portion of the glass.
	float vertical_fade = exp(-UV.y * 3.4);
	float split_mix = smoothstep(0.32, 0.68, UV.x);
	vec3 club_glow = mix(left_accent.rgb, right_accent.rgb, split_mix);
	col += club_glow * (accent_wash_strength * vertical_fade);

	// Subtle top-left diagonal liquid glass specular reflection.
	float diag = clamp(1.0 - (UV.x * 0.65 + UV.y * 1.15), 0.0, 1.0);
	col += vec3(1.0) * (diag * diag * sheen_strength);

	// Crisp 1px beveled glass rim: brighter overhead highlight along top edge, delicate hairline on sides.
	float is_top = step(px.y, 1.25);
	float is_bottom = step(panel_size.y - 1.25, px.y);
	float is_left = step(px.x, 1.25);
	float is_right = step(panel_size.x - 1.25, px.x);

	float top_falloff = 0.55 + 0.45 * (1.0 - abs(UV.x - 0.35));
	col = mix(col, vec3(0.94, 0.97, 1.0), is_top * border_alpha_top * top_falloff);
	col = mix(col, vec3(0.86, 0.92, 1.0), is_left * border_alpha_side * (1.0 - UV.y * 0.55));
	col = mix(col, vec3(0.80, 0.88, 1.0), is_right * border_alpha_side * 0.75);
	col = mix(col, vec3(0.75, 0.84, 0.96), is_bottom * border_alpha_side * 0.60);

	// Optional razor-sharp dual-tone club accent stripe along the exact top edge (zero corner bleed).
	if (top_stripe_px > 0.1 && px.y < top_stripe_px) {
		vec3 stripe_col = UV.x < 0.5 ? left_accent.rgb : right_accent.rgb;
		col = mix(col, stripe_col, 0.88);
	}

	COLOR = vec4(col, 1.0);
}
