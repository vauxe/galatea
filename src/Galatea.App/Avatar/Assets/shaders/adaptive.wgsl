struct Options { columns:u32, rows:u32, reset:u32, mode:u32 }
struct Cell { codepoint:u32, foreground:u32, background:u32, material:u32, worldY:u32 }
@group(0) @binding(2) var<storage,read> glyphs:array<u32>;
@group(0) @binding(3) var<uniform> options:Options;
@group(0) @binding(4) var<storage,read_write> cells:array<Cell>;
@group(0) @binding(5) var<storage,read_write> previousSource:array<u32>;
@group(0) @binding(6) var<storage,read_write> source:array<vec2<u32>>;

struct Fit { index:u32, error:f32, foreground:u32, background:u32 }
var<workgroup> samples:array<vec3<f32>,128>;
var<workgroup> picks:array<vec2<u32>,128>;
var<workgroup> changes:array<u32,128>;
var<workgroup> historyIndex:u32;
var<workgroup> currentBest:Fit;
var<workgroup> maximumError:f32;
var<workgroup> frozenError:f32;
var<workgroup> fits:array<Fit,128>;
var<workgroup> integral:array<vec4<f32>,153>;
var<workgroup> occupied:u32;
var<workgroup> keep:u32;
var<workgroup> historyAllowed:u32;
var<workgroup> historyCodepoint:u32;
var<workgroup> historyForeground:u32;
var<workgroup> historyBackground:u32;

fn source_rgb(word:u32)->vec3<f32> {
    return vec3<f32>(vec3(word&255u,(word>>8u)&255u,(word>>16u)&255u))/255.0;
}
fn srgb_to_linear(rgb:vec3<f32>)->vec3<f32> {
    return select(rgb/12.92,pow((rgb+vec3(0.055))/1.055,vec3(2.4)),rgb>vec3(0.04045));
}
fn linear_to_lab(rgb:vec3<f32>)->vec3<f32> {
    let lms=vec3(dot(rgb,vec3(0.4122214708,0.5363325363,0.0514459929)),
                 dot(rgb,vec3(0.2119034982,0.6806995451,0.1073969566)),
                 dot(rgb,vec3(0.0883024619,0.2817188376,0.6299787005)));
    let root=pow(max(lms,vec3(0.0)),vec3(1.0/3.0));
    return vec3(dot(root,vec3(0.2104542553,0.7936177850,-0.0040720468)),
                dot(root,vec3(1.9779984951,-2.4285922050,0.4505937099)),
                dot(root,vec3(0.0259040371,0.7827717662,-0.8086757660)));
}
fn lab_to_linear(lab:vec3<f32>)->vec3<f32> {
    let root=vec3(dot(lab,vec3(1.0,0.3963377774,0.2158037573)),
                 dot(lab,vec3(1.0,-0.1055613458,-0.0638541728)),
                 dot(lab,vec3(1.0,-0.0894841775,-1.2914855480)));
    let lms=root*root*root;
    return vec3(dot(lms,vec3(4.0767416621,-3.3077115913,0.2309699292)),
                dot(lms,vec3(-1.2684380046,2.6097574011,-0.3413193965)),
                dot(lms,vec3(-0.0041960863,-0.7034186147,1.7076147010)));
}
fn packed_linear(rgb:vec3<f32>)->u32 {
    let v=clamp(rgb,vec3(0.0),vec3(1.0));
    let srgb=select(v*12.92,1.055*pow(v,vec3(1.0/2.4))-vec3(0.055),v>vec3(0.0031308));
    let c=vec3<u32>(floor(clamp(srgb,vec3(0.0),vec3(1.0))*255.0+vec3(0.5)));
    return (c.x<<16u)|(c.y<<8u)|c.z;
}
fn packed_lab(lab:vec3<f32>)->u32 { return packed_linear(lab_to_linear(lab)); }
fn unpack_linear(word:u32)->vec3<f32> { return srgb_to_linear(source_rgb(word).zyx); }
fn unpack_lab(word:u32)->vec3<f32> { return linear_to_lab(unpack_linear(word)); }
fn distance_sq(a:vec3<f32>,b:vec3<f32>)->f32 {
    let delta=a-b;
    return dot(delta,delta);
}
fn stability_allowance(error:f32,count:f32)->f32 {
    // Limit the added squared error to a per-sample RMS of 0.006 to 0.012.
    return clamp(error*0.12,count*0.000036,count*0.000144);
}
fn glyphCount()->u32 { return glyphs[0]; }
fn glyphBase(g:u32)->u32 { return 1u+g*293u; }
fn codepoint(g:u32)->u32 { return glyphs[glyphBase(g)]; }
fn glyph_coverage(g:u32,lane:u32)->f32 {
    let word=glyphs[glyphBase(g)+4u+lane/4u];
    return f32((word>>((lane%4u)*8u))&255u)/255.0;
}

