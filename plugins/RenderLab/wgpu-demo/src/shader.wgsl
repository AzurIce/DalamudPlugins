struct Uniforms {
    view_proj: mat4x4<f32>,
    inv_view_proj: mat4x4<f32>,
    cam_pos: vec4<f32>,    // xyz = camera world pos, w = time_sec
    anchor_pos: vec4<f32>, // xyz = player/grid anchor pos, w = unused
};

@group(0) @binding(0)
var<uniform> u: Uniforms;

// ------------------------------------------------------------
// Pass 1: Fullscreen procedural sky + infinite anti-aliased 3D ground grid
// ------------------------------------------------------------
struct SkyOut {
    @builtin(position) clip_pos: vec4<f32>,
    @location(0) ndc: vec2<f32>,
};

@vertex
fn vs_sky(@builtin(vertex_index) idx: u32) -> SkyOut {
    var pos = array<vec2<f32>, 3>(
        vec2<f32>(-1.0, -1.0),
        vec2<f32>( 3.0, -1.0),
        vec2<f32>(-1.0,  3.0),
    );
    var out: SkyOut;
    out.ndc = pos[idx];
    out.clip_pos = vec4<f32>(pos[idx], 0.9999, 1.0);
    return out;
}

@fragment
fn fs_sky(in: SkyOut) -> @location(0) vec4<f32> {
    // Reconstruct world ray from NDC (wgpu clip Z is [0, 1])
    let p_near = u.inv_view_proj * vec4<f32>(in.ndc, 0.0, 1.0);
    let p_far  = u.inv_view_proj * vec4<f32>(in.ndc, 1.0, 1.0);
    let world_near = p_near.xyz / p_near.w;
    let world_far  = p_far.xyz / p_far.w;
    let ray_dir = normalize(world_far - world_near);
    let ray_origin = u.cam_pos.xyz;

    // Sky gradient
    let up_t = clamp(ray_dir.y * 0.5 + 0.5, 0.0, 1.0);
    let horizon_col = vec3<f32>(0.15, 0.24, 0.36);
    let zenith_col  = vec3<f32>(0.04, 0.07, 0.14);
    let ground_fog  = vec3<f32>(0.07, 0.10, 0.15);
    var col = mix(horizon_col, zenith_col, pow(clamp(ray_dir.y, 0.0, 1.0), 0.6));
    if (ray_dir.y < 0.0) {
        col = mix(horizon_col, ground_fog, clamp(-ray_dir.y * 3.0, 0.0, 1.0));
    }

    // Sun glow
    let sun_dir = normalize(vec3<f32>(0.45, 0.55, 0.70));
    let sun_dot = max(dot(ray_dir, sun_dir), 0.0);
    col += vec3<f32>(1.0, 0.80, 0.45) * pow(sun_dot, 48.0) * 0.9;
    col += vec3<f32>(0.45, 0.65, 0.95) * pow(up_t, 3.0) * 0.15;

    // Intersect horizontal plane at y = anchor_pos.y
    let plane_y = u.anchor_pos.y;
    if (ray_dir.y < -0.0005) {
        let t = (plane_y - ray_origin.y) / ray_dir.y;
        if (t > 0.0 && t < 250.0) {
            let hit = ray_origin + ray_dir * t;
            let rel = hit.xz - u.anchor_pos.xz;
            let dist = length(rel);

            // 1m fine grid + 5m major grid
            let g1 = abs(fract(hit.xz - 0.5) - 0.5) / max(fwidth(hit.xz), vec2<f32>(0.0005));
            let line1 = 1.0 - min(min(g1.x, g1.y), 1.0);

            let g5 = abs(fract(hit.xz * 0.2 - 0.5) - 0.5) / max(fwidth(hit.xz * 0.2), vec2<f32>(0.0005));
            let line5 = 1.0 - min(min(g5.x, g5.y), 1.0);

            // Concentric pulse ring around player anchor
            let pulse = fract(u.cam_pos.w * 0.35) * 18.0;
            let ring = smoothstep(0.35, 0.0, abs(dist - pulse)) * (1.0 - pulse / 18.0);
            let foot_ring = smoothstep(0.08, 0.0, abs(dist - 1.0));

            let fade = exp(-t * 0.018);
            var grid_col = vec3<f32>(0.09, 0.13, 0.19);
            grid_col = mix(grid_col, vec3<f32>(0.22, 0.44, 0.62), line1 * 0.45);
            grid_col = mix(grid_col, vec3<f32>(0.36, 0.78, 0.95), line5 * 0.85);
            grid_col += vec3<f32>(0.25, 0.95, 0.75) * ring * 0.8;
            grid_col += vec3<f32>(1.00, 0.78, 0.28) * foot_ring * 0.9;

            col = mix(col, grid_col, fade);
        }
    }

    return vec4<f32>(col, 1.0);
}

// ------------------------------------------------------------
// Pass 2: 3D shaded geometry (rotating crystal/cube + axes)
// ------------------------------------------------------------
struct MeshIn {
    @location(0) pos: vec3<f32>,
    @location(1) normal: vec3<f32>,
    @location(2) color: vec3<f32>,
};

struct MeshOut {
    @builtin(position) clip_pos: vec4<f32>,
    @location(0) world_normal: vec3<f32>,
    @location(1) color: vec3<f32>,
    @location(2) world_pos: vec3<f32>,
};

@vertex
fn vs_mesh(in: MeshIn) -> MeshOut {
    // Rotate cube around its local center, then place above player anchor
    let angle = u.cam_pos.w * 1.1;
    let c = cos(angle);
    let s = sin(angle);
    let rot_y = mat3x3<f32>(
        vec3<f32>( c, 0.0, -s),
        vec3<f32>(0.0, 1.0, 0.0),
        vec3<f32>( s, 0.0,  c),
    );
    let angle2 = u.cam_pos.w * 0.65;
    let c2 = cos(angle2);
    let s2 = sin(angle2);
    let rot_x = mat3x3<f32>(
        vec3<f32>(1.0, 0.0, 0.0),
        vec3<f32>(0.0,  c2,  s2),
        vec3<f32>(0.0, -s2,  c2),
    );
    let rot = rot_y * rot_x;
    let bob = sin(u.cam_pos.w * 2.2) * 0.22;
    let center = u.anchor_pos.xyz + vec3<f32>(0.0, 1.65 + bob, 0.0);

    let world_pos = center + rot * in.pos;
    let world_normal = normalize(rot * in.normal);

    var out: MeshOut;
    out.clip_pos = u.view_proj * vec4<f32>(world_pos, 1.0);
    out.world_normal = world_normal;
    out.color = in.color;
    out.world_pos = world_pos;
    return out;
}

@fragment
fn fs_mesh(in: MeshOut) -> @location(0) vec4<f32> {
    let n = normalize(in.world_normal);
    let l = normalize(vec3<f32>(0.45, 0.75, 0.55));
    let v = normalize(u.cam_pos.xyz - in.world_pos);
    let h = normalize(l + v);

    let ndl = max(dot(n, l), 0.0);
    let rim = pow(1.0 - max(dot(n, v), 0.0), 3.0);
    let spec = pow(max(dot(n, h), 0.0), 32.0);

    let col = in.color * (0.28 + 0.78 * ndl)
        + vec3<f32>(0.45, 0.80, 1.0) * rim * 0.45
        + vec3<f32>(1.0, 0.96, 0.90) * spec * 0.4;

    return vec4<f32>(col, 1.0);
}
