use bytemuck::{Pod, Zeroable};
use glam::{Mat4, Vec3, Vec4};
use memmap2::MmapMut;
use std::fs::OpenOptions;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering, fence};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use wgpu::util::DeviceExt;

const GAME_MAGIC: u32 = 0x424C_5258; // "XRLB"
const RENDERER_MAGIC: u32 = 0x5550_4757; // "WGPU"
const PROTOCOL_VERSION: u32 = 1;

const HEADER_BYTES: usize = 4096;
const SLOT_COUNT: usize = 3;
const SLOT_BYTES: usize = 34 * 1024 * 1024;
const TOTAL_BYTES: usize = HEADER_BYTES + SLOT_COUNT * SLOT_BYTES;

const GAME_FLAG_EXTERNAL_ACTIVE: u32 = 1 << 0;
const GAME_FLAG_CAMERA_VALID: u32 = 1 << 1;

const DXGI_FORMAT_R8G8B8A8_UNORM: u32 = 28;
const DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: u32 = 29;
const DXGI_FORMAT_B8G8R8A8_UNORM: u32 = 87;
const DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: u32 = 91;

#[repr(C)]
struct SharedHeader {
    // --- Game -> Renderer (0x000..0x0FF) ---
    magic: u32,
    version: u32,
    target_width: u32,
    target_height: u32,
    target_dxgi_format: u32,
    game_flags: u32,
    game_frame_seq: AtomicU64,
    game_heartbeat_unix_ms: i64,

    cam_pos: [f32; 3],
    cam_look: [f32; 3],
    cam_up: [f32; 3],
    vertical_fov_rad: f32,
    aspect_ratio: f32,
    near_plane: f32,
    far_plane: f32,
    player_pos: [f32; 3],
    territory_type: u32,

    _pad0: [u8; 0x100 - 0x6C],

    // --- Renderer -> Game (0x100..0x1FF) ---
    renderer_magic: u32,
    renderer_version: u32,
    active_slot: AtomicU32,
    frame_width: u32,
    frame_height: u32,
    frame_stride_bytes: u32,
    frame_dxgi_format: u32,
    renderer_flags: u32,
    renderer_frame_seq: AtomicU64,
    renderer_heartbeat_unix_ms: i64,
    echo_game_frame_seq: u64,
}

