struct Cell { codepoint:u32, foreground:u32, background:u32, material:u32, worldY:u32 }
@group(0) @binding(2) var<storage,read> glyphs:array<u32>;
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
var<workgroup> surfaceSamples:u32;
var<workgroup> charsOffset:f32;
var<workgroup> simplicity:f32;
var<workgroup> keep:u32;
var<workgroup> historyAllowed:u32;
var<workgroup> historyCodepoint:u32;
var<workgroup> historyForeground:u32;
var<workgroup> historyBackground:u32;

fn weighted_dot(a:vec3<f32>,b:vec3<f32>)->f32 {
    return dot(a*b,vec3(1.5625,1.0,1.0));
}
fn stability_allowance(error:f32,count:f32)->f32 {
    // Limit the added weighted squared error to a per-sample RMS of 0.006 to 0.012.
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
            sum+=vec4(color,weighted_dot(color,color));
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
    let error=total.w-2.0*weighted_dot(b,total.xyz)+128.0*weighted_dot(b,b)
        -2.0*weighted_dot(delta,sf-b*(f32(sum)/255.0))+a*weighted_dot(delta,delta);
    return Fit(g,max(error,0.0),fgCode,bgCode);
}
// Direct residuals avoid cancellation when admitting history against a near-perfect fit.
fn residual(fit:Fit)->f32 {
    let fg=unpack_lab(fit.foreground);
    let bg=unpack_lab(fit.background);
    var partial:array<f32,8>;
    for(var p=0u;p<128u;p++) {
        let delta=samples[p]-mix(bg,fg,glyph_coverage(fit.index,p));
        partial[p%8u]+=weighted_dot(delta,delta);
    }
    return ((partial[0]+partial[1])+(partial[2]+partial[3]))+
           ((partial[4]+partial[5])+(partial[6]+partial[7]));
}
fn selection_score(fit:Fit)->f32 {
    if simplicity==0.0 || fit.index==0u || fit.index==0xffffffffu { return fit.error; }
    switch codepoint(fit.index) {
        case 0x2580u,0x2584u,0x2588u,0x258cu,0x2590u: { return fit.error; }
        default: { return fit.error+simplicity*(0.000018*128.0); }
    }
}
fn better(a:Fit,b:Fit)->bool {
    let scoreA=selection_score(a);
    let scoreB=selection_score(b);
    return scoreA<scoreB || (scoreA==scoreB && a.index<b.index);
}

fn bayer4(x:u32,y:u32)->f32 {
    let m0=(((x^y)&1u)<<1u)|(y&1u);
    let m1=((((x>>1u)^(y>>1u))&1u)<<1u)|((y>>1u)&1u);
    return f32((m0<<2u)|m1);
}
fn prepare_chars(cell:vec2<u32>) {
    charsOffset=0.0;
    simplicity=0.0;
    if surfaceSamples!=128u { return; }
    var low=samples[0];
    var high=low;
    for(var i=1u;i<128u;i++) {
        low=min(low,samples[i]);
        high=max(high,samples[i]);
    }
    let span=high-low;
    let contrast=sqrt(weighted_dot(span,span));
    simplicity=1.0-smoothstep(0.035,0.065,contrast);
    let gradient=smoothstep(0.003,0.014,contrast)*(1.0-smoothstep(0.035,0.085,contrast));
    charsOffset=(bayer4(cell.x,cell.y)-7.5)*(0.014/16.0)*gradient;
}

struct BrailleSample { color:vec3<f32>, minLightness:f32, count:u32, material:u32, mixed:bool }
struct BrailleFit { mask:u32, foreground:u32, background:u32 }

