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
//   material.parameters[4] = (rel_span.x, rel_span.y, rel_span.z, num_views)
//   material.parameters[5] = (face_center.x, face_center.y, face_center.z, face_ortho)  // <= 0 disables face fusion
//   material.parameters[6] = (eye_cell, mouth_cell, split_v, face_strength)
//   material.parameters[7] = (cos(view_lo), cos(view_hi), norm_lo, norm_hi)
//   material.base_uv_u     = (cols, 0, yaw0_rad, 0)
//   material.base_uv_v     = (0, rows, yaw_step_rad, 0)
//   emissive_map           = optional 4x2 straight-on animated face fusion atlas (`*.vdtm_face.png`, sRGB)
//   product_map_b          = optional 256x128 (32^3) 3D baked per-vertex fallback RGB volume (#11335)

#import rusty::types::Surface
#import rusty::view::frame
#import rusty::material::{
    material,
    albedo,
    albedo_sampler,
    emissive_map,
    emissive_sampler,
    product_map_a,
    product_sampler_a,
    product_map_b,
    product_sampler_b,
}

fn sample_face_cell(local_uv: vec2<f32>, cell_f: f32) -> vec4<f32> {
    let cols = 4.0;
    let rows = 2.0;
    let dims = vec2<f32>(textureDimensions(emissive_map, 0));
    let cell_px = dims / vec2<f32>(cols, rows);
    let half_px = vec2<f32>(0.5) / max(cell_px, vec2<f32>(1.0));
    let uv_inset = clamp(local_uv, half_px, vec2<f32>(1.0) - half_px);

    let idx = max(0.0, floor(cell_f + 0.5));
    let c = idx - floor(idx / cols) * cols;
    let r = floor(idx / cols);
    let atlas_uv = (vec2<f32>(c, r) + uv_inset) / vec2<f32>(cols, rows);
    return textureSampleLevel(emissive_map, emissive_sampler, atlas_uv, 0.0);
}