#[derive(Clone, Copy)]
struct GameSnapshot {
    connected: bool,
    external_active: bool,
    camera_valid: bool,
    width: u32,
    height: u32,
    dxgi_format: u32,
    game_frame_seq: u64,
    cam_pos: Vec3,
    cam_look: Vec3,
    cam_up: Vec3,
    fov_rad: f32,
    aspect: f32,
    near_plane: f32,
    far_plane: f32,
    player_pos: Vec3,
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct Uniforms {
    view_proj: [[f32; 4]; 4],
    inv_view_proj: [[f32; 4]; 4],
    cam_pos: [f32; 4],
    anchor_pos: [f32; 4],
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct Vertex {
    pos: [f32; 3],
    normal: [f32; 3],
    color: [f32; 3],
}

struct RenderTargets {
    width: u32,
    height: u32,
    format: wgpu::TextureFormat,
    dxgi_format: u32,
    color_tex: wgpu::Texture,
    color_view: wgpu::TextureView,
    depth_view: wgpu::TextureView,
    readback_buf: wgpu::Buffer,
    padded_bytes_per_row: u32,
    sky_pipeline: wgpu::RenderPipeline,
    mesh_pipeline: wgpu::RenderPipeline,
}

fn unix_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as i64
}

fn pick_wgpu_format(dxgi_fmt: u32) -> (wgpu::TextureFormat, u32) {
    match dxgi_fmt {
        DXGI_FORMAT_R8G8B8A8_UNORM | DXGI_FORMAT_R8G8B8A8_UNORM_SRGB => {
            (wgpu::TextureFormat::Rgba8Unorm, DXGI_FORMAT_R8G8B8A8_UNORM)
        }
        DXGI_FORMAT_B8G8R8A8_UNORM | DXGI_FORMAT_B8G8R8A8_UNORM_SRGB | _ => {
            (wgpu::TextureFormat::Bgra8Unorm, DXGI_FORMAT_B8G8R8A8_UNORM)
        }
    }
}

fn cube_vertices() -> Vec<Vertex> {
    let s = 0.55f32;
    let faces: [([f32; 3], [f32; 3], [[f32; 3]; 4]); 6] = [
        // +Z (teal)
        ([0.0, 0.0, 1.0], [0.20, 0.85, 0.82], [[-s, -s, s], [s, -s, s], [s, s, s], [-s, s, s]]),
        // -Z (coral)
        ([0.0, 0.0, -1.0], [0.95, 0.42, 0.35], [[s, -s, -s], [-s, -s, -s], [-s, s, -s], [s, s, -s]]),
        // +X (amber)
        ([1.0, 0.0, 0.0], [0.98, 0.74, 0.25], [[s, -s, s], [s, -s, -s], [s, s, -s], [s, s, s]]),
        // -X (violet)
        ([-1.0, 0.0, 0.0], [0.58, 0.48, 0.96], [[-s, -s, -s], [-s, -s, s], [-s, s, s], [-s, s, -s]]),
        // +Y (mint)
        ([0.0, 1.0, 0.0], [0.45, 0.95, 0.55], [[-s, s, s], [s, s, s], [s, s, -s], [-s, s, -s]]),
        // -Y (slate)
        ([0.0, -1.0, 0.0], [0.32, 0.44, 0.65], [[-s, -s, -s], [s, -s, -s], [s, -s, s], [-s, -s, s]]),
    ];
    let mut verts = Vec::with_capacity(36);
    for (n, col, q) in faces {
        for &p in &[q[0], q[1], q[2], q[0], q[2], q[3]] {
            verts.push(Vertex { pos: p, normal: n, color: col });
        }
    }
    verts
}

fn create_targets(
    device: &wgpu::Device,
    shader: &wgpu::ShaderModule,
    pipeline_layout: &wgpu::PipelineLayout,
    width: u32,
    height: u32,
    dxgi_hint: u32,
) -> RenderTargets {
    let (format, dxgi_format) = pick_wgpu_format(dxgi_hint);

    let color_tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("renderlab-color"),
        size: wgpu::Extent3d { width, height, depth_or_array_layers: 1 },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let color_view = color_tex.create_view(&wgpu::TextureViewDescriptor::default());

    let depth_tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("renderlab-depth"),
        size: wgpu::Extent3d { width, height, depth_or_array_layers: 1 },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Depth32Float,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
        view_formats: &[],
    });
    let depth_view = depth_tex.create_view(&wgpu::TextureViewDescriptor::default());

    let align = wgpu::COPY_BYTES_PER_ROW_ALIGNMENT;
    let unpadded = width * 4;
    let padded_bytes_per_row = unpadded.div_ceil(align) * align;

    let readback_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("renderlab-readback"),
        size: (padded_bytes_per_row as u64) * (height as u64),
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });

    let sky_pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("sky-grid-pipeline"),
        layout: Some(pipeline_layout),
        vertex: wgpu::VertexState {
            module: shader,
            entry_point: Some("vs_sky"),
            compilation_options: wgpu::PipelineCompilationOptions::default(),
            buffers: &[],
        },
        fragment: Some(wgpu::FragmentState {
            module: shader,
            entry_point: Some("fs_sky"),
            compilation_options: wgpu::PipelineCompilationOptions::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState::default(),
        depth_stencil: Some(wgpu::DepthStencilState {
            format: wgpu::TextureFormat::Depth32Float,
            depth_write_enabled: Some(false),
            depth_compare: Some(wgpu::CompareFunction::Always),
            stencil: wgpu::StencilState::default(),
            bias: wgpu::DepthBiasState::default(),
        }),
        multisample: wgpu::MultisampleState::default(),
        multiview_mask: None,
        cache: None,
    });

    let mesh_pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("cube-mesh-pipeline"),
        layout: Some(pipeline_layout),
        vertex: wgpu::VertexState {
            module: shader,
            entry_point: Some("vs_mesh"),
            compilation_options: wgpu::PipelineCompilationOptions::default(),
            buffers: &[wgpu::VertexBufferLayout {
                array_stride: std::mem::size_of::<Vertex>() as u64,
                step_mode: wgpu::VertexStepMode::Vertex,
                attributes: &[
                    wgpu::VertexAttribute { format: wgpu::VertexFormat::Float32x3, offset: 0, shader_location: 0 },
                    wgpu::VertexAttribute { format: wgpu::VertexFormat::Float32x3, offset: 12, shader_location: 1 },
                    wgpu::VertexAttribute { format: wgpu::VertexFormat::Float32x3, offset: 24, shader_location: 2 },
                ],
            }],
        },
        fragment: Some(wgpu::FragmentState {
            module: shader,
            entry_point: Some("fs_mesh"),
            compilation_options: wgpu::PipelineCompilationOptions::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState {
            cull_mode: Some(wgpu::Face::Back),
            ..Default::default()
        },
        depth_stencil: Some(wgpu::DepthStencilState {
            format: wgpu::TextureFormat::Depth32Float,
            depth_write_enabled: Some(true),
            depth_compare: Some(wgpu::CompareFunction::Less),
            stencil: wgpu::StencilState::default(),
            bias: wgpu::DepthBiasState::default(),
        }),
        multisample: wgpu::MultisampleState::default(),
        multiview_mask: None,
        cache: None,
    });

    RenderTargets {
        width,
        height,
        format,
        dxgi_format,
        color_tex,
        color_view,
        depth_view,
        readback_buf,
        padded_bytes_per_row,
        sky_pipeline,
        mesh_pipeline,
    }
}