fn braille_bit(q:u32)->u32 {
    let sy=q&3u;
    let sx=q>>2u;
    if sy<3u { return 1u<<(sx*3u+sy); }
    return select(0x40u,0x80u,sx==1u);
}
fn fit_braille(cell:vec2<u32>)->BrailleFit {
    var subcells:array<BrailleSample,8>;
    let paper=unpack_lab(options.backdrop_rgb);
    let isLight=paper.x>=0.5;
    var surfaceCount=0u;
    var lightnessSum=0.0;
    var maxLightness=-1.0;
    var brightMaterial=0u;
    var bestSub=0u;
    var bestWeight=0.0;
    for(var q=0u;q<8u;q++) {
        var shade=vec3(0.0);
        var count=0u;
        var material=0u;
        var mixed=false;
        var minLightness=1.0;
        for(var dy=0u;dy<4u;dy++) {
            let row=((q&3u)*4u+dy)*8u+(q>>2u)*4u;
            for(var dx=0u;dx<4u;dx++) {
                let i=row+dx;
                let id=picks[i].x;
                if id!=0u {
                    if count==0u { material=id; }
                    mixed=mixed || id!=material;
                    let sample=samples[i];
                    shade+=sample;
                    minLightness=min(minLightness,sample.x);
                    count+=1u;
                }
            }
        }
        if count==0u { continue; }
        let lab=shade/f32(count);
        subcells[q]=BrailleSample(lab,minLightness,count,material,mixed);
        surfaceCount+=count;
        lightnessSum+=shade.x;
        if count>=8u && lab.x>maxLightness {
            maxLightness=lab.x;
            brightMaterial=material;
        }
        let weight=f32(count)*(0.25+select(lab.x,1.0-lab.x,isLight));
        if count>=2u && weight>bestWeight { bestWeight=weight;bestSub=q; }
    }

    let meanLightness=lightnessSum/f32(max(surfaceCount,1u));
    let prevMask=select(0u,historyCodepoint-0x2800u,historyAllowed!=0u && historyCodepoint>=0x2801u);
    var dotMask=0u;
    var activeSum=vec3(0.0);
    var activeWeight=0.0;
    for(var q=0u;q<8u;q++) {
        let sub=subcells[q];
        if sub.count==0u { continue; }
        let count=f32(sub.count);
        let lightness=sub.color.x;
        let bit=braille_bit(q);
        var dotOn=false;
        if surfaceCount<8u && q==bestSub && sub.count>=2u {
            dotOn=true;
        } else if sub.count>=4u {
            let occWeight=smoothstep(3.5,9.5,count);
            let delta=lightness-meanLightness;
            let ink=1.0-smoothstep(0.32,0.56,sub.minLightness);
            let materialEdge=sub.mixed || (brightMaterial!=0u && sub.material!=brightMaterial);
            let carve=smoothstep(0.035,0.20,-delta)*(0.46*ink+select(0.08,0.29,materialEdge));
            let shine=0.16*smoothstep(0.025,0.25,delta);
            let shade=smoothstep(0.08,1.0,lightness)+shine-carve;
            let tone=clamp(select(shade,1.0-shade,isLight),0.0,1.0);
            let headroom=smoothstep(0.0,0.08,min(tone,1.0-tone));
            let hyst=select(0.0,select(-0.045,0.045,(prevMask&bit)!=0u),historyAllowed!=0u);
            let density=clamp(tone+hyst*headroom,0.0,1.0)*occWeight;
            let bayer=bayer4(cell.x*2u+(q>>2u),cell.y*4u+(q&3u));
            dotOn=density>=(bayer+0.5)/16.0;
        }
        if dotOn {
            let weight=count*(1.0+5.0*length(sub.color.yz));
            dotMask|=bit;
            activeSum+=sub.color*weight;
            activeWeight+=weight;
        }
    }
    let bg=options.backdrop_rgb;
    if dotMask==0u { return BrailleFit(0u,bg,bg); }
    let rawFg=activeSum/max(activeWeight,1.0);
    var ink:vec3<f32>;
    if options.color_mode==1u {
        let themeInk=unpack_lab(options.foreground_rgb);
        let tone=select(rawFg.x,1.0-rawFg.x,isLight);
        let amount=0.38+0.36*tone;
        ink=vec3(mix(paper.x,themeInk.x,amount),themeInk.yz*amount);
    } else if isLight {
        ink=vec3(rawFg.x*0.90,rawFg.yz);
    } else {
        let darkness=1.0-rawFg.x;
        ink=vec3(rawFg.x+0.09*darkness*darkness,rawFg.yz*(1.0+0.16*darkness));
    }
    return BrailleFit(dotMask,packed_linear(gamut_linear(ink)),bg);
}