fn sample_fallback_volume(q_tight: vec3<f32>) -> vec3<f32> {
    let n = 32.0;
    let zf = clamp(q_tight.z * n - 0.5, 0.0, n - 1.0);
    let z0 = u32(floor(zf));
    let z1 = min(z0 + 1u, 31u);
    let zt = zf - f32(z0);
    let local_uv = clamp(q_tight.xy * n, vec2<f32>(0.5), vec2<f32>(n - 0.5)) / n;
    let tile = vec2<f32>(1.0 / 8.0, 1.0 / 4.0);
    let uv0 = (vec2<f32>(f32(z0 % 8u), f32(z0 / 8u)) + local_uv) * tile;
    let uv1 = (vec2<f32>(f32(z1 % 8u), f32(z1 / 8u)) + local_uv) * tile;
    let c0 = textureSampleLevel(product_map_b, product_sampler_b, uv0, 0.0).rgb;
    let c1 = textureSampleLevel(product_map_b, product_sampler_b, uv1, 0.0).rgb;
    return mix(c0, c1, zt);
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
    let num_views = clamp(u32(material.parameters[4].w + 0.5), 1u, 32u);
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

    var n_sc1 = -1.0;
    var n_sc2 = -1.0;
    var n_col1 = vec3<f32>(0.0);
    var n_col2 = vec3<f32>(0.0);
    var best_valid = 0.0;
    var best_n_facing = 0.0;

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
        let z_ref = z_min + z_norm * z_span - occ_bias;
        let occ_soft = select(smoothstep(z_ref - 0.035, z_ref + 0.015, z_proj), 1.0, z_norm <= 0.0);

        let texel = textureSampleLevel(albedo, albedo_sampler, uv_c, 0.0);
        let in_paint = in_bounds && (texel.a > 0.25);

        let vis_mult = select(1e-6, mix(1e-4, 1.0, occ_soft), in_paint);
        let score = pow(align, sharpness) * pow(facing + 0.22, 0.65) * vis_mult;

        if score > sc1 {
            sc2 = sc1;
            col2 = col1;
            sc1 = score;
            col1 = texel.rgb;
        } else if score > sc2 {
            sc2 = score;
            col2 = texel.rgb;
        }

        if in_paint && occ_soft > 0.01 {
            best_valid = max(best_valid, align * occ_soft * smoothstep(0.0, 0.22, facing));
            best_n_facing = max(best_n_facing, facing * occ_soft);
            let n_score = pow(facing + 0.05, 4.0) * occ_soft;
            if n_score > n_sc1 {
                n_sc2 = n_sc1;
                n_col2 = n_col1;
                n_sc1 = n_score;
                n_col1 = texel.rgb;
            } else if n_score > n_sc2 {
                n_sc2 = n_score;
                n_col2 = texel.rgb;
            }
        }
    }

    let w_sum = max(sc1 + max(sc2, 0.0), 1e-12);
    let w1_raw = max(sc1, 0.0) / w_sum;
    let w1 = mix(w1_raw, 1.0, smoothstep(0.72, 0.94, w1_raw));
    var rgb = col1 * w1 + col2 * (1.0 - w1);

    // Two-stage soft fallback (#11335): foreshortened attack limbs glide into top-2 unoccluded
    // normal-aligned paintings; truly unseen armpits/flanks glide into baked 3D fallback volume.
    let view_trust = smoothstep(0.10, 0.35, best_valid);
    if view_trust < 0.999 {
        let nw_sum = max(max(n_sc1, 0.0) + max(n_sc2, 0.0), 1e-12);
        let nw1 = max(n_sc1, 0.0) / nw_sum;
        let normal_rgb = n_col1 * nw1 + n_col2 * (1.0 - nw1);
        let surf_trust = smoothstep(0.0, 0.34, best_n_facing);
        let fb_dims = textureDimensions(product_map_b, 0);
        let rel_span = material.parameters[4].xyz;
        let has_fb = fb_dims.x >= 32u && rel_span.y > 1e-4;
        var unseen_rgb = normal_rgb;
        if has_fb && (surf_trust < 0.999 || n_sc1 < 0.0) {
            let q_tight = clamp(surface.tint.rgb / max(rel_span, vec3<f32>(1e-4)), vec3<f32>(0.0), vec3<f32>(1.0));
            let fb_rgb = sample_fallback_volume(q_tight);
            unseen_rgb = select(mix(fb_rgb, normal_rgb, surf_trust), fb_rgb, n_sc1 < 0.0);
        }
        let use_fallback = select(view_trust, 1.0, n_sc1 < 0.0 && !has_fb);
        rgb = mix(unseen_rgb, rgb, use_fallback);
    }

    // Optional straight-on animated face fusion on the head slot (`emissive_map`, `parameters[5..7]`).
    let face_ortho = material.parameters[5].w;
    let face_strength = material.parameters[6].w;
    let face_dims = textureDimensions(emissive_map, 0);
    if face_ortho > 1e-4 && face_strength > 0.001 && face_dims.x >= 32u {
        let f_rel = p_rest - material.parameters[5].xyz;
        let fuv = vec2<f32>(
            f_rel.x / face_ortho + 0.5,
            0.5 - f_rel.y / face_ortho,
        );
        if fuv.x > 0.002 && fuv.x < 0.998 && fuv.y > 0.002 && fuv.y < 0.998 {
            let yaw_cos = d_local.z / max(length(d_local.xz), 1e-4);
            let pitch_w = smoothstep(-0.46, -0.20, d_local.y) * (1.0 - smoothstep(0.50, 0.72, d_local.y));
            let view_w = smoothstep(material.parameters[7].x, material.parameters[7].y, yaw_cos) * pitch_w;
            let surf_w = smoothstep(material.parameters[7].z, material.parameters[7].w, dot(n_rest, vec3<f32>(0.0, 0.0, 1.0)));

            let eye_col = sample_face_cell(fuv, material.parameters[6].x);
            let mouth_col = sample_face_cell(fuv, material.parameters[6].y);
            let split_v = material.parameters[6].z;
            let lower_t = smoothstep(split_v - 0.012, split_v + 0.012, fuv.y);
            let face_sample = mix(eye_col, mouth_col, lower_t);

            let blend_w = clamp(face_strength * view_w * surf_w * face_sample.a, 0.0, 1.0);
            rgb = mix(rgb, face_sample.rgb, blend_w);
        }
    }

    return vec4<f32>(rgb, 1.0);
}