fn read_game_state(mmap: &MmapMut) -> GameSnapshot {
    let hdr = unsafe { &*(mmap.as_ptr() as *const SharedHeader) };
    let seq = hdr.game_frame_seq.load(Ordering::Acquire);
    fence(Ordering::Acquire);

    let now = unix_ms();
    let valid_magic = hdr.magic == GAME_MAGIC && hdr.version == PROTOCOL_VERSION;
    let connected = valid_magic && (now - hdr.game_heartbeat_unix_ms).abs() <= 2000;

    let mut width = if valid_magic && hdr.target_width > 0 { hdr.target_width } else { 1280 };
    let mut height = if valid_magic && hdr.target_height > 0 { hdr.target_height } else { 720 };
    width = width.clamp(64, 3840);
    height = height.clamp(64, 2160);
    // Guard against exceeding slot size
    if (width as usize) * (height as usize) * 4 > SLOT_BYTES {
        width = 1920;
        height = 1080;
    }

    let flags = if valid_magic { hdr.game_flags } else { 0 };
    GameSnapshot {
        connected,
        external_active: (flags & GAME_FLAG_EXTERNAL_ACTIVE) != 0,
        camera_valid: (flags & GAME_FLAG_CAMERA_VALID) != 0,
        width,
        height,
        dxgi_format: if valid_magic && hdr.target_dxgi_format != 0 {
            hdr.target_dxgi_format
        } else {
            DXGI_FORMAT_B8G8R8A8_UNORM
        },
        game_frame_seq: seq,
        cam_pos: Vec3::from_array(hdr.cam_pos),
        cam_look: Vec3::from_array(hdr.cam_look),
        cam_up: Vec3::from_array(hdr.cam_up),
        fov_rad: if hdr.vertical_fov_rad > 0.05 && hdr.vertical_fov_rad < 3.0 {
            hdr.vertical_fov_rad
        } else {
            std::f32::consts::FRAC_PI_4
        },
        aspect: if hdr.aspect_ratio > 0.1 && hdr.aspect_ratio < 10.0 {
            hdr.aspect_ratio
        } else {
            width as f32 / height as f32
        },
        near_plane: hdr.near_plane.clamp(0.05, 5.0),
        far_plane: hdr.far_plane.clamp(50.0, 5000.0),
        player_pos: Vec3::from_array(hdr.player_pos),
    }
}

