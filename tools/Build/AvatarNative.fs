module AvatarNative

open System
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json
open Fake.Core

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
        if OperatingSystem.IsWindows() then
            "windows", ".dll"
        elif OperatingSystem.IsLinux() then
            "linux", ".so"
        elif OperatingSystem.IsMacOS() then
            "macos", ".dylib"
        else
            invalidOp "Supported native build hosts: Windows, Linux, macOS."

    let architecture =
        match RuntimeInformation.OSArchitecture with
        | Architecture.X64 -> "x86_64"
        | Architecture.Arm64 -> "aarch64"
        | _ -> invalidOp "Supported native build architectures: x64 and ARM64."

    let suffix = if platform = "windows" then "-msvc" else ""
    let name = $"wgpu-{platform}-{architecture}{suffix}-release.zip"

    let url =
        $"https://github.com/gfx-rs/wgpu-native/releases/download/{version}/{name}"

    let expected =
        if name = "wgpu-linux-x86_64-release.zip" then
            "95a4d90c071005a98d03eab348beaa6b07e16eb00d1dcdb9f8348f75eb97ec5a"
        else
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
    let native = Path.Combine(dependencies, "wgpu-native")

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

    File.WriteAllText(
        Path.Combine(dependencies, "wgpu-artifact.json"),
        JsonSerializer.Serialize(
            {| version = version
               platform = platform
               architecture = architecture
               url = url
               sha256 = expected |},
            JsonSerializerOptions(WriteIndented = true)
        )
        + Environment.NewLine
    )

    let run command arguments =
        CreateProcess.fromRawCommand command arguments
        |> CreateProcess.withWorkingDirectory repo
        |> CreateProcess.ensureExitCode
        |> Proc.run
        |> ignore

    if platform = "macos" then
        let library = Path.Combine(native, "lib", "libwgpu_native.dylib")
        run "install_name_tool" [ "-id"; "@rpath/libwgpu_native.dylib"; library ]
        run "codesign" [ "--force"; "--sign"; "-"; library ]

    let build = Path.Combine(dependencies, "wgpu-build")

    run
        "cmake"
        [ "-S"
          Path.Combine(repo, "src/Galatea.App/Avatar/Native")
          "-B"
          build
          "-DCMAKE_BUILD_TYPE=Release"
          $"-DWGPU_ROOT={native}" ]

    run "cmake" [ "--build"; build; "--config"; "Release"; "--parallel"; "4" ]
    let output = Path.Combine(dependencies, "gpu")
    Directory.CreateDirectory output |> ignore

    let bridges =
        [ for name in [ "galatea-avatar-gpu" + extension; "libgalatea-avatar-gpu" + extension ] do
              for directory in [ build; Path.Combine(build, "Release") ] do
                  let path = Path.Combine(directory, name)

                  if File.Exists path then
                      yield path ]

    if List.isEmpty bridges then
        invalidOp "The native build produced no avatar bridge library."

    for path in
        Seq.append
            bridges
            (Directory.EnumerateFiles(Path.Combine(native, "lib"), "*" + extension, SearchOption.AllDirectories)) do
        File.Copy(path, Path.Combine(output, Path.GetFileName path |> nonNull), true)

    File.Copy(Path.Combine(build, "studio.bin"), Path.Combine(output, "studio.bin"), true)

    printfn "Built %s/%s wgpu renderer under %s" platform architecture output
