module AvatarNative

open System
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json

let private version = "v29.0.1.1"

let private verifyHash expected path =
    use stream = File.OpenRead path
    let actual = SHA256.HashData stream |> Convert.ToHexStringLower

    if actual <> expected then
        invalidOp "wgpu archive SHA256 differs from the reviewed artifact."

let private download url expected archive =
    if not (File.Exists archive) then
        let partial = archive + ".download"

        try
            use client = new HttpClient(Timeout = TimeSpan.FromMinutes 5.)
            let bytes = client.GetByteArrayAsync(url: string).GetAwaiter().GetResult()
            File.WriteAllBytes(partial, bytes)
            verifyHash expected partial
            File.Move(partial, archive)
        finally
            File.Delete partial

    verifyHash expected archive

let build repo =
    let platform, extension =
        if OperatingSystem.IsLinux() then "linux", ".so"
        elif OperatingSystem.IsMacOS() then "macos", ".dylib"
        else invalidOp "Supported native build hosts: Linux, macOS."

    let architecture =
        match RuntimeInformation.OSArchitecture with
        | Architecture.X64 -> "x86_64"
        | Architecture.Arm64 -> "aarch64"
        | _ -> invalidOp "Supported native build architectures: x64 and ARM64."

    let name = $"wgpu-{platform}-{architecture}-release.zip"

    let url =
        $"https://github.com/gfx-rs/wgpu-native/releases/download/{version}/{name}"

    let expected =
        match name with
        | "wgpu-linux-x86_64-release.zip" -> "95a4d90c071005a98d03eab348beaa6b07e16eb00d1dcdb9f8348f75eb97ec5a"
        | "wgpu-macos-aarch64-release.zip" -> "a5797a37b1adf720bcd5dcffb291edbbd5b7b14be0a3874c28e6393a655a7a3e"
        | _ ->
            Environment.GetEnvironmentVariable "GALATEA_WGPU_SHA256"
            |> Option.ofObj
            |> Option.defaultValue ""

    if expected.Length <> 64 || expected |> Seq.exists (Uri.IsHexDigit >> not) then
        invalidOp $"Set GALATEA_WGPU_SHA256 to a reviewed archive hash for {url}"

    let expected = expected.ToLowerInvariant()
    let dependencies = Path.Combine(repo, "artifacts", "avatar-native")
    Directory.CreateDirectory dependencies |> ignore
    let archive = Path.Combine(dependencies, name)
    download url expected archive
    let rid = RuntimeInformation.RuntimeIdentifier
    let native = Path.Combine(dependencies, "wgpu-native", rid)

    use zip = ZipFile.OpenRead archive

    let entry =
        zip.GetEntry("wgpu-native-meta/wgpu-native-git-tag")
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "wgpu archive has no version tag.")

    use tag = new StreamReader(entry.Open())

    if tag.ReadToEnd().Trim() <> version then
        invalidOp "wgpu archive version does not match."

    // ZipFile rejects entries that would escape the destination directory.
    zip.ExtractToDirectory(native, true)

    do
        use file = File.Create(Path.Combine(native, "wgpu-artifact.json"))
        use writer = new Utf8JsonWriter(file, JsonWriterOptions(Indented = true))
        writer.WriteStartObject()
        writer.WriteString("version", version)
        writer.WriteString("platform", platform)
        writer.WriteString("architecture", architecture)
        writer.WriteString("url", url)
        writer.WriteString("sha256", expected)
        writer.WriteEndObject()
        writer.Flush()
        file.WriteByte 10uy

    let run command arguments =
        TestProcess.runCommand repo command arguments

    if platform = "macos" then
        let library = Path.Combine(native, "lib", "libwgpu_native.dylib")
        run "install_name_tool" [ "-id"; "@rpath/libwgpu_native.dylib"; library ]
        run "codesign" [ "--force"; "--sign"; "-"; library ]

    let build = Path.Combine(dependencies, "wgpu-build", rid)

    run
        "cmake"
        [
            "-S"
            Path.Combine(repo, "src/Galatea.App/Avatar/Native")
            "-B"
            build
            "-DCMAKE_BUILD_TYPE=Release"
            if OperatingSystem.IsMacOS() then
                "-DCMAKE_OSX_DEPLOYMENT_TARGET=14.0"
            $"-DWGPU_ROOT={native}"
        ]

    run "cmake" [ "--build"; build; "--config"; "Release"; "--parallel"; "4" ]
    let output = Path.Combine(dependencies, "gpu", rid)
    Directory.CreateDirectory output |> ignore

    for name in [ "libgalatea-avatar-gpu" + extension; "libgalatea-avatar-gpu.a" ] do
        let path =
            [ build; Path.Combine(build, "Release") ]
            |> List.map (fun directory -> Path.Combine(directory, name))
            |> List.find File.Exists

        File.Copy(path, Path.Combine(output, name), true)

    for name in [ "libwgpu_native" + extension; "libwgpu_native.a" ] do
        File.Copy(Path.Combine(native, "lib", name), Path.Combine(output, name), true)

    File.Copy(Path.Combine(build, "studio.bin"), Path.Combine(output, "studio.bin"), true)

    printfn "Built %s/%s wgpu renderer under %s" platform architecture output
