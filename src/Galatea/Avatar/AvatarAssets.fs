namespace Galatea.Avatar

module AvatarAssets =
    type private Anchor = Anchor

    // Keep the native contract intact even in managed-only builds without studio.bin.
    let gpuNames () =
        [
            "adaptive.wgsl"
            "bloom.wgsl"
            "glyphs.bin"
            "resolve.wgsl"
            "scene.wgsl"
            "skinning.wgsl"
            "spatial.wgsl"
            "stage-visuals.wgsl"
            "studio.bin"
        ]

    let internal gpuAvailable () =
        gpuNames ()
        |> List.forall (fun name ->
            use resource =
                typeof<Anchor>.Assembly.GetManifestResourceStream("avatar/shaders/" + name)

            match resource with
            | null -> false
            | stream -> stream.Length > 0L)

    let read (name: string) =
        use resource =
            typeof<Anchor>.Assembly.GetManifestResourceStream name
            |> Option.ofObj
            |> Option.defaultWith (fun () ->
                invalidOp $"Missing embedded avatar asset: {name}. Run avatar-native and rebuild Galatea.")

        let bytes = Array.zeroCreate<byte>(int resource.Length)
        resource.ReadExactly bytes
        bytes
