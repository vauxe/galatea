// Bounded two-color fitting with a current-frame quality bound, temporal regularization, and colored Braille mode.
struct Options { columns:u32, rows:u32, reset:u32, mode:u32 }
struct Cell { codepoint:u32, foreground:u32, background:u32, material:u32, worldY:u32 }
@group(0) @binding(0) var scene:texture_2d<f32>;
@group(0) @binding(1) var picking:texture_2d<u32>;
@group(0) @binding(2) var<storage,read> glyphs:array<u32>;
@group(0) @binding(3) var<uniform> options:Options;
@group(0) @binding(4) var<storage,read_write> cells:array<Cell>;
@group(0) @binding(5) var<storage,read_write> previousSource:array<u32>;
@group(0) @binding(6) var<storage,read_write> source:array<vec2<u32>>;
struct Fit { index:u32, error:f32, foreground:u32, background:u32 }
var<workgroup> samples:array<vec3<u32>,128>;
var<workgroup> picks:array<vec2<u32>,128>;
var<workgroup> changes:array<u32,128>;
var<workgroup> historyIndex:u32;
var<workgroup> currentBest:Fit;
var<workgroup> maximumError:f32;
var<workgroup> frozenError:f32;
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
fn braille_bit(sx:u32,sy:u32)->u32 {
    if sy<3u { return 1u<<(sx*3u+sy); }
    return select(0x40u,0x80u,sx==1u);
}
fn bayer4(x:u32,y:u32)->f32 {
    let m0=(((x^y)&1u)<<1u)|(y&1u);
    let m1=((((x>>1u)^(y>>1u))&1u)<<1u)|((y>>1u)&1u);
    return 0.08+(f32((m0<<2u)|m1)+0.5)/16.0*0.74;
}
@compute @workgroup_size(128) fn main(@builtin(workgroup_id) group:vec3<u32>,@builtin(local_invocation_index) lane:u32) {
    let cell=group.y*options.columns+group.x;
    let pos=vec2<i32>(group.xy*vec2(8u,16u)+vec2(lane%8u,lane/8u));
    let sampleIndex=u32(pos.y)*options.columns*8u+u32(pos.x);
    let pick=textureLoad(picking,pos,0);
    let word=source[sampleIndex].x;
    let color=unpack(word);
    samples[lane]=color;
    picks[lane]=vec2(pick.x&255u,pick.y|(pick.z<<16u));
    changes[lane]=select(1u,0u,word==previousSource[sampleIndex]);
    workgroupBarrier();
    if lane==0u {
        total=vec3(0u);pixelEnergy=0u;occupied=0u;
        var changed=options.reset;var selected=vec2(0u);var nearest=1000u;
        historyCodepoint=cells[cell].codepoint;
        historyForeground=cells[cell].foreground;historyBackground=cells[cell].background;
        for(var i=0u;i<128u;i++) {
            total+=samples[i];pixelEnergy+=dot3(samples[i],samples[i]);changed|=changes[i];
            if picks[i].x!=0u {
                occupied=1u;
                let point=vec2<i32>(vec2(i%8u,i/8u))*2-vec2(7,15);
                let distance=u32(point.x*point.x+point.y*point.y);
                if distance<nearest { nearest=distance;selected=picks[i]; }
            }
        }
        historyAllowed=select(0u,1u,options.reset==0u);
        historyIndex=0u;
        if options.mode==1u {
            if historyCodepoint!=32u && (historyCodepoint<0x2801u || historyCodepoint>0x28ffu) {
                historyAllowed=0u;
            }
        } else if historyAllowed!=0u {
            var lower=0u;var upper=glyphCount();
            while lower<upper {
                let middle=(lower+upper)/2u;
                if codepoint(middle)<historyCodepoint { lower=middle+1u; } else { upper=middle; }
            }
            historyIndex=lower;
            if lower>=glyphCount() { historyAllowed=0u; }
            else if codepoint(lower)!=historyCodepoint { historyAllowed=0u; }
        }
        keep=select(0u,1u,changed==0u && historyAllowed!=0u);
        cells[cell].material=selected.x;cells[cell].worldY=selected.y;
    }
    workgroupBarrier();
    if keep!=0u { return; }
    previousSource[sampleIndex]=word;
    if occupied==0u {
        if lane==0u {
            let color=packed(mean(total,128u));
            cells[cell].codepoint=32u;cells[cell].foreground=color;cells[cell].background=color;
        }
        return;
    }
    if options.mode==1u {
        if lane==0u {
            var occTotal=0u;
            var occSum=vec3(0u);
            var subOcc:array<u32,8>;
            var subRgb:array<vec3<f32>,8>;
            var subLuma:array<f32,8>;
            var minLuma=1.0;
            var maxLuma=0.0;
            var weightedLuma=0.0;
            var bestSub=0u;
            var bestWeight=-1.0;
            for(var q=0u;q<8u;q++) {
                let sx=q>>2u;
                let sy=q&3u;
                var qOcc=0u;
                var qSum=vec3(0u);
                for(var dy=0u;dy<4u;dy++) {
                    let row=(sy*4u+dy)*8u+sx*4u;
                    for(var dx=0u;dx<4u;dx++) {
                        let idx=row+dx;
                        if picks[idx].x!=0u {
                            qOcc+=1u;
                            qSum+=samples[idx];
                        }
                    }
                }
                subOcc[q]=qOcc;
                occTotal+=qOcc;
                occSum+=qSum;
                if qOcc>0u {
                    let rgb=vec3<f32>(qSum)/f32(qOcc);
                    let luma=dot(rgb,vec3(0.299,0.587,0.114))/255.0;
                    subRgb[q]=rgb;
                    subLuma[q]=luma;
                    minLuma=min(minLuma,luma);
                    maxLuma=max(maxLuma,luma);
                    weightedLuma+=luma*f32(qOcc);
                    let w=f32(qOcc)*(0.25+luma);
                    if w>bestWeight { bestWeight=w;bestSub=q; }
                } else {
                    subRgb[q]=vec3(0.0);
                    subLuma[q]=0.0;
                }
            }
            var stageBg=vec3(10.0,14.0,22.0);
            if occTotal<128u {
                stageBg=min(vec3<f32>(total-occSum)/f32(128u-occTotal),vec3(18.0,22.0,30.0));
            }
            let meanLuma=weightedLuma/f32(max(occTotal,1u));
            let spread=maxLuma-minLuma;
            let prevMask=select(0u,historyCodepoint-0x2800u,historyAllowed!=0u && historyCodepoint>=0x2801u && historyCodepoint<=0x28ffu);
            var dotMask=0u;
            var activeSum=vec3(0.0);
            var activeWeight=0.0;
            var inactiveSum=vec3(0.0);
            var inactiveWeight=0.0;
            for(var q=0u;q<8u;q++) {
                let qOcc=subOcc[q];
                if qOcc==0u { continue; }
                let sx=q>>2u;
                let sy=q&3u;
                let bit=braille_bit(sx,sy);
                var dotOn=false;
                if qOcc>=4u {
                    let occWeight=smoothstep(3.0,9.0,f32(qOcc));
                    let rawDelta=subLuma[q]-meanLuma;
                    let negGain=select(1.1,2.6,subLuma[q]<0.20);
                    let posGain=select(1.6,2.6,spread>0.12);
                    let localEdge=select(max(rawDelta*negGain,-0.42),rawDelta*posGain,rawDelta>=0.0);
                    let hyst=select(0.0,select(-0.045,0.045,(prevMask&bit)!=0u),historyAllowed!=0u);
                    let density=clamp((0.32+0.66*subLuma[q]+localEdge)*occWeight+hyst,0.0,1.0);
                    let thresh=bayer4((group.x*2u+sx)&3u,(group.y*4u+sy)&3u);
                    dotOn=density>=thresh;
                } else if occTotal<8u && q==bestSub && qOcc>=2u {
                    dotOn=true;
                }
                let cMax=max(subRgb[q].x,max(subRgb[q].y,subRgb[q].z));
                let cMin=min(subRgb[q].x,min(subRgb[q].y,subRgb[q].z));
                let sat=(cMax-cMin)/max(cMax,1.0);
                let chromaW=f32(qOcc)*(1.0+1.65*sat);
                if dotOn {
                    dotMask|=bit;
                    activeSum+=subRgb[q]*chromaW;
                    activeWeight+=chromaW;
                } else {
                    inactiveSum+=subRgb[q]*f32(qOcc);
                    inactiveWeight+=f32(qOcc);
                }
            }
            if dotMask==0u && occTotal>=6u {
                let bBit=braille_bit(bestSub>>2u,bestSub&3u);
                dotMask=bBit;
                activeSum=subRgb[bestSub]*f32(subOcc[bestSub]);
                activeWeight=f32(subOcc[bestSub]);
            }
            if dotMask==0u {
                let bgCode=packed(vec3<u32>(clamp(floor(stageBg+vec3(0.5)),vec3(0.0),vec3(255.0))));
                cells[cell].codepoint=32u;
                cells[cell].foreground=bgCode;
                cells[cell].background=bgCode;
            } else {
                let rawFg=activeSum/max(activeWeight,1.0);
                let peak=max(rawFg.x,max(rawFg.y,rawFg.z));
                let boost=clamp(1.0-peak/285.0,0.28,1.0);
                let liftedFg=clamp(mix(rawFg,min(rawFg*1.18+vec3(5.0),vec3(255.0)),boost),vec3(0.0),vec3(255.0));
                var outBg=stageBg;
                if occTotal>=116u {
                    let interior=f32(occTotal-116u)/12.0;
                    let darkRef=select(rawFg,min(rawFg,inactiveSum/max(inactiveWeight,1.0)),inactiveWeight>0.0);
                    outBg=mix(stageBg,darkRef,0.13*interior);
                }
                let fgPacked=packed(vec3<u32>(floor(liftedFg+vec3(0.5))));
                let bgPacked=packed(vec3<u32>(clamp(floor(outBg+vec3(0.5)),vec3(0.0),vec3(255.0))));
                cells[cell].codepoint=0x2800u+dotMask;
                cells[cell].foreground=fgPacked;
                cells[cell].background=bgPacked;
            }
        }
        return;
    }
    if lane==0u && historyAllowed!=0u {
        let frozen=Fit(historyIndex,0.0,historyForeground,historyBackground);
        frozenError=residual(frozen);
        // The independent error is nonnegative, so the fixed allowance alone
        // can prove that the previous reconstruction wins without either search.
        keep=select(0u,1u,frozenError<=1536.0);
    }
    workgroupBarrier();
    if keep!=0u { return; }
    // The second solve minimizes current error plus displayed-frame change.
    // This penalizes discontinuous character substitutions, not animation itself.
    let passes=select(1u,2u,historyAllowed!=0u);
    for(var iteration=0u;iteration<passes;iteration++) {
        if iteration==1u {
            let mask=glyphs[glyphBase(historyIndex)+4u+lane/4u];
            let a=f32((mask>>((lane%4u)*8u))&255u)/255.0;
            let fg=vec3<f32>(vec3((historyForeground>>16u)&255u,(historyForeground>>8u)&255u,historyForeground&255u));
            let bg=vec3<f32>(vec3((historyBackground>>16u)&255u,(historyBackground>>8u)&255u,historyBackground&255u));
            samples[lane]=vec3<u32>(floor(mix(vec3<f32>(color),mix(bg,fg,a),0.5)+vec3(0.5)));
            workgroupBarrier();
            if lane==0u {
                total=vec3(0u);pixelEnergy=0u;
                for(var i=0u;i<128u;i++) {total+=samples[i];pixelEnergy+=dot3(samples[i],samples[i]);}
            }
            workgroupBarrier();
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
        if iteration==0u && lane==0u {
            currentBest=fits[0];
            if historyAllowed!=0u {
                let error=residual(currentBest);
                maximumError=error+max(1536.0,error*0.25);
                // The previous reconstruction wins whenever it meets the bound.
                // Decide before searching temporal candidates that cannot replace it.
                keep=select(0u,1u,frozenError<=maximumError);
            }
        }
        workgroupBarrier();
        if keep!=0u { return; }
    }
    samples[lane]=color;
    workgroupBarrier();
    if lane==0u {
        var chosen=currentBest;
        if historyAllowed!=0u {
            if residual(fits[0])<=maximumError {chosen=fits[0];}
        }
        cells[cell].codepoint=codepoint(chosen.index);
        cells[cell].foreground=chosen.foreground;cells[cell].background=chosen.background;
    }
}