struct PixelShade { lab:vec3<f32>, feature:u32 }
const pixel_ink=1u;
const pixel_catchlight=2u;
const adjacent_halves=array<vec2<i32>,8>(
    vec2(-1,0),vec2(1,0),vec2(0,-1),vec2(0,1),
    vec2(-1,-1),vec2(1,-1),vec2(-1,1),vec2(1,1)
);
var<workgroup> half_coverage:array<u32,30>;
var<workgroup> half_colors:array<u32,2>;

fn pixel_sample(pos:vec2<i32>)->u32 {
    return source[u32(pos.y)*options.columns*8u+u32(pos.x)].x;
}
fn covered_half(half:vec2<i32>)->u32 {
    if any(half<vec2(0)) || any(half>=vec2<i32>(vec2(options.columns,options.rows*2u))) { return 0u; }
    let origin=half*8;
    var covered=0u;
    for(var y=0;y<8;y++) {
        for(var x=0;x<8;x++) {
            covered+=select(0u,1u,(pixel_sample(origin+vec2(x,y))>>24u)!=0u);
        }
    }
    return select(0u,1u,covered>=32u);
}
fn pixel_tap(origin:vec2<i32>)->vec4<f32> {
    var sum=vec4(0.0);
    for(var y=0;y<2;y++) {
        for(var x=0;x<2;x++) {
            let word=pixel_sample(origin+vec2(x,y));
            if (word>>24u)!=0u {
                sum+=vec4(srgb_to_linear(source_rgb(word)),1.0);
            }
        }
    }
    return sum*0.25;
}
fn supported_ink(lightness:ptr<function,array<f32,16>>, i:u32, limit:f32)->bool {
    return (i%4u!=0u && (*lightness)[i-1u]<=limit)
        || (i%4u!=3u && (*lightness)[i+1u]<=limit)
        || (i>=4u && (*lightness)[i-4u]<=limit)
        || (i<12u && (*lightness)[i+4u]<=limit);
}
fn pixel_shade(half:vec2<i32>)->PixelShade {
    var colors:array<vec4<f32>,16>;
    var lightness:array<f32,16>;
    var sorted:array<f32,16>;
    var count=0u;
    var sum=vec4(0.0);
    for(var i=0u;i<16u;i++) {
        let tap=pixel_tap(half*8+vec2<i32>(vec2(i%4u,i/4u))*2);
        colors[i]=tap;
        sum+=tap;
        lightness[i]=1e30;
        if tap.w>=0.5 {
            let light=linear_to_lab(tap.rgb/tap.w).x;
            lightness[i]=light;
            var j=count;
            while j>0u && light<sorted[j-1u] {
                sorted[j]=sorted[j-1u];
                j--;
            }
            sorted[j]=light;
            count++;
        }
    }
    let median=(sorted[(count-1u)/2u]+sorted[count/2u])*0.5;
    var dark=vec4(0.0);
    var bright=vec4(0.0);
    var dark_count=0u;
    var bright_count=0u;
    var dark_excursion=0.0;
    var bright_excursion=0.0;
    for(var i=0u;i<16u;i++) {
        let light=lightness[i];
        if light<=median-0.10 {
            dark_count++;
            if supported_ink(&lightness,i,median-0.05) {
                dark+=colors[i];
                dark_excursion=max(dark_excursion,median-light);
            }
        } else if light<1e30 && light>=median+0.18 {
            bright+=colors[i];
            bright_count++;
            bright_excursion=max(bright_excursion,light-median);
        }
    }
    let ink=dark_count<=4u && dark.w>0.0;
    let shine=count>=8u && bright_count>=1u && bright_count<=3u && (bright_count>1u || bright_excursion>=0.22);
    let average=sum.rgb/sum.w;
    if ink && (!shine || dark_excursion>=bright_excursion) {
        return PixelShade(linear_to_lab(mix(average,dark.rgb/dark.w,0.55)),pixel_ink);
    }
    if shine {
        return PixelShade(linear_to_lab(mix(average,bright.rgb/bright.w,0.60)),pixel_catchlight);
    }
    return PixelShade(linear_to_lab(average),0u);
}

