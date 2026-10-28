// Bounded two-color coverage fitting, exact binary fast path, anchored reuse, and glyph hysteresis.
struct Options { columns:u32, rows:u32, reset:u32, reserved:u32 }
struct Cell { codepoint:u32, foreground:u32, background:u32, material:u32, worldY:u32 }
@group(0) @binding(0) var scene:texture_2d<f32>;
@group(0) @binding(1) var picking:texture_2d<u32>;
@group(0) @binding(2) var<storage,read> glyphs:array<u32>;
@group(0) @binding(3) var<uniform> options:Options;
@group(0) @binding(4) var<storage,read_write> cells:array<Cell>;
@group(0) @binding(5) var<storage,read_write> anchors:array<u32>;
@group(0) @binding(6) var<storage,read_write> source:array<vec2<u32>>;
struct Fit { index:u32, error:f32, foreground:u32, background:u32 }
var<workgroup> samples:array<vec3<u32>,128>;
var<workgroup> picks:array<vec2<u32>,128>;
var<workgroup> changes:array<u32,128>;
var<workgroup> motion:array<u32,128>;
var<workgroup> fits:array<Fit,128>;
var<workgroup> integral:array<vec4<i32>,153>;
var<workgroup> total:vec3<u32>;
var<workgroup> pixelEnergy:u32;
var<workgroup> occupied:u32;
var<workgroup> keep:u32;
var<workgroup> historyAllowed:u32;
var<workgroup> historyCodepoint:u32;
var<workgroup> historyForeground:u32;
var<workgroup> historyBackground:u32;
var<workgroup> changeEnergy:u32;
fn unpack(c:u32)->vec3<u32> { return vec3(c&255u,(c>>8u)&255u,(c>>16u)&255u); }
fn packed(c:vec3<u32>)->u32 { return (c.x<<16u)|(c.y<<8u)|c.z; }
fn mean(sum:vec3<u32>,n:u32)->vec3<u32> { return (sum+vec3(n/2u))/max(n,1u); }
fn dot3(a:vec3<u32>,b:vec3<u32>)->u32 { return a.x*b.x+a.y*b.y+a.z*b.z; }
fn energy(c:vec3<u32>,sum:vec3<u32>,n:u32)->u32 { return 2u*dot3(c,sum)-n*dot3(c,c); }
fn glyphCount()->u32 { return glyphs[0]; }
fn glyphBase(g:u32)->u32 { return 1u+g*293u; }
fn codepoint(g:u32)->u32 { return glyphs[glyphBase(g)]; }
// Solve each channel on the closed [0,255]^2 color domain. A convex quadratic's
// minimum is interior or on an edge. Quantize every feasible candidate before ranking.
fn gain(f:f32,b:f32,a:f32,c:f32,d:f32,s:f32,t:f32)->f32 {
    return 2.0*(f*s+b*t)-a*f*f-2.0*c*f*b-d*b*b;
}
fn channel(a:f32,c:f32,d:f32,det:f32,s:f32,t:f32)->vec3<f32> {
    var best=vec3(0.0,0.0,-1e30);
    for(var edge=0u;edge<5u;edge++) {
        var f=0.0;var b=0.0;
        if edge==0u {
            if det<=0.0 { continue; }
            f=(s*d-t*c)/det;b=(t*a-s*c)/det;
            if f<0.0 || f>255.0 || b<0.0 || b>255.0 { continue; }
        } else if edge<3u {
            f=select(0.0,255.0,edge==2u);
            b=clamp((t-c*f)/max(d,1e-12),0.0,255.0);
        } else {
            b=select(0.0,255.0,edge==4u);
            f=clamp((s-c*b)/max(a,1e-12),0.0,255.0);
        }
        f=floor(f+0.5);b=floor(b+0.5);
        let score=gain(f,b,a,c,d,s,t);
        if score>best.z { best=vec3(f,b,score); }
    }
    return best;
}
fn evaluate(g:u32)->Fit {
    let base=glyphBase(g);
    var weighted=vec3(0u);
    for(var r=0u;r<glyphs[base+3u];r++) {
        let rect=glyphs[base+36u+r*2u];
        let a=rect&255u;let b=(rect>>8u)&255u;let c=(rect>>16u)&255u;let d=rect>>24u;
        weighted+=vec3<u32>((integral[d]+integral[a]-integral[b]-integral[c]).xyz)*glyphs[base+37u+r*2u];
    }
    let sum=glyphs[base+1u];let square=glyphs[base+2u];
    if glyphs[base+292u]!=0u {
        let n=sum/255u;let partial=weighted/255u;
        var fg=mean(partial,n);var bg=mean(total-partial,128u-n);
        if n==0u { fg=bg; } else if n==128u { bg=fg; }
        return Fit(g,f32(pixelEnergy-energy(fg,partial,n)-energy(bg,total-partial,128u-n)),packed(fg),packed(bg));
    }
    let variance=128u*square-sum*sum;
    if variance==0u {
        let color=mean(total,128u);
        return Fit(g,f32(pixelEnergy-energy(color,total,128u)),packed(color),packed(color));
    }
    let a=f32(square)/65025.0;
    let c=f32(255u*sum-square)/65025.0;
    let d=f32(8323200u-510u*sum+square)/65025.0;
    let determinant=f32(variance)/65025.0;
    let sf=vec3<f32>(weighted)/255.0;let sb=vec3<f32>(total)-sf;
    let red=channel(a,c,d,determinant,sf.x,sb.x);
    let green=channel(a,c,d,determinant,sf.y,sb.y);
    let blue=channel(a,c,d,determinant,sf.z,sb.z);
    return Fit(g,max(0.0,f32(pixelEnergy)-red.z-green.z-blue.z),
        packed(vec3<u32>(vec3(red.x,green.x,blue.x))),packed(vec3<u32>(vec3(red.y,green.y,blue.y))));
}
// Direct residual for temporal admission avoids cancellation in near-perfect fits.
fn residual(fit:Fit)->f32 {
    let fg=vec3<f32>(vec3((fit.foreground>>16u)&255u,(fit.foreground>>8u)&255u,fit.foreground&255u));
    let bg=vec3<f32>(vec3((fit.background>>16u)&255u,(fit.background>>8u)&255u,fit.background&255u));
    var partial:array<f32,8>;
    for(var i=0u;i<8u;i++) { partial[i]=0.0; }
    for(var p=0u;p<128u;p++) {
        let word=glyphs[glyphBase(fit.index)+4u+p/4u];
        let coverage=f32((word>>((p%4u)*8u))&255u)/255.0;
        let difference=vec3<f32>(samples[p])-mix(bg,fg,coverage);
        partial[p%8u]+=dot(difference,difference);
    }
    // Short sums and a balanced reduction bound high-contrast accumulation error.
    return ((partial[0]+partial[1])+(partial[2]+partial[3]))+
           ((partial[4]+partial[5])+(partial[6]+partial[7]));
}
fn better(a:Fit,b:Fit)->bool { return a.error<b.error || (a.error==b.error && a.index<b.index); }
@compute @workgroup_size(128) fn main(@builtin(workgroup_id) group:vec3<u32>,@builtin(local_invocation_index) lane:u32) {
    let cell=group.y*options.columns+group.x;
    let pos=vec2<i32>(group.xy*vec2(8u,16u)+vec2(lane%8u,lane/8u));
    let sampleIndex=u32(pos.y)*options.columns*8u+u32(pos.x);
    let pick=textureLoad(picking,pos,0);
    let word=source[sampleIndex].x&0xffffffu;
    let color=unpack(word);
    samples[lane]=color;
    picks[lane]=vec2(pick.x&255u,pick.y|(pick.z<<16u));
    let delta=vec3<u32>(abs(vec3<i32>(color)-vec3<i32>(unpack(anchors[sampleIndex]))));
    motion[lane]=dot3(delta,delta);
    changes[lane]=select(1u,0u,all(abs(vec3<i32>(color)-vec3<i32>(unpack(anchors[sampleIndex])))<=vec3(2)));
    workgroupBarrier();
    if lane==0u {
        total=vec3(0u);pixelEnergy=0u;occupied=0u;changeEnergy=0u;
        var changed=options.reset;var selected=vec2(0u);var nearest=1000u;
        historyCodepoint=cells[cell].codepoint;
        historyForeground=cells[cell].foreground;historyBackground=cells[cell].background;
        for(var i=0u;i<128u;i++) {
            total+=samples[i];pixelEnergy+=dot3(samples[i],samples[i]);changed|=changes[i];changeEnergy+=motion[i];
            if picks[i].x!=0u {
                occupied=1u;
                let point=vec2<i32>(vec2(i%8u,i/8u))*2-vec2(7,15);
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
            let color=packed(mean(total,128u));
            cells[cell].codepoint=32u;cells[cell].foreground=color;cells[cell].background=color;
        }
        return;
    }
    // Exact summed-area statistics accelerate fitting without changing its objective.
    for(var i=lane;i<153u;i+=128u) { integral[i]=vec4(0i); }
    workgroupBarrier();
    if lane<16u {
        var sum=vec3(0i);
        for(var x=0u;x<8u;x++) {
            sum+=vec3<i32>(samples[lane*8u+x]);
            integral[(lane+1u)*9u+x+1u]=vec4(sum,0i);
        }
    }
    workgroupBarrier();
    if lane<8u {
        var sum=vec4(0i);
        for(var y=1u;y<=16u;y++) { let i=y*9u+lane+1u;sum+=integral[i];integral[i]=sum; }
    }
    workgroupBarrier();
    var best=Fit(0xffffffffu,1e30,0u,0u);
    for(var g=lane;g<glyphCount();g+=128u) {
        let candidate=evaluate(g);
        if better(candidate,best) { best=candidate; }
    }
    fits[lane]=best;
    workgroupBarrier();
    for(var step=64u;step>0u;step/=2u) {
        if lane<step && better(fits[lane+step],fits[lane]) { fits[lane]=fits[lane+step]; }
        workgroupBarrier();
    }
    if lane==0u {
        var chosen=fits[0];
        if historyAllowed!=0u {
            // Atlas admission requires strictly increasing codepoints.
            var lower=0u;var upper=glyphCount();
            while lower<upper {
                let middle=lower+(upper-lower)/2u;
                if codepoint(middle)<historyCodepoint { lower=middle+1u; }
                else { upper=middle; }
            }
            if lower<glyphCount() {
                let g=lower;
                if codepoint(g)==historyCodepoint {
                    let prior=evaluate(g);
                    let error=residual(chosen);
                    // Compare displayed reconstruction, including colors. Large source changes
                    // remove temporal slack; history never accumulates an unbounded error budget.
                    let allowance=max(1536.0,error/20.0)*max(0.0,1.0-f32(changeEnergy)/98304.0);
                    let frozen=Fit(g,0.0,historyForeground,historyBackground);
                    if residual(frozen)<=error+allowance { chosen=frozen; }
                    else if residual(prior)<=error+allowance { chosen=prior; }
                }
            }
        }
        cells[cell].codepoint=codepoint(chosen.index);
        cells[cell].foreground=chosen.foreground;cells[cell].background=chosen.background;
    }
}
