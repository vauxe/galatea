// Static geometry and sparse per-vertex Morph entries stay resident.
struct RestVertex {
    position:vec4<f32>, normal:vec4<f32>, bones:vec4<u32>, weights:vec4<f32>,
    morphRange:vec2<u32>, uv:vec2<f32>,
    sdefCenter:vec4<f32>, sdefControl0:vec4<f32>, sdefControl1:vec4<f32>,
}
// Packed 32-byte vertex layout shared by every graphics pass.
struct Vertex { px:f32, py:f32, pz:f32, nx:f32, ny:f32, nz:f32, u:f32, v:f32 }
@group(0) @binding(0) var<storage,read> rest:array<RestVertex>;
@group(0) @binding(1) var<storage,read> morphs:array<vec4<u32>>;
@group(0) @binding(2) var<storage,read> pose:array<f32>;
@group(0) @binding(3) var<storage,read_write> vertices:array<Vertex>;
fn column(i:u32)->vec4<f32> { return vec4(pose[i],pose[i+1u],pose[i+2u],pose[i+3u]); }
fn bone_matrix(i:u32)->mat4x4<f32> {
    let offset=4u+i*16u;
    return mat4x4(column(offset),column(offset+4u),column(offset+8u),column(offset+12u));
}
fn rotate(q:vec4<f32>,v:vec3<f32>)->vec3<f32> {
    return v+2.0*cross(q.xyz,cross(q.xyz,v)+q.w*v);
}
fn spherical(a:vec4<f32>,b:vec4<f32>,weight:f32)->vec4<f32> {
    let product=dot(a,b);
    let end=b*select(-1.0,1.0,product>=0.0);
    let cosine=clamp(abs(product),0.0,1.0);
    if cosine>0.9995 { return normalize(mix(a,end,weight)); }
    let angle=acos(cosine);
    return (a*sin((1.0-weight)*angle)+end*sin(weight*angle))/sin(angle);
}
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) gid:vec3<u32>) {
    let i=gid.x;
    if i>=arrayLength(&rest) { return; }
    let v=rest[i];
    var p=v.position.xyz;
    let weightStart=4u+u32(pose[0])*20u;
    for(var j=0u;j<v.morphRange.y;j++) {
        let m=morphs[v.morphRange.x+j];
        let w=pose[weightStart+m.w];
        if w>0.0 { p+=bitcast<vec3<f32>>(m.xyz)*w; }
    }
    var position=vec3(0.0);var normal=vec3(0.0);
    if v.sdefCenter.w!=0.0 {
        let quaternionStart=4u+u32(pose[0])*16u;
        let a=bone_matrix(v.bones.x);let b=bone_matrix(v.bones.y);
        let q=spherical(column(quaternionStart+v.bones.x*4u),column(quaternionStart+v.bones.y*4u),v.weights.y);
        position=rotate(q,p-v.sdefCenter.xyz)
                 +(a*vec4(v.sdefControl0.xyz,1.0)).xyz*v.weights.x
                 +(b*vec4(v.sdefControl1.xyz,1.0)).xyz*v.weights.y;
        normal=rotate(q,v.normal.xyz);
    } else { for(var j=0u;j<4u;j++) {
        if v.weights[j]!=0.0 {
            // System.Numerics rows become WGSL columns (row-vector convention).
            let matrix=bone_matrix(v.bones[j]);
            position+=(matrix*vec4(p,1.0)).xyz*v.weights[j];
            normal+=(matrix*vec4(v.normal.xyz,0.0)).xyz*v.weights[j];
        }
    } }
    normal=normalize(normal);
    vertices[i]=Vertex(position.x,position.y,position.z,normal.x,normal.y,normal.z,v.uv.x,v.uv.y);
}