fn build_integral(lane:u32) {
    for(var i=lane;i<153u;i+=128u) { integral[i]=vec4(0.0); }
    workgroupBarrier();
    if lane<16u {
        // Center the statistics to retain precision on nearly uniform cells.
        let origin=samples[0];
        var sum=vec4(0.0);
        for(var x=0u;x<8u;x++) {
            let color=samples[lane*8u+x]-origin;
            sum+=vec4(color,dot(color,color));
            integral[(lane+1u)*9u+x+1u]=sum;
        }
    }
    workgroupBarrier();
    if lane<8u {
        var sum=vec4(0.0);
        for(var y=1u;y<=16u;y++) {
            let i=y*9u+lane+1u;
            sum+=integral[i];
            integral[i]=sum;
        }
    }
    workgroupBarrier();
}

fn channel(a:f32,c:f32,d:f32,det:f32,s:f32,t:f32,low:f32,high:f32)->vec2<f32> {
    // A convex quadratic on a box has its minimum inside or on one of the four edges.
    let f=(s*d-t*c)/det;
    let b=(t*a-s*c)/det;
    if f>=low && f<=high && b>=low && b<=high { return vec2(f,b); }

    var best=vec2(0.0);
    var bestGain=-1e30;
    for(var edge=0u;edge<4u;edge++) {
        let limit=select(low,high,(edge&1u)!=0u);
        var fg=limit;
        var bg=limit;
        if edge<2u { bg=clamp((t-c*fg)/d,low,high); }
        else { fg=clamp((s-c*bg)/a,low,high); }
        let gain=2.0*(fg*s+bg*t)-a*fg*fg-2.0*c*fg*bg-d*bg*bg;
        if gain>bestGain {
            best=vec2(fg,bg);
            bestGain=gain;
        }
    }
    return best;
}
fn evaluate(g:u32)->Fit {
    let base=glyphBase(g);
    let total=integral[152u];
    let origin=samples[0];
    var sf=vec3(0.0);
    for(var r=0u;r<glyphs[base+3u];r++) {
        let rect=glyphs[base+36u+r*2u];
        let a=rect&255u;
        let b=(rect>>8u)&255u;
        let c=(rect>>16u)&255u;
        let d=rect>>24u;
        sf+=(integral[d]+integral[a]-integral[b]-integral[c]).xyz*(f32(glyphs[base+37u+r*2u])/255.0);
    }
    let sb=total.xyz-sf;
    let sum=glyphs[base+1u];
    let square=glyphs[base+2u];
    let variance=128u*square-sum*sum;
    let a=f32(square)/65025.0;
    let c=f32(255u*sum-square)/65025.0;
    let d=f32(8323200u+square-510u*sum)/65025.0;
    var fg=total.xyz/128.0;
    var bg=fg;
    if variance!=0u {
        if glyphs[base+292u]!=0u {
            fg=sf/a;
            bg=sb/d;
        } else {
            let det=f32(variance)/65025.0;
            let light=channel(a,c,d,det,sf.x,sb.x,-origin.x,1.0-origin.x);
            let green_red=channel(a,c,d,det,sf.y,sb.y,-0.5-origin.y,0.5-origin.y);
            let blue_yellow=channel(a,c,d,det,sf.z,sb.z,-0.5-origin.z,0.5-origin.z);
            fg=vec3(light.x,green_red.x,blue_yellow.x);
            bg=vec3(light.y,green_red.y,blue_yellow.y);
        }
    }

    let fgCode=packed_lab(fg+origin);
    let bgCode=packed_lab(bg+origin);
    let background=unpack_lab(bgCode);
    let b=background-origin;
    let delta=unpack_lab(fgCode)-background;
    let error=total.w-2.0*dot(b,total.xyz)+128.0*dot(b,b)
        -2.0*dot(delta,sf-b*(f32(sum)/255.0))+a*dot(delta,delta);
    return Fit(g,max(error,0.0),fgCode,bgCode);
}
// Direct residuals avoid cancellation when admitting history against a near-perfect fit.
fn residual(fit:Fit)->f32 {
    let fg=unpack_lab(fit.foreground);
    let bg=unpack_lab(fit.background);
    var partial:array<f32,8>;
    for(var p=0u;p<128u;p++) {
        partial[p%8u]+=distance_sq(samples[p],mix(bg,fg,glyph_coverage(fit.index,p)));
    }
    return ((partial[0]+partial[1])+(partial[2]+partial[3]))+
           ((partial[4]+partial[5])+(partial[6]+partial[7]));
}
fn better(a:Fit,b:Fit)->bool { return a.error<b.error || (a.error==b.error && a.index<b.index); }

