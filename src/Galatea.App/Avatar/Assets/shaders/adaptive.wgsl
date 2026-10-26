// Two-color RGB least-squares fit with anchored reuse and bounded glyph hysteresis.
struct Options { columns:u32, rows:u32, reset:u32, reserved:u32 }
struct Cell { codepoint:u32, foreground:u32, background:u32, material:u32, worldY:u32 }
@group(0) @binding(0) var scene:texture_2d<f32>;
@group(0) @binding(1) var picking:texture_2d<u32>;
@group(0) @binding(2) var<storage,read> glyphs:array<vec4<u32>>;
@group(0) @binding(3) var<uniform> options:Options;
@group(0) @binding(4) var<storage,read_write> cells:array<Cell>;
@group(0) @binding(5) var<storage,read_write> anchors:array<u32>;
@group(0) @binding(6) var<storage,read_write> source:array<vec2<u32>>;
struct Fit { index:u32, error:u32, foreground:u32, background:u32 }
var<workgroup> samples:array<vec3<u32>,64>;
var<workgroup> picks:array<vec2<u32>,64>;
var<workgroup> changes:array<u32,64>;
var<workgroup> fits:array<Fit,64>;
var<workgroup> integral:array<vec4<i32>,81>;
var<workgroup> total:vec3<u32>;
var<workgroup> pixelEnergy:u32;
var<workgroup> occupied:u32;
var<workgroup> keep:u32;
var<workgroup> historyAllowed:u32;
var<workgroup> historyCodepoint:u32;
fn unpack(c:u32)->vec3<u32> { return vec3(c&255u,(c>>8u)&255u,(c>>16u)&255u); }
fn packed(c:vec3<u32>)->u32 { return (c.x<<16u)|(c.y<<8u)|c.z; }
fn mean(sum:vec3<u32>,n:u32)->vec3<u32> { return (sum+vec3(n/2u))/max(n,1u); }
fn dot3(a:vec3<u32>,b:vec3<u32>)->u32 { return a.x*b.x+a.y*b.y+a.z*b.z; }
fn energy(c:vec3<u32>,sum:vec3<u32>,n:u32)->u32 { return 2u*dot3(c,sum)-n*dot3(c,c); }
fn glyphCount()->u32 { return arrayLength(&glyphs)/10u; }
fn searchCount()->u32 { return glyphs[glyphCount()+8u].z; }
fn searchGlyph(slot:u32)->u32 { return glyphs[glyphCount()+slot*9u+8u].y; }
fn evaluate(g:u32)->Fit {
    var sum=vec3(0u);
    let base=glyphCount()+g*9u;
    for(var r=0u;r<glyphs[base].x;r++) {
        let rect=glyphs[base+(r+1u)/4u][(r+1u)%4u];
        let a=rect&255u;let b=(rect>>8u)&255u;let c=(rect>>16u)&255u;let d=rect>>24u;
        sum+=vec3<u32>((integral[d]+integral[a]-integral[b]-integral[c]).xyz);
    }
    let n=glyphs[g].w;
    var fg=mean(sum,n);var bg=mean(total-sum,64u-n);
    if n==0u { fg=bg; } else if n==64u { bg=fg; }
    return Fit(g,pixelEnergy-energy(fg,sum,n)-energy(bg,total-sum,64u-n),packed(fg),packed(bg));
}
fn better(a:Fit,b:Fit)->bool { return a.error<b.error || (a.error==b.error && a.index<b.index); }
@compute @workgroup_size(64) fn main(@builtin(workgroup_id) group:vec3<u32>,@builtin(local_invocation_index) lane:u32) {
    let cell=group.y*options.columns+group.x;
    let pos=vec2<i32>(group.xy*8u+vec2(lane%8u,lane/8u));
    let sampleIndex=u32(pos.y)*options.columns*8u+u32(pos.x);
    let pick=textureLoad(picking,pos,0);
    let word=source[sampleIndex].x&0xffffffu;
    let color=unpack(word);
    samples[lane]=color;
    picks[lane]=vec2(pick.x&255u,pick.y|(pick.z<<16u));
    changes[lane]=select(1u,0u,all(abs(vec3<i32>(color)-vec3<i32>(unpack(anchors[sampleIndex])))<=vec3(2)));
    workgroupBarrier();
    if lane==0u {
        total=vec3(0u);pixelEnergy=0u;occupied=0u;
        var changed=options.reset;var selected=vec2(0u);var nearest=1000u;
        historyCodepoint=cells[cell].codepoint;
        for(var i=0u;i<64u;i++) {
            total+=samples[i];pixelEnergy+=dot3(samples[i],samples[i]);changed|=changes[i];
            if picks[i].x!=0u {
                occupied=1u;
                let point=vec2<i32>(vec2(i%8u,i/8u))*2-vec2(7);
                let distance=u32(point.x*point.x+point.y*point.y);
                if distance<nearest { nearest=distance;selected=picks[i]; }
            }
        }
        historyAllowed=select(0u,1u,options.reset==0u && cells[cell].material==selected.x);
        keep=select(0u,1u,changed==0u && historyAllowed!=0u);
        cells[cell].material=selected.x;cells[cell].worldY=selected.y;
    }
    workgroupBarrier();
    if keep!=0u { return; }
    anchors[sampleIndex]=word;
    if occupied==0u {
        if lane==0u {
            let color=packed(mean(total,64u));
            cells[cell].codepoint=32u;cells[cell].foreground=color;cells[cell].background=color;
        }
        return;
    }
    // Exact summed-area statistics accelerate fitting without changing its objective.
    for(var i=lane;i<81u;i+=64u) { integral[i]=vec4(0i); }
    workgroupBarrier();
    if lane<8u {
        var sum=vec3(0i);
        for(var x=0u;x<8u;x++) {
            sum+=vec3<i32>(samples[lane*8u+x]);
            integral[(lane+1u)*9u+x+1u]=vec4(sum,0i);
        }
    }
    workgroupBarrier();
    if lane<8u {
        var sum=vec4(0i);
        for(var y=1u;y<=8u;y++) { let i=y*9u+lane+1u;sum+=integral[i];integral[i]=sum; }
    }
    workgroupBarrier();
    var best=Fit(0xffffffffu,0xffffffffu,0u,0u);
    for(var slot=lane;slot<searchCount();slot+=64u) {
        let candidate=evaluate(searchGlyph(slot));
        if better(candidate,best) { best=candidate; }
    }
    fits[lane]=best;
    workgroupBarrier();
    for(var step=32u;step>0u;step/=2u) {
        if lane<step && better(fits[lane+step],fits[lane]) { fits[lane]=fits[lane+step]; }
        workgroupBarrier();
    }
    if lane==0u {
        var chosen=fits[0];
        if historyAllowed!=0u {
            for(var g=0u;g<glyphCount();g++) {
                if glyphs[g].x==historyCodepoint {
                    let prior=evaluate(g);
                    // At most 5% extra RGB SSE, with a two-code RMS absolute allowance.
                    if prior.error<=chosen.error+max(768u,chosen.error/20u) { chosen=prior; }
                    break;
                }
            }
        }
        cells[cell].codepoint=glyphs[chosen.index].x;
        cells[cell].foreground=chosen.foreground;cells[cell].background=chosen.background;
    }
}
