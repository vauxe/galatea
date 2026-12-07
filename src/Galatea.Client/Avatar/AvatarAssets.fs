namespace Galatea.Avatar

open System

module AvatarAssets =
    type private Anchor = Anchor

    let gpuNames () =
        let prefix = "avatar/shaders/"
        let studio = "studio.bin"

        [
            for name in typeof<Anchor>.Assembly.GetManifestResourceNames() |> Array.sort do
                if name.StartsWith(prefix, StringComparison.Ordinal) then
                    let name = name.Substring prefix.Length

                    if name <> studio then
                        yield name

            // Managed-only builds may omit the generated asset. GPU clients still require it.
            yield studio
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
