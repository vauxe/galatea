namespace Galatea.Avatar

open System
open System.IO
open System.Runtime.InteropServices

module NativeLibraries =
    type private Anchor = Anchor

    let Directory =
        Path.GetDirectoryName(typeof<Anchor>.Assembly.Location)
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "App assembly has no directory.")

    let AssetDirectory = Path.Combine(Directory, "avatar")

    let private gpu =
        lazy
            let dependency, bridge =
                if OperatingSystem.IsWindows() then
                    "wgpu_native.dll", "galatea-avatar-gpu.dll"
                elif OperatingSystem.IsMacOS() then
                    "libwgpu_native.dylib", "libgalatea-avatar-gpu.dylib"
                else
                    "libwgpu_native.so", "libgalatea-avatar-gpu.so"

            NativeLibrary.Load(Path.Combine(AssetDirectory, dependency)) |> ignore
            NativeLibrary.Load(Path.Combine(AssetDirectory, bridge))

    let private resolver =
        lazy
            NativeLibrary.SetDllImportResolver(
                typeof<Anchor>.Assembly,
                DllImportResolver(fun name _ _ ->
                    match name with
                    | "galatea-avatar-gpu" -> gpu.Value
                    | _ -> 0n)
            )

    let initialize () = resolver.Value