fn interior_half(i:u32)->bool {
    return (half_coverage[i]&half_coverage[i-1u]&half_coverage[i+1u]&half_coverage[i-5u]&half_coverage[i+5u])!=0u;
}
const linear555=array<f32,32>(
    0.000000000,0.002496754,0.005370537,0.009529479,
    0.015133507,0.022298883,0.031130090,0.041722574,
    0.054164573,0.068538413,0.084921457,0.103386834,
    0.124004009,0.146839231,0.171955903,0.199414890,
    0.229274770,0.261592050,0.296421353,0.333815575,
    0.373826021,0.416502533,0.461893590,0.510046406,
    0.561007014,0.614820343,0.671530283,0.731179749,
    0.793810735,0.859464367,0.928180948,1.000000000,
);
fn quantize555(value:f32,phase:f32,strength:f32)->u32 {
    var low=0u;
    var high=31u;
    while high-low>1u {
        let mid=(low+high)/2u;
        if value<linear555[mid] { high=mid; }
        else { low=mid; }
    }
    let fraction=(value-linear555[low])/(linear555[high]-linear555[low]);
    let level=select(low,high,fraction>=0.5+strength*(phase-0.5));
    return (level<<3u)|(level>>2u);
}
fn pixel_color(half:vec2<i32>,i:u32)->u32 {
    let pixel=pixel_shade(half);
    let interior=interior_half(i);
    var shade=pixel.lab;
    var outlined=false;
    if !interior && pixel.feature!=pixel_catchlight {
        var reference=pixel.lab;
        for(var n=0u;n<8u;n++) {
            let offset=adjacent_halves[n];
            if interior_half(u32(i32(i)+offset.y*5+offset.x)) {
                reference=pixel_shade(half+offset).lab;
                break;
            }
        }
        let light=max(0.0,reference.x-0.08);
        if shade.x>light {
            shade=vec3(light,reference.yz*1.05);
            outlined=true;
        }
    }
    var smooth_region=interior && pixel.feature==0u;
    let mono=options.color_mode==1u;
    for(var n=0u;n<4u && smooth_region;n++) {
        let delta=pixel.lab-pixel_shade(half+adjacent_halves[n]).lab;
        smooth_region=select(dot(delta,delta)<0.0144,abs(delta.x)<0.12,mono);
    }
    let phase=(bayer4(u32(half.x),u32(half.y))+0.5)/16.0;
    if mono {
        let level=clamp(shade.x,0.0,1.0)*15.0;
        var quantized=floor(level);
        if pixel.feature==pixel_catchlight {
            quantized=ceil(level);
        } else if !outlined && pixel.feature!=pixel_ink {
            quantized+=select(0.0,1.0,level-quantized>=select(0.5,phase,smooth_region));
        }
        return packed_linear(mono_ramp(quantized/15.0));
    }
    let color=gamut_linear(shade);
    let strength=select(0.0,0.75,smooth_region);
    return (quantize555(color.x,phase,strength)<<16u)
        | (quantize555(color.y,phase,strength)<<8u)
        | quantize555(color.z,phase,strength);
}
fn fit_pixel(group:vec2<u32>,cell:u32,lane:u32) {
    if surfaceSamples==0u {
        if lane==0u {
            cells[cell].codepoint=0x20u;
            cells[cell].foreground=options.backdrop_rgb;
            cells[cell].background=options.backdrop_rgb;
        }
        return;
    }

    let top=vec2<i32>(group*vec2(1u,2u));
    // The extra half on each side lets us classify the outline's neighboring interiors.
    if lane<30u {
        half_coverage[lane]=covered_half(top+vec2<i32>(vec2(lane%5u,lane/5u))-vec2(2));
    }
    workgroupBarrier();
    if lane<2u {
        let index=12u+lane*5u;
        half_colors[lane]=options.backdrop_rgb;
        if half_coverage[index]!=0u {
            half_colors[lane]=pixel_color(top+vec2(0,i32(lane)),index);
        }
    }
    workgroupBarrier();
    if lane==0u {
        cells[cell].codepoint=select(0x20u,0x2580u,(half_coverage[12u]|half_coverage[17u])!=0u);
        cells[cell].foreground=half_colors[0];
        cells[cell].background=half_colors[1];
    }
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
    if options.mode!=2u {
        changes[lane]=select(1u,0u,word==previousSource[sampleIndex]);
    }
    workgroupBarrier();

    if lane==0u {
        surfaceSamples=0u;
        var changed=options.reset;
        var selected=vec2(0u);
        var nearest=1000u;
        historyCodepoint=cells[cell].codepoint;
        historyForeground=cells[cell].foreground;
        historyBackground=cells[cell].background;
        for(var i=0u;i<128u;i++) {
            if options.mode!=2u { changed|=changes[i]; }
            if picks[i].x!=0u {
                surfaceSamples++;
                let point=vec2<i32>(vec2(i%8u,i/8u))*2-vec2(7,15);
                let distance=u32(point.x*point.x+point.y*point.y);
                if distance<nearest { nearest=distance;selected=picks[i]; }
            }
        }
        historyAllowed=select(0u,1u,options.reset==0u && options.mode!=2u);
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

    if options.mode==2u {
        fit_pixel(group.xy,cell,lane);
        return;
    }

    previousSource[sampleIndex]=word;
    var color=linear_to_lab(srgb_to_linear(source_rgb(word)));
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
    if surfaceSamples==0u {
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

    if lane==0u { prepare_chars(group.xy); }
    workgroupBarrier();
    color.x=clamp(color.x+charsOffset,0.0,1.0);
    samples[lane]=color;
    workgroupBarrier();

    if lane==0u && historyAllowed!=0u {
        frozenError=residual(Fit(historyIndex,0.0,historyForeground,historyBackground));
        keep=select(0u,1u,frozenError<=stability_allowance(0.0,128.0));
    }
    workgroupBarrier();
    if keep!=0u { return; }

    // A second solve penalizes differences from the displayed reconstruction, within the current-frame bound.
    let passes=select(1u,2u,historyAllowed!=0u && (options.flags&FLAG_SOFTWARE)==0u);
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
        var space:Fit;
        for(var g=lane;g<glyphCount();g+=128u) {
            let candidate=evaluate(g);
            if g==0u { space=candidate; }
            if better(candidate,best) { best=candidate; }
        }
        fits[lane]=best;
        // The atlas starts with Space, whose direct error determines whether detail is visible.
        let preferSpace=lane==0u && simplicity>0.0 && residual(space)<=128.0*0.000144*simplicity;
        workgroupBarrier();
        for(var step=64u;step>0u;step/=2u) {
            if lane<step && better(fits[lane+step],fits[lane]) { fits[lane]=fits[lane+step]; }
            workgroupBarrier();
        }

        if lane==0u {
            if preferSpace { fits[0]=space; }
            if iteration==0u {
                currentBest=fits[0];
                if historyAllowed!=0u {
                    let error=residual(currentBest);
                    maximumError=error+stability_allowance(error,128.0);
                    keep=select(0u,1u,frozenError<=maximumError);
                }
            }
        }
        workgroupBarrier();
        if keep!=0u { return; }
    }

    samples[lane]=color;
    workgroupBarrier();
    if lane==0u {
        var chosen=currentBest;
        if passes==2u && residual(fits[0])<=maximumError { chosen=fits[0]; }
        cells[cell].codepoint=codepoint(chosen.index);
        cells[cell].foreground=chosen.foreground;
        cells[cell].background=chosen.background;
    }
}
