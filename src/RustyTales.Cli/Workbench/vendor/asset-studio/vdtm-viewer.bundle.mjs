var J={front:{azimuthDeg:0,pitchDeg:8,projection:"perspective"},back:{azimuthDeg:180,pitchDeg:8,projection:"perspective"},left:{azimuthDeg:-90,pitchDeg:8,projection:"perspective"},right:{azimuthDeg:90,pitchDeg:8,projection:"perspective"},"three-quarter":{azimuthDeg:35,pitchDeg:14,projection:"perspective"},"first-person":{azimuthDeg:0,pitchDeg:4,distance:2.2,projection:"perspective"},"side-view":{azimuthDeg:90,pitchDeg:10,projection:"ortho"},tactical:{azimuthDeg:45,pitchDeg:35,projection:"ortho"},overhead:{azimuthDeg:0,pitchDeg:65,projection:"ortho"},head:{azimuthDeg:0,pitchDeg:5,distance:.9,projection:"perspective"},"upper-body":{azimuthDeg:12,pitchDeg:8,distance:1.6,projection:"perspective"}};function H(c,o,e){c.dispatchEvent(new CustomEvent(o,{detail:e,bubbles:!0,composed:!0}))}var ne=class{members=new Map;enabled=!0;syncing=!1;add(o){if(this.members.has(o))return()=>this.remove(o);let e=o.onCameraChange(t=>{!this.enabled||this.syncing||this.broadcast(o,t)});return this.members.set(o,e),()=>this.remove(o)}remove(o){let e=this.members.get(o);e&&(e(),this.members.delete(o))}setEnabled(o){this.enabled=o}isEnabled(){return this.enabled}syncFrom(o){!this.enabled||this.syncing||this.broadcast(o,o.getCamera())}broadcast(o,e){this.syncing=!0;try{for(let t of this.members.keys())t!==o&&t.setCamera(e)}finally{this.syncing=!1}}get size(){return this.members.size}dispose(){for(let o of this.members.values())o();this.members.clear()}};var Q=class{current=0;next(){return this.current+=1,this.current}isCurrent(o){return o===this.current}invalidate(){this.current+=1}};var De=800,Z=[-1,0,1,2,2,4,2,6,0,8,9,0,11,12],G=32,qe=`#version 300 es
precision highp float;
precision highp int;

layout(location = 0) in vec3 a_pos_rest;
layout(location = 1) in vec3 a_norm_rest;
layout(location = 2) in uvec4 a_bone_ids;
layout(location = 3) in vec4 a_bone_weights;
layout(location = 4) in vec4 a_fallback_rgba;

uniform mat4 u_view_proj;
uniform vec4 u_cam_dir_sharp;
uniform vec4 u_bone_qr[32];
uniform vec4 u_bone_qd[32];

out vec3 v_pos_rest;
out vec3 v_norm_rest;
out vec3 v_d_local;
out float v_head_weight;
out vec3 v_bone_color;
out vec4 v_fallback_rgba;

vec3 bone_palette(uint bi) {
  int i = int(bi % 16u);
  if (i == 0)  return vec3(0.35, 0.72, 0.96); // pelvis (sky)
  if (i == 1)  return vec3(0.22, 0.82, 0.88); // spine1 (cyan)
  if (i == 2)  return vec3(0.18, 0.62, 0.95); // spine2 (blue)
  if (i == 3)  return vec3(0.98, 0.80, 0.22); // head (gold)
  if (i == 4)  return vec3(0.96, 0.48, 0.20); // upperarm_r (orange)
  if (i == 5)  return vec3(0.96, 0.28, 0.34); // forearm_r (red-orange)
  if (i == 6)  return vec3(0.28, 0.86, 0.44); // upperarm_l (green)
  if (i == 7)  return vec3(0.16, 0.72, 0.56); // forearm_l (teal)
  if (i == 8)  return vec3(0.92, 0.62, 0.28); // thigh_r (amber)
  if (i == 9)  return vec3(0.84, 0.42, 0.58); // shin_r (rose)
  if (i == 10) return vec3(0.70, 0.32, 0.62); // foot_r (plum)
  if (i == 11) return vec3(0.56, 0.88, 0.28); // thigh_l (lime)
  if (i == 12) return vec3(0.32, 0.78, 0.72); // shin_l (aqua)
  if (i == 13) return vec3(0.46, 0.56, 0.96); // foot_l (periwinkle)
  if (i == 14) return vec3(0.76, 0.46, 0.96); // extra/wing/cloth A
  return vec3(0.95, 0.42, 0.78);              // extra/wing/cloth B
}

vec3 quat_rot(vec4 q, vec3 v) {
  vec3 qv = q.yzw;
  return v + 2.0 * cross(qv, cross(qv, v) + q.x * v);
}

vec3 quat_rot_inv(vec4 q, vec3 v) {
  vec3 qv = -q.yzw;
  return v + 2.0 * cross(qv, cross(qv, v) + q.x * v);
}

void main() {
  uint b0 = min(a_bone_ids.x, 31u);
  uint b1 = min(a_bone_ids.y, 31u);
  uint b2 = min(a_bone_ids.z, 31u);
  uint b3 = min(a_bone_ids.w, 31u);

  vec4 qr_sum = u_bone_qr[b0] * a_bone_weights.x
              + u_bone_qr[b1] * a_bone_weights.y
              + u_bone_qr[b2] * a_bone_weights.z
              + u_bone_qr[b3] * a_bone_weights.w;
  vec4 qd_sum = u_bone_qd[b0] * a_bone_weights.x
              + u_bone_qd[b1] * a_bone_weights.y
              + u_bone_qd[b2] * a_bone_weights.z
              + u_bone_qd[b3] * a_bone_weights.w;

  float inv_len = 1.0 / max(length(qr_sum), 1e-8);
  vec4 qr = qr_sum * inv_len;
  vec4 qd = qd_sum * inv_len;

  vec3 t_v = 2.0 * (qr.x * qd.yzw - qd.x * qr.yzw + cross(qr.yzw, qd.yzw));
  vec3 pos_live = quat_rot(qr, a_pos_rest) + t_v;
  vec3 d_local = quat_rot_inv(qr, u_cam_dir_sharp.xyz);

  float hw = 0.0;
  if (b0 == 3u) hw += a_bone_weights.x;
  if (b1 == 3u) hw += a_bone_weights.y;
  if (b2 == 3u) hw += a_bone_weights.z;
  if (b3 == 3u) hw += a_bone_weights.w;

  gl_Position = u_view_proj * vec4(pos_live, 1.0);
  v_pos_rest = a_pos_rest;
  v_norm_rest = a_norm_rest;
  v_d_local = d_local;
  v_head_weight = hw;
  v_bone_color = bone_palette(b0) * a_bone_weights.x
               + bone_palette(b1) * a_bone_weights.y
               + bone_palette(b2) * a_bone_weights.z
               + bone_palette(b3) * a_bone_weights.w;
  v_fallback_rgba = a_fallback_rgba;
}
`,Be=`#version 300 es
precision highp float;
precision highp sampler2DArray;

in vec3 v_pos_rest;
in vec3 v_norm_rest;
in vec3 v_d_local;
in float v_head_weight;
in vec3 v_bone_color;
in vec4 v_fallback_rgba;

uniform vec4 u_cam_dir_sharp;
uniform float u_head_sharpness;    // view sharpness on the head bone; 0 = shade the head like the body
uniform float u_lock_body;         // 1 = the whole figure takes one painting at a time, as the head does
uniform float u_trim;              // 1 = facing a painted view, cut the mesh back to that painting's outline
uniform vec4 u_asset_params;       // x=num_views, y=z_min, z=z_max, w=occ_bias
uniform vec4 u_view_dir_ortho[32];
uniform vec4 u_view_right_loc[32];
uniform vec4 u_view_up_loc[32];
uniform vec4 u_view_uv_rect[32];
uniform vec4 u_view_depth_params[32];

uniform vec4 u_face_center_ortho;  // xyz=center, w=ortho_scale
uniform vec4 u_face_grid_split;    // x=cols, y=rows, z=split_v, w=has_face
uniform vec4 u_face_eye_cells;     // x=eye_a, y=eye_b, z=eye_t, w=face_strength
uniform vec4 u_face_mouth_cells;   // x=mouth_a, y=mouth_b, z=mouth_t, w=debug_mode
uniform vec4 u_face_angles;        // x=cos(view_lo), y=cos(view_hi), z=norm_lo, w=norm_hi

uniform sampler2DArray u_view_colors;
uniform sampler2DArray u_view_depths;
uniform sampler2D u_face_atlas;

out vec4 frag_color;

vec4 sample_face_cell(vec2 local_uv, float cell_f) {
  float cols = max(u_face_grid_split.x, 1.0);
  float rows = max(u_face_grid_split.y, 1.0);
  vec2 dims = vec2(textureSize(u_face_atlas, 0));
  vec2 cell_px = dims / vec2(cols, rows);
  vec2 half_px = vec2(0.5) / max(cell_px, vec2(1.0));
  vec2 uv_inset = clamp(local_uv, half_px, vec2(1.0) - half_px);

  float idx = max(0.0, floor(cell_f + 0.5));
  float c = mod(idx, cols);
  float r = floor(idx / cols);
  vec2 atlas_uv = (vec2(c, r) + uv_inset) / vec2(cols, rows);
  return textureLod(u_face_atlas, atlas_uv, 0.0);
}

void main() {
  vec3 n_rest = normalize(v_norm_rest);
  vec3 d_local = normalize(v_d_local);
  int debug_mode = int(floor(u_face_mouth_cells.w + 0.5));

  if (debug_mode == 3) {
    frag_color = vec4(n_rest * 0.5 + 0.5, 1.0);
    return;
  }
  if (debug_mode == 4) {
    vec3 col = mix(vec3(0.22, 0.44, 0.72), vec3(0.95, 0.65, 0.20), clamp(v_head_weight, 0.0, 1.0));
    frag_color = vec4(col, 1.0);
    return;
  }
  if (debug_mode == 5) {
    float shade = 0.48 + 0.52 * max(0.0, dot(n_rest, normalize(vec3(0.3, 0.6, 0.75))));
    frag_color = vec4(v_bone_color * shade, 1.0);
    return;
  }

  float sharpness = u_cam_dir_sharp.w;
  int num_views = min(int(floor(u_asset_params.x + 0.5)), 32);
  float z_min = u_asset_params.y;
  float z_span = max(u_asset_params.z - u_asset_params.y, 1e-4);
  float occ_bias = u_asset_params.w;

  float sc1 = -1.0;
  float sc2 = -1.0;
  vec3 col1 = vec3(0.0);
  vec3 col2 = vec3(0.0);

  float n_sc1 = -1.0;
  float n_sc2 = -1.0;
  vec3 n_col1 = vec3(0.0);
  vec3 n_col2 = vec3(0.0);
  float best_valid = 0.0;
  float best_n_facing = 0.0;

  // Head rule: the two paintings nearest the camera, ranked the same way for every pixel of the
  // head (log scores, so a high sharpness cannot underflow).
  float h_l1 = -1e30;
  float h_l2 = -1e30;
  vec3 h_col1 = vec3(0.0);
  vec3 h_col2 = vec3(0.0);

  // The painting the camera is nearest to, and whether this pixel is mesh that overshoots it.
  float top_align = -1.0;
  float top_overshoot = -1.0;        // how far out past that painting's outline, 0..1; -1 = not overshoot

  for (int c = 0; c < 32; c++) {
    if (c >= num_views) break;
    vec3 v_dir = u_view_dir_ortho[c].xyz;
    float ortho = u_view_dir_ortho[c].w;

    float align = max(0.0, dot(d_local, v_dir));
    float facing = max(0.0, dot(n_rest, v_dir));

    float u_full = (dot(v_pos_rest, u_view_right_loc[c].xyz) - u_view_right_loc[c].w) / ortho + 0.5;
    float v_full = 0.5 - (dot(v_pos_rest, u_view_up_loc[c].xyz) - u_view_up_loc[c].w) / ortho;
    vec2 uv = (vec2(u_full, v_full) - u_view_uv_rect[c].xy) * u_view_uv_rect[c].zw;
    bool in_bounds = uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0;
    vec2 uv_clamped = clamp(uv, vec2(0.0), vec2(1.0));

    float z_proj = dot(v_pos_rest, v_dir) - u_view_depth_params[c].x;
    vec2 d_rg = textureLod(u_view_depths, vec3(uv_clamped, float(c)), 0.0).rg;
    float z_norm = (d_rg.r * 65280.0 + d_rg.g * 255.0) / 65535.0;
    float z_ref = z_min + z_norm * z_span - occ_bias;
    float occ_soft = (z_norm <= 0.0) ? 1.0 : smoothstep(z_ref - 0.035, z_ref + 0.015, z_proj);
    bool unoccluded = (z_norm <= 0.0) || (z_proj >= z_ref);

    vec4 texel = textureLod(u_view_colors, vec3(uv_clamped, float(c)), 0.0);
    bool in_paint = in_bounds && (texel.a > 0.25);
    bool in_margin = unoccluded && in_bounds && !in_paint && texel.a > 0.0157;
    bool is_valid = unoccluded && in_paint;

    float vis_mult = in_paint ? mix(1e-4, 1.0, occ_soft) : (in_margin ? (0.18 * occ_soft) : 1e-6);
    float score = pow(align, sharpness) * pow(facing + 0.22, 0.65) * vis_mult;

    if (score > sc1) {
      sc2 = sc1;
      col2 = col1;
      sc1 = score;
      col1 = texel.rgb;
    } else if (score > sc2) {
      sc2 = score;
      col2 = texel.rgb;
    }

    // A painting that cannot show this pixel (hidden there, or outside its figure) must lose to
    // any that can, however far round: the penalty is larger than the sharpness term can reach.
    // One exception: just past its own outline, on the same part, the pack carries a painting's edge
    // colour outward and marks those texels with a faint alpha (6 of 255; the cut is at 4). Taking
    // that beats handing a sliver of surface to the edge of a neighbouring painting, which is
    // what left stair-steps along the shoulders.
    float h_l = u_head_sharpness * log(max(align, 1e-4))
              + (is_valid ? 0.0 : (in_margin ? -10.0 : (in_paint ? -1.0e4 : -2.0e4)));
    if (align > top_align) {
      top_align = align;
      // Mesh in front with no paint from this painting is overshoot: marked margin says how far out,
      // and anything beyond the marks is furthest out and is cut first.
      top_overshoot = (unoccluded && !in_paint)
        ? (in_margin ? clamp((texel.a * 255.0 - 6.0) / 54.0, 0.0, 1.0) : 1.0) : -1.0;
    }
    if (h_l > h_l1) {
      h_l2 = h_l1;
      h_col2 = h_col1;
      h_l1 = h_l;
      h_col1 = texel.rgb;
    } else if (h_l > h_l2) {
      h_l2 = h_l;
      h_col2 = texel.rgb;
    }

    if (in_paint && occ_soft > 0.01) {
      best_valid = max(best_valid, align * occ_soft * smoothstep(0.0, 0.22, facing));
      best_n_facing = max(best_n_facing, facing * occ_soft);
      float n_score = pow(facing + 0.05, 4.0) * occ_soft;
      if (n_score > n_sc1) {
        n_sc2 = n_sc1;
        n_col2 = n_col1;
        n_sc1 = n_score;
        n_col1 = texel.rgb;
      } else if (n_score > n_sc2) {
        n_sc2 = n_score;
        n_col2 = texel.rgb;
      }
    }
  }

  // Facing a painted view, the painting's own outline is the truth and the mesh's invented shape
  // beyond it is not: that sliver is cut away, so the figure has the painting's crisp silhouette.
  // The cut works from the outside in. It is complete within 3 degrees of the view and gone by 7.5
  // (halfway to the next painting), so the outline grows smoothly back to the mesh's as it turns.
  if (u_trim > 0.0 && top_overshoot >= 0.0) {
    float trim = u_trim * smoothstep(0.99144, 0.99863, top_align);
    if (trim > 0.0 && top_overshoot >= 1.0 - trim) discard;
  }

  float w_sum = max(sc1 + max(sc2, 0.0), 1e-12);
  float w1_raw = max(sc1, 0.0) / w_sum;
  float w1 = mix(w1_raw, 1.0, smoothstep(0.72, 0.94, w1_raw));
  vec3 rgb = col1 * w1 + col2 * (1.0 - w1);

  // A face cannot take a mix of paintings: they disagree on its small features, and a mix ghosts
  // them. Ranking by the surface's own facing also lets each cheek choose a different painting.
  // So the head takes the one painting nearest the camera, whole, and fades to the next only
  // within about half a degree of the midpoint between two paintings.
  if (u_head_sharpness > 0.0) {
    float hw1_raw = 1.0 / (1.0 + exp(h_l2 - h_l1));
    float hw1 = mix(hw1_raw, 1.0, smoothstep(0.72, 0.94, hw1_raw));
    vec3 head_rgb = h_col1 * hw1 + h_col2 * (1.0 - hw1);
    rgb = mix(rgb, head_rgb, max(smoothstep(0.25, 0.75, v_head_weight), u_lock_body));
  }

  float view_trust = smoothstep(0.10, 0.35, best_valid);
  if (view_trust < 0.999) {
    float nw_sum = max(max(n_sc1, 0.0) + max(n_sc2, 0.0), 1e-12);
    float nw1 = max(n_sc1, 0.0) / nw_sum;
    vec3 normal_rgb = n_col1 * nw1 + n_col2 * (1.0 - nw1);
    float surf_trust = smoothstep(0.0, 0.34, best_n_facing);
    float has_fb = v_fallback_rgba.a;
    vec3 unseen_rgb = mix(normal_rgb, v_fallback_rgba.rgb, (1.0 - surf_trust) * has_fb);
    vec3 fallback_target = (n_sc1 < 0.0 && has_fb > 0.5) ? v_fallback_rgba.rgb : unseen_rgb;
    float use_fallback = (n_sc1 < 0.0 && has_fb <= 0.5) ? 1.0 : view_trust;
    rgb = mix(fallback_target, rgb, use_fallback);
  }

  float face_strength = (debug_mode == 1) ? 0.0 : (u_face_grid_split.w * u_face_eye_cells.w);
  float blend_w = 0.0;
  if (face_strength > 0.001 && u_face_center_ortho.w > 1e-4) {
    vec3 rel = v_pos_rest - u_face_center_ortho.xyz;
    vec2 fuv = vec2(
      rel.x / u_face_center_ortho.w + 0.5,
      0.5 - rel.y / u_face_center_ortho.w
    );
    if (fuv.x > 0.002 && fuv.x < 0.998 && fuv.y > 0.002 && fuv.y < 0.998) {
      // Separate horizontal yaw cone from vertical pitch tolerance so frontal face fusion holds
      // cleanly from eye-level/low-angle close-ups up to the 25\xB0 orbit elevation while fading out
      // smoothly before 3/4 views (or staying sticky across wider turns in Sticky Face Mode).
      float yaw_cos = d_local.z / max(length(d_local.xz), 1e-4);
      float pitch_w = smoothstep(-0.46, -0.20, d_local.y) * (1.0 - smoothstep(0.50, 0.72, d_local.y));
      float view_w = smoothstep(u_face_angles.x, u_face_angles.y, yaw_cos) * pitch_w;
      float surf_w = smoothstep(u_face_angles.z, u_face_angles.w, dot(n_rest, vec3(0.0, 0.0, 1.0)));
      float head_mask = smoothstep(0.25, 0.75, v_head_weight);

      vec4 eye_col = mix(
        sample_face_cell(fuv, u_face_eye_cells.x),
        sample_face_cell(fuv, u_face_eye_cells.y),
        u_face_eye_cells.z
      );
      vec4 mouth_col = mix(
        sample_face_cell(fuv, u_face_mouth_cells.x),
        sample_face_cell(fuv, u_face_mouth_cells.y),
        u_face_mouth_cells.z
      );
      float split_v = u_face_grid_split.z;
      float lower_t = smoothstep(split_v - 0.012, split_v + 0.012, fuv.y);
      vec4 face_sample = mix(eye_col, mouth_col, lower_t);

      blend_w = clamp(face_strength * view_w * surf_w * head_mask * face_sample.a, 0.0, 1.0);
      rgb = mix(rgb, face_sample.rgb, blend_w);
    }
  }

  if (debug_mode == 2) {
    rgb = mix(rgb * 0.45, vec3(0.18, 0.95, 0.55), blend_w);
  }

  frag_color = vec4(rgb, 1.0);
}
`;async function he(c,o,e){let t=new DataView(c.buffer,c.byteOffset,c.byteLength),s=8,n=0,r=0,_=0,l=0,i=[];for(;s+8<=c.byteLength;){let p=t.getUint32(s,!1),y=String.fromCharCode(c[s+4],c[s+5],c[s+6],c[s+7]),T=s+8;if(y==="IHDR")n=t.getUint32(T,!1),r=t.getUint32(T+4,!1),_=c[T+8],l=c[T+9];else if(y==="IDAT")i.push(c.subarray(T,T+p));else if(y==="IEND")break;s=T+p+4}if(n!==o||r!==e||_!==16||l!==0||typeof DecompressionStream>"u"){let p=await createImageBitmap(new Blob([c],{type:"image/png"})),y=document.createElement("canvas");y.width=o,y.height=e;let T=y.getContext("2d");T.drawImage(p,0,0,o,e),p.close();let g=T.getImageData(0,0,o,e).data,E=new Uint8Array(o*e*2);for(let w=0;w<o*e;w++)E[w*2]=g[w*4],E[w*2+1]=0;return E}let a=0;for(let p of i)a+=p.byteLength;let f=new Uint8Array(a),d=0;for(let p of i)f.set(p,d),d+=p.byteLength;let h=new DecompressionStream("deflate"),u=h.writable.getWriter();u.write(f),u.close();let m=new Uint8Array(await new Response(h.readable).arrayBuffer()),b=2,x=n*b,v=new Uint8Array(r*x);for(let p=0;p<r;p++){let y=m[p*(x+1)],T=p*(x+1)+1,g=p*x,E=(p-1)*x;for(let w=0;w<x;w++){let A=m[T+w],U=w>=b?v[g+w-b]:0,S=p>0?v[E+w]:0,M=w>=b&&p>0?v[E+w-b]:0,k=A;if(y===1)k=A+U&255;else if(y===2)k=A+S&255;else if(y===3)k=A+(U+S>>1)&255;else if(y===4){let L=U+S-M,q=Math.abs(L-U),D=Math.abs(L-S),O=Math.abs(L-M),te=q<=D&&q<=O?U:D<=O?S:M;k=A+te&255}v[g+w]=k}}return v}var ae=null;function Oe(){return ae===null&&(ae=(typeof OffscreenCanvas<"u"?new OffscreenCanvas(1,1):document.createElement("canvas")).getContext("webgl2",{premultipliedAlpha:!1,antialias:!1})||!1),ae}async function ee(c,o,e){let t=await createImageBitmap(new Blob([c],{type:"image/png"}),{premultiplyAlpha:"none",colorSpaceConversion:"none"}),s=Oe();if(s&&(!o||o===t.width)&&(!e||e===t.height)){let _=s.createTexture(),l=s.createFramebuffer();s.bindTexture(s.TEXTURE_2D,_),s.pixelStorei(s.UNPACK_PREMULTIPLY_ALPHA_WEBGL,!1),s.pixelStorei(s.UNPACK_COLORSPACE_CONVERSION_WEBGL,s.NONE),s.pixelStorei(s.UNPACK_FLIP_Y_WEBGL,!1),s.texImage2D(s.TEXTURE_2D,0,s.RGBA8,s.RGBA,s.UNSIGNED_BYTE,t),s.bindFramebuffer(s.FRAMEBUFFER,l),s.framebufferTexture2D(s.FRAMEBUFFER,s.COLOR_ATTACHMENT0,s.TEXTURE_2D,_,0);let i=s.checkFramebufferStatus(s.FRAMEBUFFER)===s.FRAMEBUFFER_COMPLETE,a=new Uint8Array(t.width*t.height*4);if(i&&s.readPixels(0,0,t.width,t.height,s.RGBA,s.UNSIGNED_BYTE,a),s.bindFramebuffer(s.FRAMEBUFFER,null),s.deleteFramebuffer(l),s.deleteTexture(_),i)return t.close(),a}let n=document.createElement("canvas");n.width=o||t.width,n.height=e||t.height;let r=n.getContext("2d",{willReadFrequently:!0});return r.clearRect(0,0,n.width,n.height),r.drawImage(t,0,0,n.width,n.height),t.close(),new Uint8Array(r.getImageData(0,0,n.width,n.height).data.buffer)}async function ie(c){let o=new Uint8Array(c);if(o.byteLength<16)throw new Error("File too short for .rvdtm");if(String.fromCharCode(...o.subarray(0,5))!=="RVDTM"||o[5]!==0||o[6]!==1||o[7]!==0)throw new Error("Invalid .rvdtm v1 magic header");let t=new DataView(c),s=t.getUint32(8,!0),n=t.getUint32(12,!0),r=JSON.parse(new TextDecoder().decode(o.subarray(16,16+s))),_=16+s,l=o.subarray(_,_+n),i=g=>l.subarray(g.offset,g.offset+g.length),a=i(r.vertices_chunk),f=i(r.indices_chunk),d=new Uint16Array(f.buffer.slice(f.byteOffset,f.byteOffset+f.byteLength)),h=r.fallback_rgb_chunk&&r.fallback_rgb_chunk.length===r.vertex_count*4?new Uint8Array(i(r.fallback_rgb_chunk)):new Uint8Array(r.vertex_count*4),u=await Promise.all(r.view_color_chunks.map(g=>ee(i(g),r.tex_width,r.tex_height))),m=await Promise.all(r.view_depth_chunks.map(g=>he(i(g),r.depth_width,r.depth_height))),b=null;if(r.face&&r.face.chunk){let g=r.face,E=await ee(i(g.chunk),g.width,g.height);b={center:g.center,ortho_scale:g.ortho_scale,split_v:g.split_v??.47,grid:g.grid||[4,2],cell_names:g.cell_names||["neutral","blink","talk_ah","talk_oh","talk_ee","smile","angry","surprised"],width:g.width,height:g.height,rgba:E}}let x=Math.min(32,r.bone_names&&r.bone_names.length>0?r.bone_names.length:14),v=r.bone_parents&&r.bone_parents.length===x?r.bone_parents:Array.from({length:x},(g,E)=>E<Z.length?Z[E]:-1),p={};for(let g of r.clips||[]){let E=i(g.chunk),w=new Float32Array(E.buffer.slice(E.byteOffset,E.byteOffset+E.byteLength)),A=x*8+(g.has_weapon?13:0);p[g.name]={name:g.name,fps:g.fps||12,looping:g.looping!==!1,frameCount:g.frame_count,boneCount:x,boneParents:v,stride:A,data:w}}let y=null;if(r.hand_slots&&r.hand_slots.parts_chunk){let g=i(r.hand_slots.parts_chunk);if(r.hand_slots.parts_format==="bin28-v1"&&r.hand_slots.parts_meta){let E=r.hand_slots.parts_meta;y={format:"bin28-v1",rgbScale:E.rgb_scale||1.5,parts:{}};for(let[w,A]of Object.entries(E.parts||{})){let U=g.subarray(A.vtx.offset,A.vtx.offset+A.vtx.length),S=g.subarray(A.idx.offset,A.idx.offset+A.idx.length);y.parts[w]={bone:A.bone,vtxBytes:new Uint8Array(U),indices:new Uint16Array(S.buffer.slice(S.byteOffset,S.byteOffset+S.byteLength))}}}else y={format:"json",parts:JSON.parse(new TextDecoder().decode(g))}}let T=a.byteLength+h.byteLength+f.byteLength+r.views.length*r.tex_width*r.tex_height*4+r.views.length*r.depth_width*r.depth_height*2+(b?b.width*b.height*4:0)+2608;return{header:r,diskBytes:c.byteLength,vramBytes:T,vertexBytes:new Uint8Array(a),fallbackBytes:h,indices:d,colorRgbas:u,depthRg8s:m,face:b,handParts:y,clips:p}}function Ee(){let c=new Float32Array(128),o=new Float32Array(128);for(let e=0;e<32;e++)c[e*4]=1;return{qr:c,qd:o}}function Fe(c,o){let e=Ee();if(!c||c.frameCount<=0)return e;let t=c.boneCount||14,s=c.boneParents||Z,n=c.frameCount,r=o*Math.max(c.fps,.001),_,l,i;if(n===1)_=l=0,i=0;else if(c.looping){let h=(r%n+n)%n;_=Math.floor(h)%n,l=(_+1)%n,i=h-Math.floor(h)}else{let h=Math.max(0,Math.min(n-1,r));_=Math.min(Math.floor(h),n-1),l=Math.min(_+1,n-1),i=h-Math.floor(h)}let a=c.data,f=_*c.stride,d=l*c.stride;for(let h=0;h<t;h++){let u=f+h*8,m=d+h*8,x=a[u]*a[m]+a[u+1]*a[m+1]+a[u+2]*a[m+2]+a[u+3]*a[m+3]<0?-1:1,v=a[u]*(1-i)+a[m]*x*i,p=a[u+1]*(1-i)+a[m+1]*x*i,y=a[u+2]*(1-i)+a[m+2]*x*i,T=a[u+3]*(1-i)+a[m+3]*x*i,g=a[u+4]*(1-i)+a[m+4]*x*i,E=a[u+5]*(1-i)+a[m+5]*x*i,w=a[u+6]*(1-i)+a[m+6]*x*i,A=a[u+7]*(1-i)+a[m+7]*x*i,U=1/Math.max(Math.hypot(v,p,y,T),1e-8),S=h*4;e.qr[S]=v*U,e.qr[S+1]=p*U,e.qr[S+2]=y*U,e.qr[S+3]=T*U,e.qd[S]=g*U,e.qd[S+1]=E*U,e.qd[S+2]=w*U,e.qd[S+3]=A*U}for(let h=0;h<t;h++){let u=s[h];if(u>=0&&u<t){let m=u*4,b=h*4;if(e.qr[m]*e.qr[b]+e.qr[m+1]*e.qr[b+1]+e.qr[m+2]*e.qr[b+2]+e.qr[m+3]*e.qr[b+3]<0)for(let v=0;v<4;v++)e.qr[b+v]=-e.qr[b+v],e.qd[b+v]=-e.qd[b+v]}}return e}function ce(c,o){return[c[0]*o[0]-c[1]*o[1]-c[2]*o[2]-c[3]*o[3],c[0]*o[1]+c[1]*o[0]+c[2]*o[3]-c[3]*o[2],c[0]*o[2]-c[1]*o[3]+c[2]*o[0]+c[3]*o[1],c[0]*o[3]+c[1]*o[2]-c[2]*o[1]+c[3]*o[0]]}function fe(c,o){let e=[c[1],c[2],c[3]],t=e[1]*o[2]-e[2]*o[1]+c[0]*o[0],s=e[2]*o[0]-e[0]*o[2]+c[0]*o[1],n=e[0]*o[1]-e[1]*o[0]+c[0]*o[2];return[o[0]+2*(e[1]*n-e[2]*s),o[1]+2*(e[2]*t-e[0]*n),o[2]+2*(e[0]*s-e[1]*t)]}function le(c,o,e){let t=c*Math.PI/360,s=o*Math.PI/360,n=e*Math.PI/360,r=[Math.cos(t),0,Math.sin(t),0],_=[Math.cos(s),Math.sin(s),0,0],l=[Math.cos(n),0,0,Math.sin(n)];return ce(ce(r,_),l)}function xe(c,o,e,t,s){let n=o*4,r=[c.qr[n],c.qr[n+1],c.qr[n+2],c.qr[n+3]],_=[c.qd[n],c.qd[n+1],c.qd[n+2],c.qd[n+3]],l=[r[1],r[2],r[3]],i=[_[1],_[2],_[3]],a=[2*(r[0]*i[0]-_[0]*l[0]+(l[1]*i[2]-l[2]*i[1])),2*(r[0]*i[1]-_[0]*l[1]+(l[2]*i[0]-l[0]*i[2])),2*(r[0]*i[2]-_[0]*l[2]+(l[0]*i[1]-l[1]*i[0]))],f=ce(t,r),d=1/Math.max(Math.hypot(...f),1e-8);f=f.map(v=>v*d);let h=[a[0]-e[0],a[1]-e[1],a[2]-e[2]],u=fe(t,h),m=[u[0]+e[0]+s[0],u[1]+e[1]+s[1],u[2]+e[2]+s[2]],b=-.5*(m[0]*f[1]+m[1]*f[2]+m[2]*f[3]),x=[.5*(m[0]*f[0]+(m[1]*f[3]-m[2]*f[2])),.5*(m[1]*f[0]+(m[2]*f[1]-m[0]*f[3])),.5*(m[2]*f[0]+(m[0]*f[2]-m[1]*f[1]))];c.qr[n]=f[0],c.qr[n+1]=f[1],c.qr[n+2]=f[2],c.qr[n+3]=f[3],c.qd[n]=b,c.qd[n+1]=x[0],c.qd[n+2]=x[1],c.qd[n+3]=x[2]}function ze(c,o,e){let t=o&&o.neck?o.neck:[0,1.42,0],s=[0,t[1]-.27,0],n=Math.sin(e*2.05),r=Math.sin(e*.95)*11+Math.sin(e*2.1)*3,_=Math.sin(e*1.45)*4.5-1.5,l=Math.sin(e*.72)*5,i=le(r*.2,_*.16+n*.8,l*.16),a=[0,.004*n,0];for(let m of[2,4,5,6,7])xe(c,m,s,i,a);let f=le(r,_,l),d=[t[0]-s[0],t[1]-s[1],t[2]-s[2]],h=fe(i,d),u=[h[0]+s[0]+a[0]-t[0],h[1]+s[1]+a[1]-t[1],h[2]+s[2]+a[2]-t[2]];xe(c,3,t,f,u)}function j(c,o,e){let t=c.createShader(o);if(c.shaderSource(t,e),c.compileShader(t),!c.getShaderParameter(t,c.COMPILE_STATUS)){let s=c.getShaderInfoLog(t);throw c.deleteShader(t),new Error("WGSL/GLSL compile error: "+s)}return t}function Ne(c,o,e,t,s){let n=c*Math.PI/180,r=o*Math.PI/180,_=Math.sin(n)*Math.cos(r),l=Math.sin(r),i=Math.cos(n)*Math.cos(r),a=Math.max(Math.hypot(_,l,i),1e-8);_/=a,l/=a,i/=a;let f=i,d=0,h=-_,u=Math.max(Math.hypot(f,h),1e-8);f/=u,h/=u;let m=l*h-i*d,b=i*f-_*h,x=_*d-l*f,v=2/(t*Math.max(s,1e-4)),p=2/Math.max(t,1e-4),y=-2/6,T=f*v,g=d*v,E=h*v,w=m*p,A=b*p,U=x*p,S=_*y,M=l*y,k=i*y,L=-(e[0]*T+e[1]*g+e[2]*E),q=-(e[0]*w+e[1]*A+e[2]*U),D=-(e[0]*S+e[1]*M+e[2]*k),O=new Float32Array([T,w,S,0,g,A,M,0,E,U,k,0,L,q,D,1]);return{vToCam:[_,l,i],mat:O}}var Ie=`#version 300 es
  precision highp float;
  layout(location = 0) in vec3 a_pos;
  layout(location = 1) in vec3 a_norm;
  layout(location = 2) in vec2 a_uv;

  uniform mat4 u_view_proj;
  uniform vec4 u_qr;
  uniform vec4 u_qd;
  uniform vec4 u_local_rot;
  uniform vec4 u_socket_scale; // xyz = rest_pos + offset, w = uniform scale

  out vec3 v_norm;
  out vec2 v_uv;

  vec3 qrot(vec4 q, vec3 v) {
    vec3 t = 2.0 * cross(q.yzw, v);
    return v + q.x * t + cross(q.yzw, t);
  }
  vec3 dq_trans(vec4 qr, vec4 qd) {
    return 2.0 * (qr.x * qd.yzw - qd.x * qr.yzw + cross(qr.yzw, qd.yzw));
  }

  void main() {
    vec3 lp = qrot(u_local_rot, a_pos * u_socket_scale.w) + u_socket_scale.xyz;
    vec3 ln = normalize(qrot(u_local_rot, a_norm));
    vec3 wp = qrot(u_qr, lp) + dq_trans(u_qr, u_qd);
    vec3 wn = normalize(qrot(u_qr, ln));
    v_norm = wn;
    v_uv = a_uv;
    gl_Position = u_view_proj * vec4(wp, 1.0);
  }`,Ge=`#version 300 es
  precision highp float;
  in vec3 v_norm;
  in vec2 v_uv;

  uniform sampler2D u_base_tex;
  uniform vec4 u_base_color;
  uniform vec3 u_cam_dir;
  uniform float u_has_tex;

  out vec4 out_color;

  void main() {
    vec4 tex = u_has_tex > 0.5 ? texture(u_base_tex, v_uv) : vec4(1.0);
    if (tex.a * u_base_color.a < 0.25) discard;
    vec3 albedo = tex.rgb * u_base_color.rgb;
    vec3 n = normalize(v_norm);
    vec3 v = normalize(u_cam_dir);
    if (dot(n, v) < 0.0) n = -n;
    vec3 l_top = normalize(vec3(0.22, 0.88, 0.42));
    vec3 l_fill = normalize(vec3(-0.45, 0.20, 0.85));
    float ndl = max(dot(n, l_top), 0.0);
    float fill = max(dot(n, l_fill), 0.0);
    float shade = 0.66 + 0.30 * ndl + 0.10 * fill;
    float spec = pow(max(dot(reflect(-l_top, n), v), 0.0), 18.0) * 0.14;
    vec3 col = clamp(albedo * shade + vec3(spec), 0.0, 1.0);
    out_color = vec4(col, 1.0);
  }`;async function je(c){let o=new DataView(c);if(o.getUint32(0,!0)!==1179937895)throw new Error("Invalid GLB magic");let e=12,t=null,s=null;for(;e+8<=c.byteLength;){let a=o.getUint32(e,!0),f=o.getUint32(e+4,!0);e+=8,f===1313821514?t=JSON.parse(new TextDecoder("utf-8").decode(new Uint8Array(c,e,a))):f===5130562&&(s=new Uint8Array(c,e,a)),e+=a+3&-4}if(!t||!s)throw new Error("GLB missing JSON or BIN chunk");let n=t.bufferViews||[],r=t.accessors||[];function _(a){let f=r[a],d=n[f.bufferView],h=(d.byteOffset||0)+(f.byteOffset||0),u={SCALAR:1,VEC2:2,VEC3:3,VEC4:4}[f.type]||1,m=f.count*u,b=d.byteStride||0,x={5121:Uint8Array,5123:Uint16Array,5125:Uint32Array,5126:Float32Array}[f.componentType];if(!x)throw new Error("Unsupported GLB componentType "+f.componentType);let v=x.BYTES_PER_ELEMENT;if(!b||b===u*v)return new x(s.buffer.slice(s.byteOffset+h,s.byteOffset+h+m*v));let p=new x(m),y=new DataView(s.buffer,s.byteOffset);for(let T=0;T<f.count;T++){let g=h+T*b;for(let E=0;E<u;E++){let w=g+E*v;p[T*u+E]=f.componentType===5126?y.getFloat32(w,!0):f.componentType===5125?y.getUint32(w,!0):f.componentType===5123?y.getUint16(w,!0):y.getUint8(w)}}return p}let l=[];for(let a of t.images||[])if(a.bufferView!=null){let f=n[a.bufferView],d=s.slice(f.byteOffset||0,(f.byteOffset||0)+f.byteLength),h=new Blob([d],{type:a.mimeType||"image/png"}),u=await createImageBitmap(h);l.push(u)}else l.push(null);let i=[];for(let a of t.meshes||[])for(let f of a.primitives||[]){if(f.attributes.POSITION==null)continue;let d=_(f.attributes.POSITION),h=d.length/3,u=f.attributes.NORMAL!=null?_(f.attributes.NORMAL):new Float32Array(h*3),m=f.attributes.TEXCOORD_0!=null?_(f.attributes.TEXCOORD_0):new Float32Array(h*2),b=f.indices!=null?_(f.indices):null;if(!b){b=new Uint32Array(h);for(let p=0;p<h;p++)b[p]=p}if(f.attributes.NORMAL==null){for(let p=0;p+2<b.length;p+=3){let y=b[p]*3,T=b[p+1]*3,g=b[p+2]*3,E=d[T]-d[y],w=d[T+1]-d[y+1],A=d[T+2]-d[y+2],U=d[g]-d[y],S=d[g+1]-d[y+1],M=d[g+2]-d[y+2],k=w*M-A*S,L=A*U-E*M,q=E*S-w*U;for(let D of[y,T,g])u[D]+=k,u[D+1]+=L,u[D+2]+=q}for(let p=0;p<h;p++){let y=Math.hypot(u[p*3],u[p*3+1],u[p*3+2])||1;u[p*3]/=y,u[p*3+1]/=y,u[p*3+2]/=y}}let x=[1,1,1,1],v=null;if(f.material!=null&&t.materials&&t.materials[f.material]){let p=t.materials[f.material].pbrMetallicRoughness||{};if(Array.isArray(p.baseColorFactor)&&p.baseColorFactor.length===4&&(x=p.baseColorFactor),p.baseColorTexture!=null&&t.textures){let y=t.textures[p.baseColorTexture.index];y&&y.source!=null&&(v=l[y.source]||null)}}i.push({pos:d,norm:u,uv:m,indices:b,baseColor:x,image:v})}return{prims:i}}var Xe=`#version 300 es
  precision highp float;
  layout(location = 0) in vec3 a_pos;
  layout(location = 1) in vec3 a_norm;
  layout(location = 2) in vec4 a_rgba;

  uniform mat4 u_view_proj;
  uniform vec4 u_qr;
  uniform vec4 u_qd;
  uniform float u_rgb_scale;

  out vec3 v_norm;
  out vec3 v_rgb;
  out float v_mat;

  vec3 qrot(vec4 q, vec3 v) {
    vec3 t = 2.0 * cross(q.yzw, v);
    return v + q.x * t + cross(q.yzw, t);
  }
  vec3 dq_trans(vec4 qr, vec4 qd) {
    return 2.0 * (qr.x * qd.yzw - qd.x * qr.yzw + cross(qr.yzw, qd.yzw));
  }

  void main() {
    vec3 wp = qrot(u_qr, a_pos) + dq_trans(u_qr, u_qd);
    vec3 wn = normalize(qrot(u_qr, a_norm));
    v_norm = wn;
    v_rgb = a_rgba.rgb * u_rgb_scale;
    v_mat = a_rgba.a * 255.0;
    gl_Position = u_view_proj * vec4(wp, 1.0);
  }`,Ve=`#version 300 es
  precision highp float;
  in vec3 v_norm;
  in vec3 v_rgb;
  in float v_mat;
  uniform vec3 u_cam_dir;
  uniform vec3 u_skin_shadow;
  uniform vec3 u_skin_mid;
  uniform vec3 u_skin_lit;
  uniform float u_metallic;
  uniform float u_is_glove;
  out vec4 out_color;

  void main() {
    vec3 n = normalize(v_norm);
    vec3 v = normalize(u_cam_dir);
    // Studio overhead key + warm side bounce matching the calibrated orbit lighting
    vec3 keyDir = normalize(vec3(0.24, 0.86, 0.44));
    vec3 fillDir = normalize(vec3(-0.52, 0.22, -0.55));
    float ndl = dot(n, keyDir) * 0.5 + 0.5;
    float fill = dot(n, fillDir) * 0.5 + 0.5;
    float ndv = clamp(abs(dot(n, v)), 0.0, 1.0);

    // Neutralize rosy nail coloration when rendering leather gloves or steel gauntlets
    float isNail = step(0.5, v_mat) * step(v_mat, 2.5);
    float luma = dot(v_rgb, vec3(0.299, 0.587, 0.114));
    vec3 detailMul = mix(v_rgb, vec3(mix(luma, 0.96, isNail)), u_is_glove);

    // 3-stop procedural painted skin gradient sampled directly from the character's orbit cutouts:
    //   shadow (painted umber/sienna) -> mid (flesh midtone) -> lit (warm gouache highlight)
    float tone = clamp(ndl * 0.78 + fill * 0.14 + (luma - 0.94) * 0.55, 0.0, 1.0);
    vec3 rampLo = mix(u_skin_shadow, u_skin_mid, smoothstep(0.14, 0.56, tone));
    vec3 rampCol = mix(rampLo, u_skin_lit, smoothstep(0.54, 0.92, tone));
    // Re-apply hue-preserving crease / flush / nail shifts around neutral luma
    vec3 chromaShift = detailMul / max(luma, 0.12);
    vec3 col = rampCol * mix(vec3(1.0), chromaShift, 0.85) * clamp(0.60 + 0.45 * luma, 0.55, 1.15);

    if (u_metallic > 0.5) {
      vec3 h = normalize(keyDir + v);
      float spec = pow(max(dot(n, h), 0.0), 22.0);
      col = mix(col, vec3(0.92, 0.95, 1.0), 0.52 * spec);
    } else if (isNail > 0.5 && u_is_glove < 0.5) {
      vec3 h = normalize(keyDir + v);
      float nspec = pow(max(dot(n, h), 0.0), 28.0);
      col += vec3(0.14, 0.12, 0.11) * nspec;
    }
    // Soft dark-umber painted edge contour matching the VDTM gouache finish
    float edge = smoothstep(0.05, 0.30, ndv);
    col = mix(u_skin_shadow * 0.65, col, edge);
    out_color = vec4(clamp(col, 0.0, 1.0), 1.0);
  }`,He={skin:null,pale:{shadow:[.48,.34,.29],mid:[.78,.61,.52],lit:[.92,.78,.69]},deep:{shadow:[.16,.09,.07],mid:[.35,.21,.15],lit:[.54,.36,.26]},leather:{shadow:[.15,.09,.06],mid:[.34,.21,.14],lit:[.52,.34,.22]},steel:{shadow:[.12,.15,.2],mid:[.28,.34,.42],lit:[.52,.6,.7]}},Y=class{constructor(o,e={}){this.canvas=o,this.onStats=e.onStats||null,this.onCameraChange=e.onCameraChange||null;let t=o.getContext("webgl2",{antialias:!0,alpha:!0,premultipliedAlpha:!1,preserveDrawingBuffer:!0});if(!t)throw new Error("WebGL2 is required for the VDTM figure in 3D Orbit");this.gl=t;let s=j(t,t.VERTEX_SHADER,qe),n=j(t,t.FRAGMENT_SHADER,Be),r=t.createProgram();if(t.attachShader(r,s),t.attachShader(r,n),t.linkProgram(r),!t.getProgramParameter(r,t.LINK_STATUS))throw new Error("Shader link failed: "+t.getProgramInfoLog(r));this.prog=r,this.u={viewProj:t.getUniformLocation(r,"u_view_proj"),camDirSharp:t.getUniformLocation(r,"u_cam_dir_sharp"),headSharpness:t.getUniformLocation(r,"u_head_sharpness"),lockBody:t.getUniformLocation(r,"u_lock_body"),trim:t.getUniformLocation(r,"u_trim"),boneQr:t.getUniformLocation(r,"u_bone_qr"),boneQd:t.getUniformLocation(r,"u_bone_qd"),assetParams:t.getUniformLocation(r,"u_asset_params"),viewDirOrtho:t.getUniformLocation(r,"u_view_dir_ortho"),viewRightLoc:t.getUniformLocation(r,"u_view_right_loc"),viewUpLoc:t.getUniformLocation(r,"u_view_up_loc"),viewUvRect:t.getUniformLocation(r,"u_view_uv_rect"),viewDepthParams:t.getUniformLocation(r,"u_view_depth_params"),faceCenterOrtho:t.getUniformLocation(r,"u_face_center_ortho"),faceGridSplit:t.getUniformLocation(r,"u_face_grid_split"),faceEyeCells:t.getUniformLocation(r,"u_face_eye_cells"),faceMouthCells:t.getUniformLocation(r,"u_face_mouth_cells"),faceAngles:t.getUniformLocation(r,"u_face_angles"),viewColors:t.getUniformLocation(r,"u_view_colors"),viewDepths:t.getUniformLocation(r,"u_view_depths"),faceAtlas:t.getUniformLocation(r,"u_face_atlas")};let _=j(t,t.VERTEX_SHADER,Xe),l=j(t,t.FRAGMENT_SHADER,Ve),i=t.createProgram();if(t.attachShader(i,_),t.attachShader(i,l),t.linkProgram(i),!t.getProgramParameter(i,t.LINK_STATUS))throw new Error("Hand part shader link failed: "+t.getProgramInfoLog(i));this.handProg=i,this.hu={viewProj:t.getUniformLocation(i,"u_view_proj"),qr:t.getUniformLocation(i,"u_qr"),qd:t.getUniformLocation(i,"u_qd"),rgbScale:t.getUniformLocation(i,"u_rgb_scale"),camDir:t.getUniformLocation(i,"u_cam_dir"),skinShadow:t.getUniformLocation(i,"u_skin_shadow"),skinMid:t.getUniformLocation(i,"u_skin_mid"),skinLit:t.getUniformLocation(i,"u_skin_lit"),metallic:t.getUniformLocation(i,"u_metallic"),isGlove:t.getUniformLocation(i,"u_is_glove")};let a=j(t,t.VERTEX_SHADER,Ie),f=j(t,t.FRAGMENT_SHADER,Ge),d=t.createProgram();if(t.attachShader(d,a),t.attachShader(d,f),t.linkProgram(d),!t.getProgramParameter(d,t.LINK_STATUS))throw new Error("Prop shader link failed: "+t.getProgramInfoLog(d));if(this.propProg=d,this.pu={viewProj:t.getUniformLocation(d,"u_view_proj"),qr:t.getUniformLocation(d,"u_qr"),qd:t.getUniformLocation(d,"u_qd"),localRot:t.getUniformLocation(d,"u_local_rot"),socketScale:t.getUniformLocation(d,"u_socket_scale"),baseTex:t.getUniformLocation(d,"u_base_tex"),baseColor:t.getUniformLocation(d,"u_base_color"),camDir:t.getUniformLocation(d,"u_cam_dir"),hasTex:t.getUniformLocation(d,"u_has_tex")},this.body=null,this.head=null,this.props={},this.camera={az:0,pitch:22,target:[0,.86,0],ortho:2.05,sharpness:10,headSharpness:800,lockBody:0,trim:1},this.pixelTexels=!1,this.bg=[34/255,38/255,46/255,1],this.anim={clip:"idle",playing:!0,speed:1,time:0,autoOrbit:!1,autoOrbitSpeed:28,dialogueMotion:!1},this.face={enabled:!0,stickyMode:!1,strength:1,eye:0,mouth:0,autoTalk:!1,viewLoDeg:17,viewHiDeg:9,normLo:.42,normHi:.72,debugMode:0},this.overlay={showBones:!1,showLabels:!0,showSockets:!0},this.hands={right:"baked",left:"baked",tintPreset:"skin",attackAutoFist:!1},this.overlayCanvas=e.overlayCanvas||null,!this.overlayCanvas&&o.parentElement){let h=document.createElement("canvas");h.className="vdtm-bone-overlay",h.style.position="absolute",h.style.inset="0",h.style.width="100%",h.style.height="100%",h.style.pointerEvents="none",h.style.zIndex="4",o.parentElement.appendChild(h),this.overlayCanvas=h,this._ownsOverlay=!0}this.overlayCtx=this.overlayCanvas?this.overlayCanvas.getContext("2d"):null,this._raf=0,this._lastMs=performance.now(),this._fpsAccum=0,this._fpsFrames=0,this.fps=60,this._bindPointerControls(),this._resize(),this._ro=new ResizeObserver(()=>this._resize()),this._ro.observe(o.parentElement||o),this._loop()}_resize(){let e=(this.canvas.parentElement||this.canvas).getBoundingClientRect(),t=Math.min(window.devicePixelRatio||1,2),s=Math.max(64,Math.round(e.width*t)),n=Math.max(64,Math.round(e.height*t));(this.canvas.width!==s||this.canvas.height!==n)&&(this.canvas.width=s,this.canvas.height=n),this.overlayCanvas&&(this.overlayCanvas.width!==s||this.overlayCanvas.height!==n)&&(this.overlayCanvas.width=s,this.overlayCanvas.height=n)}_bindPointerControls(){let o=this.canvas,e=null;o.addEventListener("contextmenu",s=>s.preventDefault()),o.addEventListener("pointerdown",s=>{o.setPointerCapture(s.pointerId);let n=s.button===1||s.button===2||s.shiftKey;e={id:s.pointerId,pan:n,x:s.clientX,y:s.clientY,az:this.camera.az,pitch:this.camera.pitch,target:[...this.camera.target]}}),o.addEventListener("pointermove",s=>{if(!e||s.pointerId!==e.id)return;let n=s.clientX-e.x,r=s.clientY-e.y;if(e.pan){let _=o.getBoundingClientRect(),l=this.camera.ortho/Math.max(_.height,1),i=this.camera.az*Math.PI/180,a=Math.cos(i),f=-Math.sin(i);this.camera.target[0]=e.target[0]-n*l*a,this.camera.target[2]=e.target[2]-n*l*f,this.camera.target[1]=e.target[1]+r*l}else this.camera.az=((e.az-n*.48)%360+360)%360,this.camera.pitch=Math.max(-25,Math.min(85,e.pitch+r*.35));this.onCameraChange&&this.onCameraChange(this.camera)});let t=s=>{if(e&&s.pointerId===e.id){try{o.releasePointerCapture(s.pointerId)}catch{}e=null}};o.addEventListener("pointerup",t),o.addEventListener("pointercancel",t),o.addEventListener("wheel",s=>{s.preventDefault();let n=Math.exp(s.deltaY*.0012);this.camera.ortho=Math.max(.24,Math.min(3.2,this.camera.ortho*n)),this.onCameraChange&&this.onCameraChange(this.camera)},{passive:!1}),o.addEventListener("dblclick",()=>this.applyPreset("full"))}_disposeGpu(o){if(!o)return;let e=this.gl;if(e.deleteVertexArray(o.vao),e.deleteBuffer(o.vbo),e.deleteBuffer(o.fbVbo),e.deleteBuffer(o.ibo),e.deleteTexture(o.colorTex),e.deleteTexture(o.depthTex),e.deleteTexture(o.faceTex),o.handPartsGpu)for(let t of Object.values(o.handPartsGpu))e.deleteVertexArray(t.vao),t.vbo&&e.deleteBuffer(t.vbo),t.vboPos&&e.deleteBuffer(t.vboPos),t.vboNorm&&e.deleteBuffer(t.vboNorm),t.vboShade&&e.deleteBuffer(t.vboShade),e.deleteBuffer(t.ibo)}_uploadParsed(o){let e=this.gl,t=o.header,s=e.createVertexArray();e.bindVertexArray(s);let n=e.createBuffer();e.bindBuffer(e.ARRAY_BUFFER,n),e.bufferData(e.ARRAY_BUFFER,o.vertexBytes,e.STATIC_DRAW),e.enableVertexAttribArray(0),e.vertexAttribPointer(0,3,e.FLOAT,!1,32,0),e.enableVertexAttribArray(1),e.vertexAttribPointer(1,3,e.FLOAT,!1,32,12),e.enableVertexAttribArray(2),e.vertexAttribIPointer(2,4,e.UNSIGNED_BYTE,32,24),e.enableVertexAttribArray(3),e.vertexAttribPointer(3,4,e.UNSIGNED_BYTE,!0,32,28);let r=e.createBuffer();e.bindBuffer(e.ARRAY_BUFFER,r),e.bufferData(e.ARRAY_BUFFER,o.fallbackBytes,e.STATIC_DRAW),e.enableVertexAttribArray(4),e.vertexAttribPointer(4,4,e.UNSIGNED_BYTE,!0,4,0);let _=e.createBuffer();e.bindBuffer(e.ELEMENT_ARRAY_BUFFER,_),e.bufferData(e.ELEMENT_ARRAY_BUFFER,o.indices,e.STATIC_DRAW),e.bindVertexArray(null);let l=t.views.length,i=e.createTexture();e.bindTexture(e.TEXTURE_2D_ARRAY,i),e.texStorage3D(e.TEXTURE_2D_ARRAY,1,e.RGBA8,t.tex_width,t.tex_height,l);for(let E=0;E<l;E++)e.texSubImage3D(e.TEXTURE_2D_ARRAY,0,0,0,E,t.tex_width,t.tex_height,1,e.RGBA,e.UNSIGNED_BYTE,o.colorRgbas[E]);let a=this.pixelTexels?e.NEAREST:e.LINEAR;e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_MIN_FILTER,a),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_MAG_FILTER,a),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_WRAP_S,e.CLAMP_TO_EDGE),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_WRAP_T,e.CLAMP_TO_EDGE);let f=e.createTexture();e.bindTexture(e.TEXTURE_2D_ARRAY,f),e.pixelStorei(e.UNPACK_ALIGNMENT,1),e.texStorage3D(e.TEXTURE_2D_ARRAY,1,e.RG8,t.depth_width,t.depth_height,l);for(let E=0;E<l;E++)e.texSubImage3D(e.TEXTURE_2D_ARRAY,0,0,0,E,t.depth_width,t.depth_height,1,e.RG,e.UNSIGNED_BYTE,o.depthRg8s[E]);e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_MIN_FILTER,e.NEAREST),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_MAG_FILTER,e.NEAREST),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_WRAP_S,e.CLAMP_TO_EDGE),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_WRAP_T,e.CLAMP_TO_EDGE);let d=e.createTexture();e.bindTexture(e.TEXTURE_2D,d);let h=o.face?o.face.width:1,u=o.face?o.face.height:1,m=o.face?o.face.rgba:new Uint8Array([0,0,0,0]);e.texImage2D(e.TEXTURE_2D,0,e.RGBA8,h,u,0,e.RGBA,e.UNSIGNED_BYTE,m),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_MIN_FILTER,a),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_MAG_FILTER,a),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_WRAP_S,e.CLAMP_TO_EDGE),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_WRAP_T,e.CLAMP_TO_EDGE);let b=new Float32Array(G*4),x=new Float32Array(G*4),v=new Float32Array(G*4),p=new Float32Array(G*4),y=new Float32Array(G*4);for(let E=0;E<Math.min(l,G);E++){let w=t.views[E],A=E*4;b[A]=w.v_to_cam[0],b[A+1]=w.v_to_cam[1],b[A+2]=w.v_to_cam[2],b[A+3]=w.ortho_scale;let U=w.location[0]*w.right[0]+w.location[1]*w.right[1]+w.location[2]*w.right[2];x[A]=w.right[0],x[A+1]=w.right[1],x[A+2]=w.right[2],x[A+3]=U;let S=w.location[0]*w.up[0]+w.location[1]*w.up[1]+w.location[2]*w.up[2];v[A]=w.up[0],v[A+1]=w.up[1],v[A+2]=w.up[2],v[A+3]=S;let M=Math.max(w.uv_max[0]-w.uv_min[0],1e-5),k=Math.max(w.uv_max[1]-w.uv_min[1],1e-5);p[A]=w.uv_min[0],p[A+1]=w.uv_min[1],p[A+2]=1/M,p[A+3]=1/k;let L=w.target[0]*w.v_to_cam[0]+w.target[1]*w.v_to_cam[1]+w.target[2]*w.v_to_cam[2];y[A]=L,y[A+1]=t.z_min,y[A+2]=t.z_max,y[A+3]=0}let T={};if(o.handParts&&o.handParts.format==="bin28-v1"){let E=o.handParts.rgbScale||1.5;for(let[w,A]of Object.entries(o.handParts.parts||{})){let U=e.createVertexArray();e.bindVertexArray(U);let S=e.createBuffer();e.bindBuffer(e.ARRAY_BUFFER,S),e.bufferData(e.ARRAY_BUFFER,A.vtxBytes,e.STATIC_DRAW),e.enableVertexAttribArray(0),e.vertexAttribPointer(0,3,e.FLOAT,!1,28,0),e.enableVertexAttribArray(1),e.vertexAttribPointer(1,3,e.FLOAT,!1,28,12),e.enableVertexAttribArray(2),e.vertexAttribPointer(2,4,e.UNSIGNED_BYTE,!0,28,24);let M=e.createBuffer();e.bindBuffer(e.ELEMENT_ARRAY_BUFFER,M),e.bufferData(e.ELEMENT_ARRAY_BUFFER,A.indices,e.STATIC_DRAW),e.bindVertexArray(null),T[w]={vao:U,vbo:S,ibo:M,count:A.indices.length,bone:A.bone,rgbScale:E}}}let g=o.face;return{parsed:o,vao:s,vbo:n,fbVbo:r,ibo:_,colorTex:i,depthTex:f,faceTex:d,handPartsGpu:T,handSlots:t.hand_slots||null,indexCount:o.indices.length,bodyOnlyIndices:t.body_only_indices,collarEndIndex:t.collar_end_index,assetParams:new Float32Array([l,t.z_min,t.z_max,.045]),viewDirOrtho:b,viewRightLoc:x,viewUpLoc:v,viewUvRect:p,viewDepthParams:y,faceCenterOrtho:g?new Float32Array([g.center[0],g.center[1],g.center[2],g.ortho_scale]):new Float32Array([0,0,0,0]),faceGridSplit:g?new Float32Array([g.grid[0],g.grid[1],g.split_v,1]):new Float32Array([1,1,.5,0])}}loadParsedBody(o){this._disposeGpu(this.body),this.body=this._uploadParsed(o);let e=o.header;this.camera.target=[...e.target],this.camera.ortho=e.ortho_scale*1.15,this.camera.pitch=e.pitch_deg,this.camera.az=0,this.camera.trim=typeof e.default_trim=="number"?e.default_trim:e.unified_body?0:1;let t=Object.keys(o.clips||{});return t.includes(this.anim.clip)||(this.anim.clip=t.includes("idle")?"idle":t[0]||"rest"),this.onCameraChange&&this.onCameraChange(this.camera),o}async loadBodyUrl(o){let e=await fetch(o);if(!e.ok)throw new Error(`HTTP ${e.status} loading ${o}`);let t=await ie(await e.arrayBuffer());this._disposeGpu(this.body),this.body=this._uploadParsed(t);let s=t.header;this.camera.target=[...s.target],this.camera.ortho=s.ortho_scale*1.15,this.camera.pitch=s.pitch_deg,this.camera.az=0,this.camera.trim=typeof s.default_trim=="number"?s.default_trim:s.unified_body?0:1;let n=Object.keys(t.clips);return n.includes(this.anim.clip)||(this.anim.clip=n.includes("idle")?"idle":n[0]||"rest"),this.onCameraChange&&this.onCameraChange(this.camera),t}async loadHeadUrl(o){if(!o)return this._disposeGpu(this.head),this.head=null,null;let e=await fetch(o);if(!e.ok)throw new Error(`HTTP ${e.status} loading head ${o}`);let t=await ie(await e.arrayBuffer());return this._disposeGpu(this.head),this.head=this._uploadParsed(t),t}async loadPropUrl(o,e,t={}){if(this.clearProp(o),!e)return null;let s=await fetch(e);if(!s.ok)throw new Error(`HTTP ${s.status} loading prop ${e}`);let n=await je(await s.arrayBuffer()),r=this.gl,_=this.pixelTexels?r.NEAREST:r.LINEAR,l=[];for(let i of n.prims){let a=r.createVertexArray();r.bindVertexArray(a);let f=r.createBuffer();r.bindBuffer(r.ARRAY_BUFFER,f),r.bufferData(r.ARRAY_BUFFER,i.pos,r.STATIC_DRAW),r.enableVertexAttribArray(0),r.vertexAttribPointer(0,3,r.FLOAT,!1,0,0);let d=r.createBuffer();r.bindBuffer(r.ARRAY_BUFFER,d),r.bufferData(r.ARRAY_BUFFER,i.norm,r.STATIC_DRAW),r.enableVertexAttribArray(1),r.vertexAttribPointer(1,3,r.FLOAT,!1,0,0);let h=r.createBuffer();r.bindBuffer(r.ARRAY_BUFFER,h),r.bufferData(r.ARRAY_BUFFER,i.uv,r.STATIC_DRAW),r.enableVertexAttribArray(2),r.vertexAttribPointer(2,2,r.FLOAT,!1,0,0);let u=r.createBuffer();r.bindBuffer(r.ELEMENT_ARRAY_BUFFER,u),r.bufferData(r.ELEMENT_ARRAY_BUFFER,i.indices,r.STATIC_DRAW),r.bindVertexArray(null);let m=null;i.image&&(m=r.createTexture(),r.bindTexture(r.TEXTURE_2D,m),r.texImage2D(r.TEXTURE_2D,0,r.RGBA8,r.RGBA,r.UNSIGNED_BYTE,i.image),r.texParameteri(r.TEXTURE_2D,r.TEXTURE_MIN_FILTER,_),r.texParameteri(r.TEXTURE_2D,r.TEXTURE_MAG_FILTER,_),r.texParameteri(r.TEXTURE_2D,r.TEXTURE_WRAP_S,r.CLAMP_TO_EDGE),r.texParameteri(r.TEXTURE_2D,r.TEXTURE_WRAP_T,r.CLAMP_TO_EDGE),r.bindTexture(r.TEXTURE_2D,null));let b=i.indices instanceof Uint32Array?r.UNSIGNED_INT:i.indices instanceof Uint16Array?r.UNSIGNED_SHORT:r.UNSIGNED_BYTE;l.push({vao:a,vboPos:f,vboNorm:d,vboUv:h,ibo:u,count:i.indices.length,idxType:b,tex:m,baseColor:i.baseColor})}return this.props[o]={url:e,meta:t||{},prims:l},this.props[o]}clearProp(o){let e=this.props[o];if(!e)return;let t=this.gl;for(let s of e.prims)t.deleteVertexArray(s.vao),t.deleteBuffer(s.vboPos),t.deleteBuffer(s.vboNorm),t.deleteBuffer(s.vboUv),t.deleteBuffer(s.ibo),s.tex&&t.deleteTexture(s.tex);delete this.props[o]}setPixelTexels(o){this.pixelTexels=!!o;let e=this.gl,t=this.pixelTexels?e.NEAREST:e.LINEAR;for(let s of[this.body,this.head])s&&(s.colorTex&&(e.bindTexture(e.TEXTURE_2D_ARRAY,s.colorTex),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_MIN_FILTER,t),e.texParameteri(e.TEXTURE_2D_ARRAY,e.TEXTURE_MAG_FILTER,t)),s.faceTex&&(e.bindTexture(e.TEXTURE_2D,s.faceTex),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_MIN_FILTER,t),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_MAG_FILTER,t)));for(let s of Object.values(this.props))for(let n of s.prims)n.tex&&(e.bindTexture(e.TEXTURE_2D,n.tex),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_MIN_FILTER,t),e.texParameteri(e.TEXTURE_2D,e.TEXTURE_MAG_FILTER,t));e.bindTexture(e.TEXTURE_2D_ARRAY,null),e.bindTexture(e.TEXTURE_2D,null)}setHeadLock(o){this.camera.headSharpness=o?800:0}setFaceSticky(o){this.face.stickyMode=!!o,this.face.stickyMode?(this.face.viewHiDeg=22,this.face.viewLoDeg=36,this.face.normLo=.24,this.face.normHi=.56):(this.face.viewHiDeg=9,this.face.viewLoDeg=17,this.face.normLo=.42,this.face.normHi=.72)}setBodyLock(o){this.camera.lockBody=o?1:0}setTrim(o){this.camera.trim=o?1:0}snapToPaintedView(){let o=this.body?this.body.parsed.header:null;if(!o||!o.views||!o.views.length)return;let e=360/o.views.length;this.camera.az=(Math.round(this.camera.az/e)*e%360+360)%360,this.camera.pitch=o.pitch_deg,this.onCameraChange&&this.onCameraChange(this.camera)}setBackgroundHex(o){if(!o||o==="transparent"){this.bg=[0,0,0,0];return}let e=o.replace("#","");this.bg=[parseInt(e.slice(0,2),16)/255,parseInt(e.slice(2,4),16)/255,parseInt(e.slice(4,6),16)/255,1]}applyPreset(o){let e=this.body?this.body.parsed.header:null,t=e?e.target:[0,.86,0],s=e?e.ortho_scale:2,n=e&&e.rest_joints&&e.rest_joints.head?e.rest_joints.head:[0,1.56,0],r=e&&e.rest_joints&&e.rest_joints.neck?e.rest_joints.neck:[0,1.42,0];if(o==="full")this.camera.az=0,this.camera.pitch=e?e.pitch_deg:25,this.camera.target=[...t],this.camera.ortho=s*1.15;else if(o==="bust")this.camera.az=0,this.camera.pitch=13,this.camera.target=[n[0],r[1]+.06,n[2]],this.camera.ortho=.56;else if(o==="face")this.camera.az=0,this.camera.pitch=11,this.camera.target=[n[0],n[1]-.03,n[2]],this.camera.ortho=.34;else if(o==="tactical")this.camera.az=35,this.camera.pitch=45,this.camera.target=[...t],this.camera.ortho=s*1.18;else if(o==="side")this.camera.az=90,this.camera.pitch=15,this.camera.target=[...t],this.camera.ortho=s*1.12;else if(o==="back")this.camera.az=180,this.camera.pitch=18,this.camera.target=[...t],this.camera.ortho=s*1.12;else if(o==="hands"){let _=e&&e.rest_joints&&e.rest_joints.l_wrist?e.rest_joints.l_wrist:[.38,.85,.04],l=e&&e.rest_joints&&e.rest_joints.r_wrist?e.rest_joints.r_wrist:[-.38,.85,.04];this.camera.az=-18,this.camera.pitch=14,this.camera.target=[.5*(_[0]+l[0]),.5*(_[1]+l[1])-.04,.5*(_[2]+l[2])],this.camera.ortho=.98}this.onCameraChange&&this.onCameraChange(this.camera)}_drawAssetSlice(o,e,t){if(t<=0)return;let s=this.gl;s.uniform4fv(this.u.assetParams,o.assetParams),s.uniform4fv(this.u.viewDirOrtho,o.viewDirOrtho),s.uniform4fv(this.u.viewRightLoc,o.viewRightLoc),s.uniform4fv(this.u.viewUpLoc,o.viewUpLoc),s.uniform4fv(this.u.viewUvRect,o.viewUvRect),s.uniform4fv(this.u.viewDepthParams,o.viewDepthParams),s.uniform4fv(this.u.faceCenterOrtho,o.faceCenterOrtho),s.uniform4fv(this.u.faceGridSplit,o.faceGridSplit),s.activeTexture(s.TEXTURE0),s.bindTexture(s.TEXTURE_2D_ARRAY,o.colorTex),s.uniform1i(this.u.viewColors,0),s.activeTexture(s.TEXTURE1),s.bindTexture(s.TEXTURE_2D_ARRAY,o.depthTex),s.uniform1i(this.u.viewDepths,1),s.activeTexture(s.TEXTURE2),s.bindTexture(s.TEXTURE_2D,o.faceTex),s.uniform1i(this.u.faceAtlas,2),s.bindVertexArray(o.vao),s.drawElements(s.TRIANGLES,t,s.UNSIGNED_SHORT,e*2),s.bindVertexArray(null)}_stepAutoTalk(o){let e=o%8,t=0,s=0,n=!1;e<2?(t=0,s=0,n=e>.25&&e<1.75):e<4.2?(t=5,s=5,n=e>2.2&&e<3.6):e<5.7?(t=7,s=7,n=e>4.65&&e<5.45):e<7.2?(t=6,s=6,n=e>5.85&&e<6.85):(t=5,s=5,n=!1);let _=(o+.6)%2.4<.13&&t!==7?1:t,l=[2,4,3,2,0,4,2,3,4,2,3,0],i=n?l[Math.floor(o*7.8)%l.length]:s;return{eye:_,mouth:i}}_drawHandPart(o,e,t,s){if(!o.handPartsGpu||!o.handPartsGpu[e])return;let n=o.handPartsGpu[e],r=this.gl,l=Math.max(0,Math.min(31,n.bone||0))*4,i=He[this.hands.tintPreset],a=this.head&&this.head.handSlots&&this.head.handSlots.skin_palette?this.head.handSlots.skin_palette:null,f=o.handSlots&&o.handSlots.skin_palette?o.handSlots.skin_palette:null,d=a||f,h=this.head&&this.head.handSlots&&this.head.handSlots.skin_tint?this.head.handSlots.skin_tint:o.handSlots&&o.handSlots.skin_tint?o.handSlots.skin_tint:[.62,.41,.32],u=i||d||{shadow:[h[0]*.56,h[1]*.47,h[2]*.45],mid:h,lit:[Math.min(.96,h[0]*1.24),Math.min(.96,h[1]*1.19),Math.min(.96,h[2]*1.14)]};r.useProgram(this.handProg),r.uniformMatrix4fv(this.hu.viewProj,!1,s.mat),r.uniform4f(this.hu.qr,t.qr[l],t.qr[l+1],t.qr[l+2],t.qr[l+3]),r.uniform4f(this.hu.qd,t.qd[l],t.qd[l+1],t.qd[l+2],t.qd[l+3]),r.uniform1f(this.hu.rgbScale,n.rgbScale||1.5),r.uniform3f(this.hu.camDir,s.vToCam[0],s.vToCam[1],s.vToCam[2]),r.uniform3f(this.hu.skinShadow,u.shadow[0],u.shadow[1],u.shadow[2]),r.uniform3f(this.hu.skinMid,u.mid[0],u.mid[1],u.mid[2]),r.uniform3f(this.hu.skinLit,u.lit[0],u.lit[1],u.lit[2]),r.uniform1f(this.hu.metallic,this.hands.tintPreset==="steel"?1:0),r.uniform1f(this.hu.isGlove,this.hands.tintPreset==="leather"||this.hands.tintPreset==="steel"?1:0),r.bindVertexArray(n.vao),r.drawElements(r.TRIANGLES,n.count,r.UNSIGNED_SHORT,0),r.bindVertexArray(null),r.useProgram(this.prog)}_activeHandModes(o){let e=this.hands.right||"baked",t=this.hands.left||"baked";if(this.head&&this.hands.tintPreset==="skin"&&(e==="baked"&&(e="open"),t==="baked"&&(t="open")),this.props.weapon_r&&(e==="baked"||e==="open")&&(e=this.props.weapon_r.meta&&this.props.weapon_r.meta.hand_pose||"fist"),this.props.weapon_l&&(t==="baked"||t==="open")&&(t=this.props.weapon_l.meta&&this.props.weapon_l.meta.hand_pose||"fist"),this.hands.attackAutoFist&&o&&this.anim.clip==="attack"){let s=o.frameCount/Math.max(o.fps,1),n=s>0?(this.anim.time%s+s)%s/s:0,r=n>=.14&&n<=.72;this.props.weapon_r||(e=r?"fist":e),this.props.weapon_l||(t=r?"fist":t)}return{right:e,left:t}}_resolveSocket(o){let e=o==="head_attach"&&this.head?this.head:this.body;if(!e||!e.parsed||!e.parsed.header)return null;let t=e.parsed.header,n=(Array.isArray(t.sockets)?t.sockets:[]).find(l=>l.name===o);if(n)return n;let r=t.rest_joints||{},_=t.bones||[];if(o==="shoulder_r"&&r.r_shoulder)return{name:o,bone_index:Math.max(0,_.indexOf("upperarm_r")),rest_pos:r.r_shoulder};if(o==="shoulder_l"&&r.l_shoulder)return{name:o,bone_index:Math.max(0,_.indexOf("upperarm_l")),rest_pos:r.l_shoulder};if(o==="back_attach"&&r.neck&&r.r_hip&&r.l_hip){let l=.5*(r.r_hip[0]+r.l_hip[0]),i=.5*(r.r_hip[1]+r.l_hip[1])+.72*(r.neck[1]-.5*(r.r_hip[1]+r.l_hip[1])),a=.5*(r.r_hip[2]+r.l_hip[2])-.115;return{name:o,bone_index:Math.max(0,_.indexOf("spine2")),rest_pos:[l,i,a]}}return null}_buildAlignedHeadBones(o){if(!this.head||!this.body)return o;let e=this.body.parsed&&this.body.parsed.header&&this.body.parsed.header.rest_joints&&this.body.parsed.header.rest_joints.neck,t=this.head.parsed&&this.head.parsed.header&&this.head.parsed.header.rest_joints&&this.head.parsed.header.rest_joints.neck;if(!e||!t)return o;let s=3,n=this._dqTransformPoint(o,s,e),r=this._dqTransformPoint(o,s,t),_=[n[0]-r[0],n[1]-r[1]-.008,n[2]-r[2]];if(Math.hypot(_[0],_[1],_[2])<1e-5)return o;let l=new Float32Array(o.qr),i=new Float32Array(o.qd);for(let a=0;a<32;a++){let f=a*4,d=l[f],h=l[f+1],u=l[f+2],m=l[f+3];i[f]+=.5*(-_[0]*h-_[1]*u-_[2]*m),i[f+1]+=.5*(_[0]*d+_[1]*m-_[2]*u),i[f+2]+=.5*(-_[0]*m+_[1]*d+_[2]*h),i[f+3]+=.5*(_[0]*u-_[1]*h+_[2]*d)}return{qr:l,qd:i}}_drawProps(o,e,t){let s=Object.entries(this.props);if(!s.length)return;let n=this.gl;n.useProgram(this.propProg),n.uniformMatrix4fv(this.pu.viewProj,!1,t.mat),n.uniform3f(this.pu.camDir,t.vToCam[0],t.vToCam[1],t.vToCam[2]),n.disable(n.CULL_FACE);for(let[r,_]of s){let l=this._resolveSocket(r);if(!l||!l.rest_pos)continue;let i=r==="head_attach"&&this.head?e:o,f=Math.max(0,Math.min(31,l.bone_index||0))*4,d=_.meta||{},h=Array.isArray(d.offset)&&d.offset.length===3?d.offset:[0,0,0],u=Array.isArray(d.rot_deg)&&d.rot_deg.length===3?d.rot_deg:[0,0,0],m=typeof d.scale=="number"&&d.scale>0?d.scale:1,b=le(u[1],u[0],u[2]);n.uniform4f(this.pu.qr,i.qr[f],i.qr[f+1],i.qr[f+2],i.qr[f+3]),n.uniform4f(this.pu.qd,i.qd[f],i.qd[f+1],i.qd[f+2],i.qd[f+3]),n.uniform4f(this.pu.localRot,b[0],b[1],b[2],b[3]),n.uniform4f(this.pu.socketScale,l.rest_pos[0]+h[0],l.rest_pos[1]+h[1],l.rest_pos[2]+h[2],m);for(let x of _.prims)n.uniform4f(this.pu.baseColor,x.baseColor[0],x.baseColor[1],x.baseColor[2],x.baseColor[3]),x.tex?(n.activeTexture(n.TEXTURE0),n.bindTexture(n.TEXTURE_2D,x.tex),n.uniform1i(this.pu.baseTex,0),n.uniform1f(this.pu.hasTex,1)):n.uniform1f(this.pu.hasTex,0),n.bindVertexArray(x.vao),n.drawElements(n.TRIANGLES,x.count,x.idxType,0),n.bindVertexArray(null)}n.enable(n.CULL_FACE),n.useProgram(this.prog)}_drawBodyWithHands(o,e,t){let s=o.handSlots;if(!s||t.right==="baked"&&t.left==="baked"){this._drawAssetSlice(o,0,e);return}this._drawAssetSlice(o,0,s.body_core_end),t.right==="baked"&&s.hand_r_count>0&&this._drawAssetSlice(o,s.hand_r_start,s.hand_r_count),t.left==="baked"&&s.hand_l_count>0&&this._drawAssetSlice(o,s.hand_l_start,s.hand_l_count),e>o.bodyOnlyIndices&&this._drawAssetSlice(o,o.bodyOnlyIndices,e-o.bodyOnlyIndices)}_render(o){let e=this.gl;if(e.viewport(0,0,this.canvas.width,this.canvas.height),e.clearColor(this.bg[0],this.bg[1],this.bg[2],this.bg[3]),e.clearDepth(1),e.clear(e.COLOR_BUFFER_BIT|e.DEPTH_BUFFER_BIT),!this.body)return;this.anim.playing&&(this.anim.time+=o*this.anim.speed),this.anim.autoOrbit&&(this.camera.az=(this.camera.az+o*this.anim.autoOrbitSpeed)%360);let t=this.anim.clip&&this.anim.clip!=="rest"?this.body.parsed.clips[this.anim.clip]:null,s=t?Fe(t,this.anim.time):Ee();this.anim.dialogueMotion&&ze(s,this.body.parsed.header.rest_joints,this.anim.time);let n=this.face.eye,r=this.face.mouth;if(this.face.autoTalk){let f=this._stepAutoTalk(this.anim.time);n=f.eye,r=f.mouth}let _=this.canvas.width/Math.max(this.canvas.height,1),l=Ne(this.camera.az,this.camera.pitch,this.camera.target,this.camera.ortho,_);e.enable(e.DEPTH_TEST),e.depthFunc(e.LEQUAL),e.enable(e.CULL_FACE),e.cullFace(e.BACK),e.frontFace(e.CCW),e.useProgram(this.prog),e.uniformMatrix4fv(this.u.viewProj,!1,l.mat),e.uniform4f(this.u.camDirSharp,l.vToCam[0],l.vToCam[1],l.vToCam[2],this.camera.sharpness),e.uniform1f(this.u.headSharpness,this.camera.headSharpness),e.uniform1f(this.u.lockBody,this.camera.headSharpness>0?this.camera.lockBody:0),e.uniform1f(this.u.trim,this.camera.trim),e.uniform4fv(this.u.boneQr,s.qr),e.uniform4fv(this.u.boneQd,s.qd),e.uniform4f(this.u.faceEyeCells,n,n,0,this.face.enabled?this.face.strength:0),e.uniform4f(this.u.faceMouthCells,r,r,0,this.face.debugMode),e.uniform4f(this.u.faceAngles,Math.cos(this.face.viewLoDeg*Math.PI/180),Math.cos(this.face.viewHiDeg*Math.PI/180),this.face.normLo,this.face.normHi);let i=this._activeHandModes(t),a=this.head?this._buildAlignedHeadBones(s):s;this.head?(this._drawBodyWithHands(this.body,this.body.bodyOnlyIndices,i),e.uniform4fv(this.u.boneQr,a.qr),e.uniform4fv(this.u.boneQd,a.qd),this._drawAssetSlice(this.head,this.head.bodyOnlyIndices,this.head.indexCount-this.head.bodyOnlyIndices),e.uniform4fv(this.u.boneQr,s.qr),e.uniform4fv(this.u.boneQd,s.qd)):this._drawBodyWithHands(this.body,this.body.indexCount,i),(i.right==="fist"||i.right==="open")&&this._drawHandPart(this.body,`${i.right}_r`,s,l),(i.left==="fist"||i.left==="open")&&this._drawHandPart(this.body,`${i.left}_l`,s,l),this._drawProps(s,a,l),this._renderBoneOverlay(s,l)}_dqTransformPoint(o,e,t){let s=e*4,n=[o.qr[s],o.qr[s+1],o.qr[s+2],o.qr[s+3]],r=[o.qd[s],o.qd[s+1],o.qd[s+2],o.qd[s+3]],_=[n[1],n[2],n[3]],l=[r[1],r[2],r[3]],i=[2*(n[0]*l[0]-r[0]*_[0]+(_[1]*l[2]-_[2]*l[1])),2*(n[0]*l[1]-r[0]*_[1]+(_[2]*l[0]-_[0]*l[2])),2*(n[0]*l[2]-r[0]*_[2]+(_[0]*l[1]-_[1]*l[0]))],a=fe(n,t);return[a[0]+i[0],a[1]+i[1],a[2]+i[2]]}_projectPoint(o,e,t,s){let n=e[0],r=e[1],_=e[2],l=o[0]*n+o[4]*r+o[8]*_+o[12],i=o[1]*n+o[5]*r+o[9]*_+o[13],a=o[3]*n+o[7]*r+o[11]*_+o[15],f=Math.abs(a)>1e-6?1/a:1;return[(l*f*.5+.5)*t,(.5-i*f*.5)*s]}_boneColor(o){let e=(o||"").toLowerCase();return e.includes("cloth")||e.includes("cape")||e.includes("skirt")||e.includes("beard")||e.includes("robe")?"#f472b6":e.includes("wing")?"#a78bfa":e==="head"||e==="neck"||e==="jaw"?"#facc15":e.endsWith("_l")||e.startsWith("l_")?"#4ade80":e.endsWith("_r")||e.startsWith("r_")?"#fb923c":"#38bdf8"}_renderBoneOverlay(o,e){let t=this.overlayCtx;if(!t||!this.overlayCanvas)return;let s=this.overlayCanvas.width,n=this.overlayCanvas.height;if(t.clearRect(0,0,s,n),!this.overlay.showBones||!this.body)return;let r=this.body.parsed.header,_=r.bone_names&&r.bone_names.length?r.bone_names:[],l=r.bone_parents&&r.bone_parents.length===_.length?r.bone_parents:Z,i=r.bone_rest_pivots||[],a=r.rest_joints||{},f=Math.min(_.length,i.length,32);if(f===0)return;let d=Math.min(window.devicePixelRatio||1,2),h=new Array(f),u=new Array(f);for(let v=0;v<f;v++)h[v]=this._dqTransformPoint(o,v,i[v]),u[v]=this._projectPoint(e.mat,h[v],s,n);let m=(v,p,y,T)=>{t.save(),t.lineCap="round",T&&t.setLineDash([5*d,4*d]),t.strokeStyle="rgba(10, 14, 22, 0.85)",t.lineWidth=4.5*d,t.beginPath(),t.moveTo(v[0],v[1]),t.lineTo(p[0],p[1]),t.stroke(),t.strokeStyle=y,t.lineWidth=2.2*d,t.beginPath(),t.moveTo(v[0],v[1]),t.lineTo(p[0],p[1]),t.stroke(),t.restore()},b=new Uint8Array(f);for(let v=0;v<f;v++){let p=l[v];p>=0&&p<f&&(b[p]=1,m(u[p],u[v],this._boneColor(_[v]),!1))}let x=[];for(let v=0;v<f;v++){let p=_[v],y=null;if(p==="head"&&a.head&&a.neck?y=[a.head[0]+.55*(a.head[0]-a.neck[0]),a.head[1]+.55*(a.head[1]-a.neck[1]),a.head[2]+.55*(a.head[2]-a.neck[2])]:p==="forearm_l"&&a.l_wrist?y=a.l_wrist:p==="forearm_r"&&a.r_wrist?y=a.r_wrist:p==="foot_l"&&a.l_toe?y=a.l_toe:p==="foot_r"&&a.r_toe&&(y=a.r_toe),y){let T=this._dqTransformPoint(o,v,y),g=this._projectPoint(e.mat,T,s,n);m(u[v],g,this._boneColor(p),!1),x.push({pos:g,color:this._boneColor(p)})}}for(let v=0;v<f;v++){let[p,y]=u[v],T=this._boneColor(_[v]);t.beginPath(),t.arc(p,y,4.2*d,0,Math.PI*2),t.fillStyle="rgba(10, 14, 22, 0.92)",t.fill(),t.beginPath(),t.arc(p,y,2.7*d,0,Math.PI*2),t.fillStyle=T,t.fill()}for(let v of x)t.beginPath(),t.arc(v.pos[0],v.pos[1],2.4*d,0,Math.PI*2),t.fillStyle=v.color,t.fill();if(this.overlay.showSockets&&Array.isArray(r.sockets))for(let v of r.sockets){let p=v.bone_index;if(p<0||p>=f||!v.rest_pos)continue;let y=this._dqTransformPoint(o,p,v.rest_pos),[T,g]=this._projectPoint(e.mat,y,s,n),E=5.5*d;t.save(),t.strokeStyle="rgba(10, 14, 22, 0.9)",t.lineWidth=3.2*d,t.beginPath(),t.moveTo(T,g-E),t.lineTo(T+E,g),t.lineTo(T,g+E),t.lineTo(T-E,g),t.closePath(),t.stroke(),t.strokeStyle="#f87171",t.lineWidth=1.8*d,t.stroke(),this.overlay.showLabels&&this._drawTag(t,T+8*d,g-6*d,`\u25C6 ${v.name}`,"#fca5a5",d),t.restore()}if(this.overlay.showLabels)for(let v=0;v<f;v++){let[p,y]=u[v],T=_[v],g=T.endsWith("_r")||T.startsWith("r_")?-8*d:8*d,E=g<0;this._drawTag(t,p+g,y,T,this._boneColor(T),d,E)}}_drawTag(o,e,t,s,n,r,_=!1){o.save(),o.font=`600 ${Math.round(10.5*r)}px ui-monospace, SFMono-Regular, Menlo, monospace`;let l=o.measureText(s).width,i=4*r,a=14*r,f=_?e-l-i*2:e,d=t-a*.5;o.fillStyle="rgba(12, 16, 24, 0.78)",o.fillRect(f,d,l+i*2,a),o.fillStyle=n,o.textBaseline="middle",o.fillText(s,f+i,t+.5*r),o.restore()}_loop(){let o=performance.now(),e=Math.min((o-this._lastMs)/1e3,.1);this._lastMs=o,this._render(e),this._fpsAccum+=e,this._fpsFrames+=1,this._fpsAccum>=.4&&(this.fps=Math.round(this._fpsFrames/this._fpsAccum),this._fpsAccum=0,this._fpsFrames=0,this.onStats&&this.onStats({fps:this.fps,camera:this.camera,anim:this.anim})),this._raf=requestAnimationFrame(()=>this._loop())}destroy(){cancelAnimationFrame(this._raf),this._ro.disconnect(),this._disposeGpu(this.body),this._disposeGpu(this.head),this._ownsOverlay&&this.overlayCanvas&&this.overlayCanvas.parentElement&&this.overlayCanvas.parentElement.removeChild(this.overlayCanvas)}};var at=new Uint8Array([82,86,68,84,77,0,1,0]);function X(c,o){try{return new URL(c,o).href}catch{let e=o.lastIndexOf("/");return e>=0?`${o.slice(0,e+1)}${c}`:c}}function Te(c,o){if(c.format!=="rvdtm-engine-v1")throw new Error(`Unsupported Engine VDTM format: ${String(c.format)}`);let e={};for(let[t,s]of Object.entries(c.wardrobe??{})){e[t]={};for(let[n,r]of Object.entries(s))e[t][n]=X(r,o)}return{manifest:c,baseUrl:o,meshUrl:X(c.mesh,o),colorUrl:X(c.color,o),depthUrl:X(c.depth,o),fallbackUrl:c.fallback?X(c.fallback,o):void 0,faceUrl:c.face?X(c.face,o):void 0,wardrobe:e}}function Re(c){let o=new DataView(c);if(c.byteLength<20)throw new Error("Buffer too small for GLB header");if(o.getUint32(0,!0)!==1179937895)throw new Error("Invalid GLB magic header");let t=o.getUint32(4,!0),s=o.getUint32(8,!0);if(s>c.byteLength)throw new Error(`Truncated GLB: header declares ${s} bytes, buffer has ${c.byteLength}`);let n=12,r=null,_=new Uint8Array(0);for(;n+8<=s;){let l=o.getUint32(n,!0),i=o.getUint32(n+4,!0),a=n+8,f=a+l;if(f>c.byteLength)throw new Error("GLB chunk extends beyond buffer");if(i===1313821514){let d=new TextDecoder().decode(new Uint8Array(c,a,l));r=JSON.parse(d)}else i===5130562&&(_=new Uint8Array(c,a,l));n=f}if(!r)throw new Error("GLB missing JSON chunk");return{version:t,json:r,bin:_}}var Ae={SCALAR:1,VEC2:2,VEC3:3,VEC4:4,MAT2:4,MAT3:9,MAT4:16};function Se(c){switch(c){case 5120:case 5121:return 1;case 5122:case 5123:return 2;case 5125:case 5126:return 4;default:throw new Error(`Unsupported glTF componentType: ${c}`)}}function W(c,o){let e=c.json.accessors?.[o];if(!e)throw new Error(`Missing accessor ${o}`);if(e.bufferView===void 0)return new Float32Array(e.count*Ae[e.type]);let t=c.json.bufferViews?.[e.bufferView];if(!t)throw new Error(`Missing bufferView ${e.bufferView}`);let s=Ae[e.type],n=Se(e.componentType),r=s*n,_=t.byteStride&&t.byteStride>0?t.byteStride:r,l=c.bin.byteOffset+(t.byteOffset??0)+(e.byteOffset??0),i=new DataView(c.bin.buffer),a=new Float32Array(e.count*s),f=!!e.normalized;for(let d=0;d<e.count;d++){let h=l+d*_;for(let u=0;u<s;u++){let m=h+u*n,b=0;switch(e.componentType){case 5126:b=i.getFloat32(m,!0);break;case 5121:b=i.getUint8(m),f&&(b/=255);break;case 5120:b=i.getInt8(m),f&&(b=Math.max(b/127,-1));break;case 5123:b=i.getUint16(m,!0),f&&(b/=65535);break;case 5122:b=i.getInt16(m,!0),f&&(b=Math.max(b/32767,-1));break;case 5125:b=i.getUint32(m,!0);break}a[d*s+u]=b}}return a}function Ue(c,o){let e=c.json.accessors?.[o];if(!e||e.bufferView===void 0)throw new Error(`Missing index accessor ${o}`);let t=c.json.bufferViews?.[e.bufferView];if(!t)throw new Error(`Missing bufferView ${e.bufferView}`);let s=Se(e.componentType),n=t.byteStride&&t.byteStride>0?t.byteStride:s,r=c.bin.byteOffset+(t.byteOffset??0)+(e.byteOffset??0),_=new DataView(c.bin.buffer),l=new Uint32Array(e.count);for(let i=0;i<e.count;i++){let a=r+i*n;if(e.componentType===5121)l[i]=_.getUint8(a);else if(e.componentType===5123)l[i]=_.getUint16(a,!0);else if(e.componentType===5125)l[i]=_.getUint32(a,!0);else throw new Error(`Invalid index componentType ${e.componentType}`)}return l}function Ce(c,o,e,t,s,n,r){let _=Math.floor(o/t),l=Math.floor(e/s),i=[];for(let a=0;a<n;a++){let f=a%t,d=Math.floor(a/t),h=new Uint8Array(_*l*r);for(let u=0;u<l;u++){let m=((d*l+u)*o+f*_)*r,b=u*_*r;h.set(c.subarray(m,m+_*r),b)}i.push(h)}return{tiles:i,tileW:_,tileH:l}}function Pe(c){if(c.byteLength<24)throw new Error("PNG buffer too short");let o=new DataView(c.buffer,c.byteOffset,c.byteLength);return[o.getUint32(16,!1),o.getUint32(20,!1)]}async function Me(c){let o=await fetch(c);if(!o.ok)throw new Error(`HTTP ${o.status} loading ${c}`);let e=await o.json(),t=Te(e,new URL(c,globalThis.location?.href??"http://localhost/").href),[s,n,r]=await Promise.all([fetch(t.meshUrl),fetch(t.colorUrl),fetch(t.depthUrl)]);if(!s.ok)throw new Error(`HTTP ${s.status} loading ${t.meshUrl}`);if(!n.ok)throw new Error(`HTTP ${n.status} loading ${t.colorUrl}`);if(!r.ok)throw new Error(`HTTP ${r.status} loading ${t.depthUrl}`);let[_,l,i]=await Promise.all([s.arrayBuffer(),n.arrayBuffer(),r.arrayBuffer()]),a=Re(_),f=(a.json.meshes??[]).flatMap(R=>R.primitives);if(!f.length)throw new Error("rvdtm-engine-v1 GLB contains no primitives");let d=0,h=0,u=f.map(R=>{let C=W(a,R.attributes.POSITION),P=C.length/3,F=R.attributes.NORMAL!==void 0?W(a,R.attributes.NORMAL):new Float32Array(P*3),z=R.attributes.JOINTS_0!==void 0?W(a,R.attributes.JOINTS_0):new Float32Array(P*4),B=R.attributes.WEIGHTS_0!==void 0?W(a,R.attributes.WEIGHTS_0):new Float32Array(P*4),I=R.indices!==void 0?Ue(a,R.indices):Uint32Array.from({length:P},($,se)=>se),V=d;return d+=P,h+=I.length,{pos:C,norm:F,joints:z,weights:B,idx:I,count:P,baseVertex:V}}),m=new Uint8Array(d*32),b=new DataView(m.buffer),x=new Uint16Array(h),v=0,p=0;for(let R of u){for(let C=0;C<R.count;C++){let P=p*32;b.setFloat32(P+0,R.pos[C*3+0],!0),b.setFloat32(P+4,R.pos[C*3+1],!0),b.setFloat32(P+8,R.pos[C*3+2],!0);let F=R.norm[C*3+0]||0,z=R.norm[C*3+1]||0,B=R.norm[C*3+2]||1;b.setFloat32(P+12,F,!0),b.setFloat32(P+16,z,!0),b.setFloat32(P+20,B,!0);let I=Math.min(31,Math.max(0,Math.round(R.joints[C*4+0]??0))),V=Math.min(31,Math.max(0,Math.round(R.joints[C*4+1]??0))),$=Math.min(31,Math.max(0,Math.round(R.joints[C*4+2]??0))),se=Math.min(31,Math.max(0,Math.round(R.joints[C*4+3]??0)));m[P+24]=I,m[P+25]=V,m[P+26]=$,m[P+27]=se;let be=R.weights[C*4+0]??1,ge=R.weights[C*4+1]??0,we=R.weights[C*4+2]??0,ye=R.weights[C*4+3]??0,K=be+ge+we+ye||1;m[P+28]=Math.round(be/K*255),m[P+29]=Math.round(ge/K*255),m[P+30]=Math.round(we/K*255),m[P+31]=Math.round(ye/K*255),p++}for(let C=0;C<R.idx.length;C++)x[v++]=R.baseVertex+R.idx[C]}let y=new Uint8Array(l),T=new Uint8Array(i),[g,E]=Pe(y),[w,A]=Pe(T),[U,S]=await Promise.all([ee(y,g,E),he(T,w,A)]),[M,k]=e.grid,L=e.views,{tiles:q,tileW:D,tileH:O}=Ce(U,g,E,M,k,L,4),{tiles:te,tileW:de,tileH:ue}=Ce(S,w,A,M,k,L,2),me=e.pitch_deg*Math.PI/180,oe=Math.cos(me),re=Math.sin(me),pe=[];for(let R=0;R<L;R++){let C=e.yaw0_deg+R*e.yaw_step_deg,P=C*Math.PI/180,F=Math.sin(P),z=Math.cos(P),B=[F*oe,re,z*oe],I=[z,0,-F],V=[-F*re,oe,-z*re],$=[e.target[0]+B[0]*3,e.target[1]+B[1]*3,e.target[2]+B[2]*3];pe.push({azimuth_deg:C,pitch_deg:e.pitch_deg,v_to_cam:B,right:I,up:V,location:$,target:e.target,ortho_scale:e.ortho_scale,uv_min:e.uv_min,uv_max:e.uv_max})}let ve=(a.json.skins?.[0]?.joints??[]).map(R=>a.json.nodes?.[R]?.name||`bone_${R}`),N=new Uint8Array(d*4);for(let R=0;R<d;R++)N[R*4+0]=128,N[R*4+1]=128,N[R*4+2]=128,N[R*4+3]=255;return{header:{name:c.split("/").pop()?.replace(/\.vdtm$/i,"")||"vdtm",vertex_count:d,index_count:h,body_only_indices:h,collar_end_index:h,tex_width:D,tex_height:O,depth_width:de,depth_height:ue,z_min:e.z_min,z_max:e.z_max,target:e.target,ortho_scale:e.ortho_scale,pitch_deg:e.pitch_deg,bbox_min:e.bbox_min,bbox_max:e.bbox_max,bone_names:ve.length?ve:void 0,unified_body:!0,views:pe},diskBytes:_.byteLength+l.byteLength+i.byteLength,vramBytes:m.byteLength+N.byteLength+x.byteLength+L*D*O*4+L*de*ue*2,vertexBytes:m,fallbackBytes:N,indices:x,colorRgbas:q,depthRg8s:te,face:null,handParts:null,clips:{},wardrobe:t.wardrobe}}function Ye(c){let o=c.split("?")[0].split("#")[0].toLowerCase();return o.endsWith(".vdtm")||o.endsWith(".vdtm.json")}function ke(c,o={}){let e=document.createElement("div");e.style.position="relative",e.style.width="100%",e.style.height="100%";let t=document.createElement("canvas");t.style.width="100%",t.style.height="100%",t.style.display="block",e.appendChild(t),c.replaceChildren(e);let s=new Set,n=new Q,r=!1,_=!1,l=[],i=h=>({azimuthDeg:h.az,pitchDeg:h.pitch,distance:Math.max(.2,h.ortho*1.45),target:[h.target[0],h.target[1],h.target[2]],projection:"ortho",orthoHeight:h.ortho}),a=new Y(t,{onCameraChange:h=>{if(_)return;let u=i(h);for(let m of s)m(u)}});a.overlay.showBones=!!o.showBones,a.pixelTexels=!!o.pixelTexels,a.anim.autoOrbit=!!o.autoOrbit;let f=h=>{_=!0;try{typeof h.azimuthDeg=="number"&&(a.camera.az=h.azimuthDeg),typeof h.pitchDeg=="number"&&(a.camera.pitch=Math.max(-85,Math.min(85,h.pitchDeg))),h.target&&(a.camera.target=[h.target[0],h.target[1],h.target[2]]),typeof h.orthoHeight=="number"&&h.orthoHeight>0?a.camera.ortho=h.orthoHeight:typeof h.distance=="number"&&h.distance>0&&(a.camera.ortho=h.distance/1.45)}finally{_=!1}},d=async h=>{let u=n.next();try{let m,b;if(Ye(h)){if(b="rvdtm-engine-v1",m=await Me(h),!n.isCurrent(u)||r)return;a.loadParsedBody(m)}else if(b="rvdtm",m=await a.loadBodyUrl(h),!n.isCurrent(u)||r)return;if(o.clip&&(a.anim.clip=o.clip),o.cameraPreset){let v=J[o.cameraPreset];v&&f(v)}let x=m.header??{};l=Object.keys(m.clips??{}),o.onLoad?.({name:x.name||h.split("/").pop()||"vdtm",format:b,clips:l,bones:x.bone_names?.length??14,vramBytes:Number(m.vramBytes??0),hasFace:!!m.face})}catch(m){if(!n.isCurrent(u)||r)return;let b=m instanceof Error?m:new Error(String(m));throw o.onError?.(b),b}};return o.src&&d(o.src),o.headSrc&&a.loadHeadUrl(o.headSrc),{engine:a,load:d,async loadHead(h){await a.loadHeadUrl(h)},async loadProp(h,u,m){if(!u){a.clearProp?.(h);return}await a.loadPropUrl(h,u,m)},fit(){let h=a.body?.parsed?.header;h&&f({azimuthDeg:0,pitchDeg:h.pitch_deg??22,target:[...h.target??[0,.86,0]],orthoHeight:(h.ortho_scale??2)*1.15})},setCamera:f,getCamera:()=>i(a.camera),onCameraChange(h){return s.add(h),()=>s.delete(h)},setClip(h){a.anim.clip=h,a.anim.time=0},setPlaying(h){a.anim.playing=h},getClips:()=>[...l],setShowBones(h){a.overlay.showBones=h},setPixelTexels(h){a.setPixelTexels?.(h),a.pixelTexels=h},setAutoOrbit(h){a.anim.autoOrbit=h},applyPreset(h){let u=J[h];u&&f(u)},async captureFrame(h="image/png"){return new Promise(u=>t.toBlob(m=>u(m),h))},getAnnotationContext(){return{assetKind:"vdtm",viewportSize:[t.clientWidth||1,t.clientHeight||1],camera:i(a.camera),clip:a.anim.clip,timeSec:a.anim.time}},dispose(){r=!0,n.invalidate(),s.clear(),a.destroy()}}}var _e=class extends HTMLElement{static get observedAttributes(){return["src","head-src","clip","bones","pixel","auto-orbit","camera-preset"]}handle=null;stageEl=null;clipEl=null;statusEl=null;get viewport(){return this.handle}connectedCallback(){if(this.stageEl)return;this.classList.add("as-vdtm-host"),this.innerHTML=`
      <div class="as-vdtm-shell">
        <div class="as-vdtm-toolbar">
          <select class="as-vdtm-select" data-role="clip" style="display:none" aria-label="Clip"></select>
          <button type="button" class="as-vdtm-btn active" data-act="play">Pause</button>
          <button type="button" class="as-vdtm-btn" data-act="fit">Fit</button>
          <button type="button" class="as-vdtm-btn" data-act="bones">Bones</button>
          <button type="button" class="as-vdtm-btn" data-act="pixel">Pixel</button>
          <button type="button" class="as-vdtm-btn" data-act="orbit">Orbit</button>
          <span class="as-vdtm-spacer"></span>
          <span class="as-vdtm-status" data-role="status">Ready</span>
        </div>
        <div class="as-vdtm-stage" data-role="stage"></div>
      </div>
    `,this.stageEl=this.querySelector('[data-role="stage"]'),this.clipEl=this.querySelector('[data-role="clip"]'),this.statusEl=this.querySelector('[data-role="status"]');let o=this.hasAttribute("bones")&&this.getAttribute("bones")!=="false",e=this.hasAttribute("pixel")&&this.getAttribute("pixel")!=="false",t=this.hasAttribute("auto-orbit")&&this.getAttribute("auto-orbit")!=="false";this.handle=ke(this.stageEl,{src:this.getAttribute("src")||void 0,headSrc:this.getAttribute("head-src")||void 0,clip:this.getAttribute("clip")||void 0,showBones:o,pixelTexels:e,autoOrbit:t,cameraPreset:this.getAttribute("camera-preset")||void 0,onLoad:l=>{if(this.statusEl){let i=(l.vramBytes/1048576).toFixed(1);this.statusEl.textContent=`${l.name} \xB7 ${l.bones} bones \xB7 ${i} MB VRAM`}if(this.clipEl){this.clipEl.innerHTML="";let i=["rest",...l.clips];if(l.clips.length){this.clipEl.style.display="";for(let a of i){let f=document.createElement("option");f.value=a,f.textContent=a,this.clipEl.appendChild(f)}}else this.clipEl.style.display="none"}H(this,"as:ready",l)},onError:l=>{this.statusEl&&(this.statusEl.textContent=`Error: ${l.message}`),H(this,"as:error",{message:l.message})}}),this.handle.onCameraChange(l=>{H(this,"as:camera-change",l)}),this.clipEl?.addEventListener("change",()=>{let l=this.clipEl.value;this.handle?.setClip?.(l),H(this,"as:clip-change",{clip:l})});let s=!0,n=o,r=e,_=t;this.querySelector(".as-vdtm-toolbar")?.addEventListener("click",l=>{let i=l.target.closest("button[data-act]");if(!i||!this.handle)return;let a=i.dataset.act;a==="fit"&&this.handle.fit(),a==="play"&&(s=!s,i.textContent=s?"Pause":"Play",i.classList.toggle("active",s),this.handle.setPlaying?.(s)),a==="bones"&&(n=!n,i.classList.toggle("active",n),this.handle.setShowBones(n)),a==="pixel"&&(r=!r,i.classList.toggle("active",r),this.handle.setPixelTexels(r)),a==="orbit"&&(_=!_,i.classList.toggle("active",_),this.handle.setAutoOrbit(_))})}attributeChangedCallback(o,e,t){e===t||!this.handle||(o==="src"&&t?(this.statusEl&&(this.statusEl.textContent="Loading\u2026"),this.handle.load(t)):o==="head-src"?this.handle.loadHead(t||null):o==="clip"&&t?this.handle.setClip?.(t):o==="bones"?this.handle.setShowBones(t!==null&&t!=="false"):o==="pixel"?this.handle.setPixelTexels(t!==null&&t!=="false"):o==="auto-orbit"?this.handle.setAutoOrbit(t!==null&&t!=="false"):o==="camera-preset"&&t&&this.handle.applyPreset(t))}disconnectedCallback(){this.handle?.dispose(),this.handle=null}};function Le(c="as-vdtm-viewer"){typeof customElements<"u"&&!customElements.get(c)&&customElements.define(c,_e)}Le();export{_e as AsVdtmViewerElement,J as CAMERA_PRESETS,ne as CameraSyncGroup,De as HEAD_SHARPNESS,Y as VdtmViewport,Le as defineVdtmViewerElement,Me as loadEngineVdtmBundle,ke as mountVdtmViewer,ie as parseRvdtm};
//# sourceMappingURL=vdtm-viewer.bundle.mjs.map
