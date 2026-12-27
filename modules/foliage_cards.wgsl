// Foliage card surface shader with grazing-angle texel-locked 4x4 Bayer dissolve.
//
// Crossed leaf cards keep smooth spherical canopy vertex normals for PBR lighting
// (via standard_shade, preserving ambient_lift and vertex wind sway/flutter), while
// screen-space derivatives of world_position recover each card's true geometric plane
// normal so nearly edge-on cards dissolve cleanly instead of showing thin slivers.
//
// material.parameters[0]:
//   x = fade start |N·V| (below this the card dissolves completely, e.g. 0.24)
//   y = fade full  |N·V| (above this the card stays solid, e.g. 0.50; <= 0 disables dissolve)
//   z = texels per card along U/V for the texel-locked 4x4 Bayer grid (e.g. 64.0)
//   w = shadow caster alpha cutoff (<= 0 defaults to 0.5)

#import rusty::types::{Surface, Caster}
#import rusty::view::frame
#import rusty::material::material
#import rusty::shade::standard_shade

fn bayer4(p: vec2<u32>) -> f32 {
    let x = p.x & 3u;
    let y = p.y & 3u;
    let idx = y * 4u + x;
    var v: u32 = 0u;
    switch idx {
        case 0u:  { v = 0u; }
        case 1u:  { v = 8u; }
        case 2u:  { v = 2u; }
        case 3u:  { v = 10u; }
        case 4u:  { v = 12u; }
        case 5u:  { v = 4u; }
        case 6u:  { v = 14u; }
        case 7u:  { v = 6u; }
        case 8u:  { v = 3u; }
        case 9u:  { v = 11u; }
        case 10u: { v = 1u; }
        case 11u: { v = 9u; }
        case 12u: { v = 15u; }
        case 13u: { v = 7u; }
        case 14u: { v = 13u; }
        default:  { v = 5u; }
    }
    return (f32(v) + 0.5) / 16.0;
}

fn shade(surface: Surface) -> vec4<f32> {
    let lo = material.parameters[0].x;
    let hi = material.parameters[0].y;
    let texels = max(material.parameters[0].z, 1.0);

    if (hi > 0.0) {
        let dx = dpdx(surface.world_position);
        let dy = dpdy(surface.world_position);
        let raw_n = cross(dx, dy);
        if (dot(raw_n, raw_n) > 1e-12) {
            let geom_n = normalize(raw_n);
            let view_dir = normalize(frame.camera.xyz - surface.world_position);
            let facing = abs(dot(geom_n, view_dir));
            let keep = smoothstep(lo, hi, facing);

            if (keep < 0.999) {
                let tp = vec2<u32>(
                    u32(abs(floor(surface.uv.x * texels))),
                    u32(abs(floor(surface.uv.y * texels)))
                );
                if (keep < bayer4(tp)) {
                    discard;
                }
            }
        }
    }

    return standard_shade(surface);
}

fn cast_shadow(caster: Caster) {
    let cutoff = select(0.5, material.parameters[0].w, material.parameters[0].w > 0.0);
    if (caster.alpha < cutoff) {
        discard;
    }
}
