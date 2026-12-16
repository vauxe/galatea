// Static geometry and sparse per-vertex Morph entries (position, normal, primary UV) stay resident.
struct RestVertex {
    position:vec4<f32>, normalBits:vec4<u32>, bones:vec4<u32>, weights:vec4<f32>,
    morphRange:vec2<u32>, uv:vec2<f32>,
    sdefCenter:vec4<f32>, sdefControl0:vec4<f32>, sdefControl1:vec4<f32>,
}
// Packed 48-byte vertex layout shared by every graphics pass (position, normal, uv, welded outline normal + edgeScale).
struct Vertex {
    px:f32, py:f32, pz:f32,
    nx:f32, ny:f32, nz:f32,
    u:f32, v:f32,
    ox:f32, oy:f32, oz:f32, edge:f32,
}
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
fn safe_normalize(v:vec3<f32>, fallback:vec3<f32>)->vec3<f32> {
    let len2=dot(v,v);
    return select(fallback,v*inverseSqrt(len2),len2>1e-12);
}
fn unpack_oct(packed:u32)->vec3<f32> {
    let qx=f32((i32(packed<<16u))>>16)/32767.0;
    let qy=f32(i32(packed)>>16)/32767.0;
    var n=vec3(qx,qy,1.0-abs(qx)-abs(qy));
    let t=max(-n.z,0.0);
    n.x+=select(t,-t,n.x>=0.0);
    n.y+=select(t,-t,n.y>=0.0);
    return safe_normalize(n,vec3(0.0,0.0,-1.0));
}
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) gid:vec3<u32>) {
    let i=gid.x;
    if i>=arrayLength(&rest) { return; }
    let v=rest[i];
    var p=v.position.xyz;
    var uv=v.uv;
    var restNormal=bitcast<vec3<f32>>(v.normalBits.xyz);
    let rawOct=v.normalBits.w;
    let weightStart=4u+u32(pose[0])*20u;
    for(var j=0u;j<v.morphRange.y;j++) {
        let m=morphs[v.morphRange.x+j];
        let morphIdx=m.w&0x3fffffffu;
        let w=pose[weightStart+morphIdx];
        if w!=0.0 {
            let kind=m.w>>30u;
            if kind==0u {
                p+=bitcast<vec3<f32>>(m.xyz)*w;
            } else if kind==1u {
                restNormal+=bitcast<vec3<f32>>(m.xyz)*w;
            } else {
                uv+=bitcast<vec2<f32>>(m.xy)*w;
            }
        }
    }
    let restOutline=select(unpack_oct(rawOct),restNormal,rawOct==0u);
    var position=vec3(0.0);var normal=vec3(0.0);var outlineNormal=vec3(0.0);
    if v.sdefCenter.w!=0.0 {
        let quaternionStart=4u+u32(pose[0])*16u;
        let a=bone_matrix(v.bones.x);let b=bone_matrix(v.bones.y);
        let q=spherical(column(quaternionStart+v.bones.x*4u),column(quaternionStart+v.bones.y*4u),v.weights.y);
        position=rotate(q,p-v.sdefCenter.xyz)
                 +(a*vec4(v.sdefControl0.xyz,1.0)).xyz*v.weights.x
                 +(b*vec4(v.sdefControl1.xyz,1.0)).xyz*v.weights.y;
        normal=rotate(q,restNormal);
        outlineNormal=rotate(q,restOutline);
    } else {
        var m=mat3x3<f32>();
        for(var j=0u;j<4u;j++) {
            if v.weights[j]!=0.0 {
                // System.Numerics rows become WGSL columns (row-vector convention).
                let matrix=bone_matrix(v.bones[j]);
                position+=(matrix*vec4(p,1.0)).xyz*v.weights[j];
                m+=mat3x3(matrix[0].xyz,matrix[1].xyz,matrix[2].xyz)*v.weights[j];
            }
        }
        // A uniform rescale preserves direction and keeps the cofactor test relative.
        let largest=max(abs(m[0]),max(abs(m[1]),abs(m[2])));
        let k=max(largest.x,max(largest.y,largest.z));
        if k>0.0 { m=m*(1.0/k); }
        let yz=cross(m[1],m[2]);
        let det=dot(m[0],yz);
        if abs(det)>1e-12 {
            m=mat3x3(yz,cross(m[2],m[0]),cross(m[0],m[1]))*sign(det);
        }
        normal=m*restNormal;
        outlineNormal=m*restOutline;
        normal=normal/max(1e-20,max(abs(normal.x),max(abs(normal.y),abs(normal.z))));
        outlineNormal=outlineNormal/max(1e-20,max(abs(outlineNormal.x),max(abs(outlineNormal.y),abs(outlineNormal.z))));
    }
    normal=safe_normalize(normal,vec3(0.0,0.0,-1.0));
    outlineNormal=safe_normalize(outlineNormal,normal);
    vertices[i]=Vertex(
        position.x,position.y,position.z,
        normal.x,normal.y,normal.z,
        uv.x,uv.y,
        outlineNormal.x,outlineNormal.y,outlineNormal.z,v.position.w
    );
}