fn default_shm_path() -> PathBuf {
    #[cfg(unix)]
    {
        PathBuf::from("/dev/shm/ffxiv_renderlab.shm")
    }
    #[cfg(not(unix))]
    {
        std::env::temp_dir().join("ffxiv_renderlab.shm")
    }
}

fn main() {
    let mut shm_path = default_shm_path();
    let mut target_fps: u32 = 60;
    let mut force_active = false;
    let mut once = false;

    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--shm" => {
                if let Some(p) = args.next() {
                    shm_path = PathBuf::from(p);
                }
            }
            "--fps" => {
                if let Some(v) = args.next() {
                    target_fps = v.parse().unwrap_or(60).clamp(1, 240);
                }
            }
            "--always-render" => force_active = true,
            "--once" => {
                once = true;
                force_active = true;
            }
            "--help" | "-h" => {
                println!("Usage: renderlab-wgpu-demo [--shm <path>] [--fps <n>] [--always-render] [--once]");
                return;
            }
            _ => {}
        }
    }

    assert!(std::mem::size_of::<SharedHeader>() <= HEADER_BYTES);

    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(&shm_path)
        .unwrap_or_else(|e| panic!("Failed to open shared memory {}: {e}", shm_path.display()));
    if file.metadata().unwrap().len() < TOTAL_BYTES as u64 {
        file.set_len(TOTAL_BYTES as u64)
            .expect("Failed to resize shared memory file");
    }
    let mut mmap = unsafe { MmapMut::map_mut(&file).expect("Failed to mmap shared memory") };

    let instance = wgpu::Instance::default();
    let adapter = pollster::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
        power_preference: wgpu::PowerPreference::HighPerformance,
        force_fallback_adapter: false,
        compatible_surface: None,
    }))
    .expect("No suitable GPU adapter found for wgpu");

    let info = adapter.get_info();
    println!(
        "[wgpu-demo] Adapter: {} ({:?}) | shm={}",
        info.name,
        info.backend,
        shm_path.display()
    );

    let (device, queue) = pollster::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
        label: Some("renderlab-device"),
        ..Default::default()
    }))
    .expect("Failed to create wgpu device");

    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("renderlab-shader"),
        source: wgpu::ShaderSource::Wgsl(include_str!("shader.wgsl").into()),
    });

    let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("renderlab-uniforms"),
        size: std::mem::size_of::<Uniforms>() as u64,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });

    let bind_group_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("renderlab-bgl"),
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: false,
                min_binding_size: None,
            },
            count: None,
        }],
    });
    let bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: Some("renderlab-bg"),
        layout: &bind_group_layout,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: uniform_buf.as_entire_binding(),
        }],
    });
    let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: Some("renderlab-pl"),
        bind_group_layouts: &[Some(&bind_group_layout)],
        immediate_size: 0,
    });

    let verts = cube_vertices();
    let vertex_buf = device.create_buffer_init(&wgpu::util::BufferInitDescriptor {
        label: Some("cube-vb"),
        contents: bytemuck::cast_slice(&verts),
        usage: wgpu::BufferUsages::VERTEX,
    });

    let init_snap = read_game_state(&mmap);
    let mut targets = create_targets(
        &device,
        &shader,
        &pipeline_layout,
        init_snap.width,
        init_snap.height,
        init_snap.dxgi_format,
    );

    let start_time = Instant::now();
    let frame_budget = Duration::from_secs_f64(1.0 / target_fps as f64);
    let mut next_slot: usize = 0;
    let mut frame_seq: u64 = 0;
    let mut log_timer = Instant::now();
    let mut log_frames: u32 = 0;

    println!("[wgpu-demo] Running (target {} FPS). Toggle RenderLab in FF14 to view output!", target_fps);

    loop {
        let loop_start = Instant::now();
        let snap = read_game_state(&mmap);

        // Always keep heartbeat fresh so RenderLab UI sees us as online even while idle.
        {
            let hdr = unsafe { &mut *(mmap.as_mut_ptr() as *mut SharedHeader) };
            hdr.renderer_magic = RENDERER_MAGIC;
            hdr.renderer_version = PROTOCOL_VERSION;
            hdr.renderer_heartbeat_unix_ms = unix_ms();
        }

        // Sleep lightly if FF14 is connected and external injection is turned off.
        if !force_active && snap.connected && !snap.external_active {
            if log_timer.elapsed() >= Duration::from_secs(3) {
                println!(
                    "[wgpu-demo] Idle (FF14 connected {}x{}, waiting for RenderLab toggle ON)",
                    snap.width, snap.height
                );
                log_timer = Instant::now();
            }
            std::thread::sleep(Duration::from_millis(30));
            continue;
        }

        let (want_fmt, _) = pick_wgpu_format(snap.dxgi_format);
        if targets.width != snap.width || targets.height != snap.height || targets.format != want_fmt {
            println!(
                "[wgpu-demo] Resizing offscreen target -> {}x{} ({:?})",
                snap.width, snap.height, want_fmt
            );
            targets = create_targets(&device, &shader, &pipeline_layout, snap.width, snap.height, snap.dxgi_format);
        }

        let t = start_time.elapsed().as_secs_f32();
        let (eye, look, up, fov, aspect, near, far, anchor) = if snap.camera_valid {
            (
                snap.cam_pos,
                snap.cam_look,
                if snap.cam_up.length_squared() > 0.01 { snap.cam_up.normalize() } else { Vec3::Y },
                snap.fov_rad,
                snap.aspect,
                snap.near_plane,
                snap.far_plane,
                snap.player_pos,
            )
        } else {
            let orbit = Vec3::new(t.cos() * 5.0, 2.6, t.sin() * 5.0);
            (
                orbit,
                Vec3::new(0.0, 1.4, 0.0),
                Vec3::Y,
                std::f32::consts::FRAC_PI_4,
                targets.width as f32 / targets.height as f32,
                0.1,
                500.0,
                Vec3::ZERO,
            )
        };

        let view = Mat4::look_at_rh(eye, look, up);
        let proj = Mat4::perspective_rh(fov, aspect, near, far);
        let view_proj = proj * view;
        let inv_view_proj = view_proj.inverse();

        let uniforms = Uniforms {
            view_proj: view_proj.to_cols_array_2d(),
            inv_view_proj: inv_view_proj.to_cols_array_2d(),
            cam_pos: Vec4::new(eye.x, eye.y, eye.z, t).to_array(),
            anchor_pos: Vec4::new(anchor.x, anchor.y, anchor.z, 0.0).to_array(),
        };
        queue.write_buffer(&uniform_buf, 0, bytemuck::bytes_of(&uniforms));

        let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("renderlab-encoder"),
        });
        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("renderlab-pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &targets.color_view,
                    depth_slice: None,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color { r: 0.04, g: 0.07, b: 0.14, a: 1.0 }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                    view: &targets.depth_view,
                    depth_ops: Some(wgpu::Operations {
                        load: wgpu::LoadOp::Clear(1.0),
                        store: wgpu::StoreOp::Discard,
                    }),
                    stencil_ops: None,
                }),
                timestamp_writes: None,
                occlusion_query_set: None,
                multiview_mask: None,
            });
            rpass.set_bind_group(0, &bind_group, &[]);
            rpass.set_pipeline(&targets.sky_pipeline);
            rpass.draw(0..3, 0..1);

            rpass.set_pipeline(&targets.mesh_pipeline);
            rpass.set_vertex_buffer(0, vertex_buf.slice(..));
            rpass.draw(0..verts.len() as u32, 0..1);
        }

        encoder.copy_texture_to_buffer(
            wgpu::TexelCopyTextureInfo {
                texture: &targets.color_tex,
                mip_level: 0,
                origin: wgpu::Origin3d::ZERO,
                aspect: wgpu::TextureAspect::All,
            },
            wgpu::TexelCopyBufferInfo {
                buffer: &targets.readback_buf,
                layout: wgpu::TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(targets.padded_bytes_per_row),
                    rows_per_image: Some(targets.height),
                },
            },
            wgpu::Extent3d {
                width: targets.width,
                height: targets.height,
                depth_or_array_layers: 1,
            },
        );

        queue.submit(Some(encoder.finish()));

        // Map readback buffer and copy tightly packed rows into next triple-buffer slot.
        let slice = targets.readback_buf.slice(..);
        let (tx, rx) = std::sync::mpsc::channel();
        slice.map_async(wgpu::MapMode::Read, move |res| {
            let _ = tx.send(res);
        });
        let _ = device.poll(wgpu::PollType::wait_indefinitely());
        rx.recv().unwrap().expect("Failed to map wgpu readback buffer");

        {
            let mapped = slice.get_mapped_range();
            let row_bytes = (targets.width * 4) as usize;
            let src_stride = targets.padded_bytes_per_row as usize;
            let dst_offset = HEADER_BYTES + next_slot * SLOT_BYTES;
            let dst_slice = &mut mmap[dst_offset..dst_offset + row_bytes * targets.height as usize];

            if src_stride == row_bytes {
                dst_slice.copy_from_slice(&mapped[..row_bytes * targets.height as usize]);
            } else {
                for y in 0..targets.height as usize {
                    let s0 = y * src_stride;
                    let d0 = y * row_bytes;
                    dst_slice[d0..d0 + row_bytes].copy_from_slice(&mapped[s0..s0 + row_bytes]);
                }
            }
        }
        targets.readback_buf.unmap();

        // Publish slot atomically with Release fence.
        frame_seq += 1;
        {
            let hdr = unsafe { &mut *(mmap.as_mut_ptr() as *mut SharedHeader) };
            hdr.renderer_magic = RENDERER_MAGIC;
            hdr.renderer_version = PROTOCOL_VERSION;
            hdr.active_slot.store(next_slot as u32, Ordering::Relaxed);
            hdr.frame_width = targets.width;
            hdr.frame_height = targets.height;
            hdr.frame_stride_bytes = targets.width * 4;
            hdr.frame_dxgi_format = targets.dxgi_format;
            hdr.echo_game_frame_seq = snap.game_frame_seq;
            hdr.renderer_heartbeat_unix_ms = unix_ms();
            fence(Ordering::Release);
            hdr.renderer_frame_seq.store(frame_seq, Ordering::Release);
        }

        next_slot = (next_slot + 1) % SLOT_COUNT;
        log_frames += 1;

        if once {
            println!(
                "[wgpu-demo] Smoke test rendered 1 frame ({}x{}, {:?}) -> {}",
                targets.width,
                targets.height,
                targets.format,
                shm_path.display()
            );
            return;
        }

        if log_timer.elapsed() >= Duration::from_secs(2) {
            let fps = log_frames as f64 / log_timer.elapsed().as_secs_f64();
            println!(
                "[wgpu-demo] {:.1} FPS | {}x{} ({:?}) | seq={} | ff14_connected={} cam_valid={}",
                fps, targets.width, targets.height, targets.format, frame_seq, snap.connected, snap.camera_valid
            );
            log_timer = Instant::now();
            log_frames = 0;
        }

        let elapsed = loop_start.elapsed();
        if elapsed < frame_budget {
            std::thread::sleep(frame_budget - elapsed);
        }
    }
}
