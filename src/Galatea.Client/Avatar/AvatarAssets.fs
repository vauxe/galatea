namespace Galatea.Avatar

module AvatarAssets =
    type private Anchor = Anchor

    let gpuNames =
        [
            "scene.wgsl"
            "bloom.wgsl"
            "adaptive.wgsl"
            "resolve.wgsl"
            "skinning.wgsl"
            "stage-visuals.wgsl"
            "glyphs.bin"
            "studio.bin"
        ]

    let read (name: string) =
        use resource =
            typeof<Anchor>.Assembly.GetManifestResourceStream name
            |> Option.ofObj
            |> Option.defaultWith (fun () ->
                invalidOp $"Missing embedded avatar asset: {name}. Run avatar-native and rebuild Galatea.App.")

        let bytes = Array.zeroCreate<byte>(int resource.Length)
        resource.ReadExactly bytes
        bytes