fn bayer4(x:u32,y:u32)->f32 {
    let m0=(((x^y)&1u)<<1u)|(y&1u);
    let m1=((((x>>1u)^(y>>1u))&1u)<<1u)|((y>>1u)&1u);
    return f32((m0<<2u)|m1);
}
fn bayer_offset(x:u32,y:u32)->f32 {
    return (bayer4(x,y)-7.5)*(0.006/16.0);
}

struct BrailleSample { color:vec3<f32>, count:u32 }
struct BrailleFit { mask:u32, foreground:u32, background:u32 }

fn braille_bit(q:u32)->u32 {
    let sy=q&3u;
    let sx=q>>2u;
    if sy<3u { return 1u<<(sx*3u+sy); }
    return select(0x40u,0x80u,sx==1u);
}
fn fit_braille(cell:vec2<u32>)->BrailleFit {
    var subcells:array<BrailleSample,8>;
    var stageSum=vec3(0.0);
    var surfaceCount=0u;
    var lightnessSum=0.0;
    var minLuma=1.0;
    var maxLuma=0.0;
    var bestSub=0u;
    var bestWeight=0.0;
    for(var q=0u;q<8u;q++) {
        var shade=vec3(0.0);
        var count=0u;
        for(var dy=0u;dy<4u;dy++) {
            let row=((q&3u)*4u+dy)*8u+(q>>2u)*4u;
            for(var dx=0u;dx<4u;dx++) {
                let i=row+dx;
                if picks[i].x!=0u {
                    shade+=samples[i];
                    count+=1u;
                } else {
                    stageSum+=samples[i];
                }
            }
        }
        if count==0u { continue; }
        let lab=shade/f32(count);
        subcells[q]=BrailleSample(lab,count);
        surfaceCount+=count;
        let subLuma=lab.x;
        lightnessSum+=shade.x;
        minLuma=min(minLuma,subLuma);
        maxLuma=max(maxLuma,subLuma);
        let weight=f32(count)*(0.25+subLuma);
        if weight>bestWeight { bestWeight=weight;bestSub=q; }
    }

    let interior=clamp((f32(surfaceCount)-116.0)/12.0,0.0,1.0);
    var stageBg=unpack_lab(0x0a0e16u);
    if surfaceCount<128u {
        let sampled=lab_to_linear(stageSum/f32(128u-surfaceCount));
        let darkStage=linear_to_lab(min(sampled,unpack_linear(0x12161eu)));
        stageBg=mix(darkStage,stageBg,interior);
    }
    let meanLuma=lightnessSum/f32(max(surfaceCount,1u));
    let spread=maxLuma-minLuma;
    let prevMask=select(0u,historyCodepoint-0x2800u,historyAllowed!=0u && historyCodepoint>=0x2801u);
    var dotMask=0u;
    var activeSum=vec3(0.0);
    var activeWeight=0.0;
    var inactiveSum=vec3(0.0);
    var inactiveWeight=0.0;
    for(var q=0u;q<8u;q++) {
        let sub=subcells[q];
        if sub.count==0u { continue; }
        let count=f32(sub.count);
        let subLuma=sub.color.x;
        let bit=braille_bit(q);
        var dotOn=false;
        if sub.count>=4u {
            let occWeight=smoothstep(3.0,9.0,count);
            let rawDelta=subLuma-meanLuma;
            let negGain=select(1.1,2.6,subLuma<0.32);
            let posGain=select(1.6,2.6,spread>0.12);
            let localEdge=select(max(rawDelta*negGain,-0.42),rawDelta*posGain,rawDelta>=0.0);
            let hyst=select(0.0,select(-0.045,0.045,(prevMask&bit)!=0u),historyAllowed!=0u);
            let density=clamp((0.26+0.67*subLuma+localEdge)*occWeight+hyst,0.0,1.0);
            let bayer=bayer4(cell.x*2u+(q>>2u),cell.y*4u+(q&3u));
            dotOn=density>=0.08+(bayer+0.5)*(0.74/16.0);
        } else if surfaceCount<8u && q==bestSub && sub.count>=2u {
            dotOn=true;
        }
        if dotOn {
            let weight=count*(1.0+5.0*length(sub.color.yz));
            dotMask|=bit;
            activeSum+=sub.color*weight;
            activeWeight+=weight;
        } else {
            inactiveSum+=sub.color*count;
            inactiveWeight+=count;
        }
    }
    if dotMask==0u {
        if surfaceCount<6u {
            let bg=packed_lab(stageBg);
            return BrailleFit(0u,bg,bg);
        }
        dotMask=braille_bit(bestSub);
        activeSum=subcells[bestSub].color;
        activeWeight=1.0;
    }

    let rawFg=activeSum/activeWeight;
    let darkness=1.0-rawFg.x;
    let liftedFg=vec3(rawFg.x+0.09*darkness*darkness,rawFg.yz);
    var darkRef=rawFg;
    if inactiveWeight>0.0 {
        let inactive=inactiveSum/inactiveWeight;
        if inactive.x<darkRef.x { darkRef=inactive; }
    }
    let bg=mix(stageBg,darkRef,0.13*interior);
    return BrailleFit(dotMask,packed_lab(liftedFg),packed_lab(bg));
}

