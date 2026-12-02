// Bone-Local View-Dependent Texture Mapping (VDTM) product shader for Rusty Tales.
//
// Shades GPU-skinned 14-bone `.vdtm.glb` characters directly inside Rusty Engine's
// opaque/masked world pass (`MaterialAlphaMode.Mask`, `Unlit = true`), preserving
// full hardware Z-buffer depth and sampling unbaked calibrated H3 orbit paintings
// from a 2D tiled color atlas (`albedo`) and 16-bit rest-depth atlas (`product_map_a`).
//
// Vertex stream encoding (written by `puppet-studio orbit vdtm-engine`):
//   surface.tint.rgb  <- COLOR_0.rgb = (p_rest - bbox_min) / bbox_span (linear f32)
//   surface.uv        <- TEXCOORD_0  = octahedral-encoded unit n_rest in [0, 1]^2
//
// Material uniform packing:
//   material.parameters[0] = (target.x, target.y, target.z, ortho_scale)
//   material.parameters[1] = (pitch_rad, uv_min.x, uv_min.y, inv_u_span)
//   material.parameters[2] = (inv_v_span, z_min, z_max, sharpness)
//   material.parameters[3] = (bbox_min.x, bbox_min.y, bbox_min.z, bbox_span)  // <= 0 hides slot
//   material.base_uv_u     = (cols, 0, yaw0_rad, 0)
//   material.base_uv_v     = (0, rows, yaw_step_rad, 0)
//   material.roughness     = num_views / 64.0 (unused on Unlit = true)

#import rusty::types::Surface
#import rusty::view::frame
#import rusty::material::{
    material,
    albedo,
    albedo_sampler,
    product_map_a,
    product_sampler_a,
}

fn oct_decode(uv: vec2<f32>) -> vec3<f32> {
    let f = uv * 2.0 - 1.0;
    var n = vec3<f32>(f.x, f.y, 1.0 - abs(f.x) - abs(f.y));
    let t = max(-n.z, 0.0);
    n.x += select(t, -t, n.x >= 0.0);
    n.y += select(t, -t, n.y >= 0.0);
    return normalize(n);
}