@compute @workgroup_size(128) fn main(@builtin(workgroup_id) group:vec3<u32>,@builtin(local_invocation_index) lane:u32) {
    let cell=group.y*options.columns+group.x;
    let pos=group.xy*vec2(8u,16u)+vec2(lane%8u,lane/8u);
    let sampleIndex=pos.y*options.columns*8u+pos.x;
    // Resolved samples carry material identity in the top byte and world height in the second word.
    let resolvedSample=source[sampleIndex];
    let word=resolvedSample.x;
    let material=word>>24u;
    picks[lane]=vec2(material,resolvedSample.y);
    changes[lane]=select(1u,0u,word==previousSource[sampleIndex]);
    workgroupBarrier();

    if lane==0u {
        occupied=0u;
        var changed=options.reset;
        var selected=vec2(0u);
        var nearest=1000u;
        historyCodepoint=cells[cell].codepoint;
        historyForeground=cells[cell].foreground;
        historyBackground=cells[cell].background;
        for(var i=0u;i<128u;i++) {
            changed|=changes[i];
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
            var lower=0u;
            var upper=glyphCount();
            while lower<upper {
                let middle=(lower+upper)/2u;
                if codepoint(middle)<historyCodepoint { lower=middle+1u; } else { upper=middle; }
            }
            historyIndex=lower;
            if lower>=glyphCount() { historyAllowed=0u; }
            else if codepoint(lower)!=historyCodepoint { historyAllowed=0u; }
        }
        keep=select(0u,1u,changed==0u && historyAllowed!=0u);
        cells[cell].material=selected.x;
        cells[cell].worldY=selected.y;
    }
    workgroupBarrier();
    if keep!=0u { return; }

    previousSource[sampleIndex]=word;
    var color=linear_to_lab(srgb_to_linear(source_rgb(word)));
    if options.mode!=1u && material!=0u {
        color.x=clamp(color.x+bayer_offset(group.x,group.y),0.0,1.0);
    }
    samples[lane]=color;
    workgroupBarrier();

    if options.mode==1u {
        if lane==0u {
            let fit=fit_braille(group.xy);
            cells[cell].codepoint=select(32u,0x2800u+fit.mask,fit.mask!=0u);
            cells[cell].foreground=fit.foreground;
            cells[cell].background=fit.background;
        }
        return;
    }
    if occupied==0u {
        if lane==0u {
            var sum=vec3(0.0);
            for(var i=0u;i<128u;i++) { sum+=samples[i]; }
            let bg=packed_lab(sum/128.0);
            cells[cell].codepoint=32u;
            cells[cell].foreground=bg;
            cells[cell].background=bg;
        }
        return;
    }

    if lane==0u && historyAllowed!=0u {
        frozenError=residual(Fit(historyIndex,0.0,historyForeground,historyBackground));
        keep=select(0u,1u,frozenError<=stability_allowance(0.0,128.0));
    }
    workgroupBarrier();
    if keep!=0u { return; }

    // A second solve penalizes differences from the displayed reconstruction, within the current-frame bound.
    let passes=select(1u,2u,historyAllowed!=0u);
    for(var iteration=0u;iteration<passes;iteration++) {
        if iteration==1u {
            let fg=unpack_lab(historyForeground);
            let bg=unpack_lab(historyBackground);
            let before=mix(bg,fg,glyph_coverage(historyIndex,lane));
            samples[lane]=mix(color,before,0.5);
            workgroupBarrier();
        }

        build_integral(lane);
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
                maximumError=error+stability_allowance(error,128.0);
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
        if historyAllowed!=0u && residual(fits[0])<=maximumError { chosen=fits[0]; }
        cells[cell].codepoint=codepoint(chosen.index);
        cells[cell].foreground=chosen.foreground;
        cells[cell].background=chosen.background;
    }
}