fn shade(surface: Surface) -> vec4<f32> {
    let bbox_min = material.parameters[3].xyz;
    let bbox_span = material.parameters[3].w;

    // Reconstruct rest-pose point and take screen-space derivatives in uniform control flow
    // BEFORE any conditional discard.
    let p_rest = bbox_min + surface.tint.rgb * max(bbox_span, 0.0);
    let drx = dpdx(p_rest);
    let dry = dpdy(p_rest);
    let dwx = dpdx(surface.world_position);
    let dwy = dpdy(surface.world_position);

    if bbox_span <= 0.0 {
        discard;
    }

    let n_rest = oct_decode(surface.uv);
    let n_world = normalize(surface.normal);

    // Exact camera view direction toward the eye in world space (both ortho & perspective).
    // Rusty Engine uses DirectX NDC depth: z = 0 is near plane, z = 1 is far plane.
    var v_to_cam: vec3<f32>;
    if frame.cluster_depth.w > 0.5 {
        let p_near = frame.inv_view_proj * vec4<f32>(0.0, 0.0, 0.0, 1.0);
        let p_far = frame.inv_view_proj * vec4<f32>(0.0, 0.0, 1.0, 1.0);
        v_to_cam = normalize(p_near.xyz / p_near.w - p_far.xyz / p_far.w);
    } else {
        v_to_cam = normalize(frame.camera.xyz - surface.world_position);
    }

    // Recover exact bone-local view direction `d_local = R_total^T * v_to_cam` directly from
    // the triangle's rest-to-world Jacobian (invariant to uniform world scale, yaw, and bend).
    var d_local = v_to_cam;
    let cr = cross(drx, dry);
    let cw = cross(dwx, dwy);
    let len_cr = length(cr);
    let len_cw = length(cw);
    let len_drx = length(drx);
    let len_dwx = length(dwx);
    if len_cr > 1e-10 && len_cw > 1e-10 && len_drx > 1e-6 && len_dwx > 1e-6 {
        let ur = drx / len_drx;
        let fr = cr / len_cr;
        let br = cross(fr, ur);
        let uw = dwx / len_dwx;
        let fw = cw / len_cw;
        let bw = cross(fw, uw);
        d_local = normalize(
            dot(v_to_cam, uw) * ur
            + dot(v_to_cam, bw) * br
            + dot(v_to_cam, fw) * fr
        );
    } else {
        // Fallback for grazing sliver triangles: project derivative onto smooth normal plane.
        let trx = drx - n_rest * dot(drx, n_rest);
        let try_v = dry - n_rest * dot(dry, n_rest);
        let use_x = dot(trx, trx) >= dot(try_v, try_v);
        let tr_raw = select(try_v, trx, use_x);
        let tw_raw = select(dwy - n_world * dot(dwy, n_world), dwx - n_world * dot(dwx, n_world), use_x);
        let lr = length(tr_raw);
        let lw = length(tw_raw);
        if lr > 1e-6 && lw > 1e-6 {
            let ur = tr_raw / lr;
            let br = cross(n_rest, ur);
            let uw = tw_raw / lw;
            let bw = cross(n_world, uw);
            d_local = normalize(
                dot(v_to_cam, uw) * ur
                + dot(v_to_cam, bw) * br
                + dot(v_to_cam, n_world) * n_rest
            );
        }
    }

    let cam_target = material.parameters[0].xyz;
    let ortho = max(material.parameters[0].w, 1e-4);
    let pitch_rad = material.parameters[1].x;
    let uv_min = material.parameters[1].yz;
    let inv_uv_span = vec2<f32>(material.parameters[1].w, material.parameters[2].x);
    let z_min = material.parameters[2].y;
    let z_span = max(material.parameters[2].z - z_min, 1e-4);
    let sharpness = material.parameters[2].w;
    let occ_bias = 0.045;

    let cols_f = max(material.base_uv_u.x, 1.0);
    let rows_f = max(material.base_uv_v.y, 1.0);
    let cols = u32(cols_f + 0.5);
    let num_views = clamp(u32(material.roughness * 64.0 + 0.5), 1u, 32u);
    let yaw0 = material.base_uv_u.z;
    let yaw_step = material.base_uv_v.z;

    let tile_uv_size = vec2<f32>(1.0 / cols_f, 1.0 / rows_f);
    let color_dims = vec2<f32>(textureDimensions(albedo, 0));
    let depth_dims = vec2<f32>(textureDimensions(product_map_a, 0));
    let half_c = 0.5 / max(color_dims * tile_uv_size, vec2<f32>(1.0));
    let half_d = 0.5 / max(depth_dims * tile_uv_size, vec2<f32>(1.0));

    let sin_el = sin(pitch_rad);
    let cos_el = cos(pitch_rad);
    let rel = p_rest - cam_target;

    var sc1 = -1.0;
    var sc2 = -1.0;
    var col1 = vec3<f32>(0.0);
    var col2 = vec3<f32>(0.0);

    for (var c = 0u; c < num_views; c = c + 1u) {
        let az = yaw0 + f32(c) * yaw_step;
        let s_az = sin(az);
        let c_az = cos(az);

        let v_dir = vec3<f32>(s_az * cos_el, sin_el, c_az * cos_el);
        let cam_right = vec3<f32>(c_az, 0.0, -s_az);
        let cam_up = vec3<f32>(-sin_el * s_az, cos_el, -sin_el * c_az);

        let align = max(0.0, dot(d_local, v_dir));
        let facing = max(0.0, dot(n_rest, v_dir));

        let u_full = dot(rel, cam_right) / ortho + 0.5;
        let v_full = 0.5 - dot(rel, cam_up) / ortho;
        let uv = (vec2<f32>(u_full, v_full) - uv_min) * inv_uv_span;
        let in_bounds = uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0;

        let col_i = c % cols;
        let row_i = c / cols;
        let tile_origin = vec2<f32>(f32(col_i), f32(row_i)) * tile_uv_size;

        let uv_c = tile_origin + clamp(uv, half_c, vec2<f32>(1.0) - half_c) * tile_uv_size;
        let uv_d = tile_origin + clamp(uv, half_d, vec2<f32>(1.0) - half_d) * tile_uv_size;

        let z_proj = dot(rel, v_dir);
        let d_rg = textureSampleLevel(product_map_a, product_sampler_a, uv_d, 0.0).rg;
        let z_norm = (d_rg.r * 65280.0 + d_rg.g * 255.0) / 65535.0;
        let unoccluded = (z_norm <= 0.0) || (z_proj >= (z_min + z_norm * z_span - occ_bias));

        let texel = textureSampleLevel(albedo, albedo_sampler, uv_c, 0.0);
        let in_paint = in_bounds && (texel.a > 0.25);

        let vis_mult = select(select(1e-6, 1e-4, in_paint), 1.0, unoccluded && in_paint);
        let score = pow(align, sharpness) * pow(facing + 0.08, 1.2) * vis_mult;

        if score > sc1 {
            sc2 = sc1;
            col2 = col1;
            sc1 = score;
            col1 = texel.rgb;
        } else if score > sc2 {
            sc2 = score;
            col2 = texel.rgb;
        }
    }

    let w_sum = max(sc1 + sc2, 1e-12);
    var w1 = sc1 / w_sum;
    if w1 > 0.80 {
        w1 = 1.0;
    }
    let rgb = col1 * w1 + col2 * (1.0 - w1);
    return vec4<f32>(rgb, 1.0);
}
